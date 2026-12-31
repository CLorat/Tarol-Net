using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Queries;
using Tarol.Queries.AotSmoke;
using Tarol.Results;

var failures = 0;

void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    if (!ok)
    {
        failures++;
    }
}

static Page<AuctionRow> Ok(Result<Page<AuctionRow>> result) => result.TryGetValue(out Page<AuctionRow>? page) ? page : throw new InvalidOperationException(result.ToString());

var start = new DateTimeOffset(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);

// ProjectionTest: the generated switch and columns, the host, the in-memory store
var test = ProjectionTest<AuctionRow>.Create(options: new ProjectionOptions { Batch = 7 });
var auctions = new List<Auction>();
for (var i = 0; i < 30; i++)
{
    var auction = Auction.Open($"Lot {i}", start.AddHours(i + 1), start);
    for (var b = 1; b <= i % 3; b++)
        _ = auction.Bid(b * 10m);
    if (i % 5 == 0)
        _ = auction.Close();
    test.Given(auction);
    auctions.Add(auction);
}
await test.CatchUp();
Check("one row per stream, rows equal the aggregates", test.Rows().Count == 30
                                                      && auctions.All(a => test.Row(a.Id.Value) is { } r && r.HighestBid == a.HighestBid && r.Bids == (int)(a.Version - 1 - (a.Closed ? 1 : 0))));
Check("current after the catch-up", test.Host.State == ProjectionState.Current);

// list queries: cursor pages, filters, offset, ETag, bounds
var query = new ListQuery(Guid.Empty) { Sort = "ends_at", Limit = 8 };
var seen = new List<AuctionRow>();
for (var q = query; ;)
{
    var page = Ok(await test.Search(q));
    seen.AddRange(page.Items);
    if (page.Next is null)
        break;
    q = q with { After = page.Next };
}
Check("cursor pages = the ordered list", seen.Select(r => r.Id).SequenceEqual(auctions.Select(a => a.Id.Value)));
var closed = Ok(await test.Search(new ListQuery(Guid.Empty) { Filters = [new ColumnFilter("status", AuctionStatus.Closed)], Sort = "highest_bid", Descending = true, Count = true }));
Check("filter, descending sort, count", closed.Total == 6 && closed.Items.All(r => r.Status == AuctionStatus.Closed));
var faceted = Ok(await test.Search(new ListQuery(Guid.Empty) { Limit = 1, Facets = ["status"] }));
Check("facets: every row counted per status, not the page (queries.md §28)",
    faceted.Facets is [{ Column: "status" } status] && status.Values.Sum(v => v.Count) == auctions.Count
    && status.Values.Single(v => Equals(v.Value, (int)AuctionStatus.Closed)).Count == closed.Total && faceted.Items.Count == 1);
Check("a search by part of a text", TextFilter.Holds("Blaue Übung", "ÜBUNG") && TextFilter.Holds("ΟΔΟΣ", "οδοσ") && !TextFilter.Holds("Ubung", "ü"));
Check("offset page = cursor page", Ok(await test.Search(query with { Offset = 8 })).Items.SequenceEqual(seen.Skip(8).Take(8)));
var first = Ok(await test.Search(query));
Check("cursor bound to its sort", (await test.Search(new ListQuery(Guid.Empty) { Sort = "highest_bid", After = first.Next })).IsFailure);
Check("offset bounded", (await test.Search(query with { Offset = ListQuery.MaxOffset + 1 })).IsFailure);
_ = auctions[1].Bid(1000m);
test.Given(auctions[1]);
await test.CatchUp();
Check("page ETag changes with a bid on the page", Ok(await test.Search(query)).ETag != first.ETag);

// [From]: a copied column follows a rename of the referenced row; ProjectionTest hosts the referenced projection
var listings = ProjectionTest<ListingRow>.Create();
var dorotheum = House.Found("Dorotheum", start);
var vase = Listing.List("Vase", dorotheum.Id.Value, start);
var bonhams = House.Found("Bonhams", start);
listings.Given(vase).Given(dorotheum).Given(bonhams).Given(Listing.List("Lamp", bonhams.Id.Value, start));
await listings.CatchUp();
var filledLater = listings.Row(vase.Id.Value)?.HouseName == "Dorotheum";
_ = dorotheum.Rename("Dorotheum Wien");
listings.Given(dorotheum);
await listings.CatchUp();
var byHouse = await listings.Search(new ListQuery(Guid.Empty) { Sort = "house_name" });
Check("a copied column follows a rename and sorts ([From])", filledLater && listings.Row(vase.Id.Value)?.HouseName == "Dorotheum Wien"
    && byHouse.TryGetValue(out Page<ListingRow>? houses) && houses.Items.Select(r => r.HouseName).SequenceEqual(["Bonhams", "Dorotheum Wien"]));

// [Count], [Collect]: rollups over the listings, kept in step when a listing is written; ProjectionTest hosts the listings
var stats = ProjectionTest<HouseStatsRow>.Create();
var sothebys = House.Found("Sotheby's", start);
var christies = House.Found("Christie's", start);
var clock = Listing.List("Clock", sothebys.Id.Value, start);
var chair = Listing.List("Chair", sothebys.Id.Value, start);
stats.Given(clock).Given(sothebys).Given(christies).Given(chair);
await stats.CatchUp();
var byListings = await stats.Search(new ListQuery(Guid.Empty) { Sort = "listings", Descending = true });
Check("a count and collected ids over the referencing rows sort ([Count], [Collect])",
    stats.Row(sothebys.Id.Value) is { Listings: 2 } counted && counted.ListingIds.Order().SequenceEqual(new[] { clock.Id.Value, chair.Id.Value }.Order())
    && stats.Row(christies.Id.Value) is { Listings: 0, ListingIds.Count: 0 }
    && byListings.TryGetValue(out Page<HouseStatsRow>? ranked) && ranked.Items.Select(r => r.Listings).SequenceEqual([2, 0]));
Check("the largest enum and the shortest title over the referencing rows, null for none ([Max], [Min])",
    stats.Row(sothebys.Id.Value) is { Largest: LotSize.Large, Shortest: 5 } && stats.Row(christies.Id.Value) is { Largest: null, Shortest: null }
    && (await stats.Search(new ListQuery(Guid.Empty) { Filters = [new ColumnFilter("largest", LotSize.Large)] })).TryGetValue(out Page<HouseStatsRow>? large)
    && large.Items.Count == 1);
var annex = House.Found("Christie's Annex", start, christies.Id.Value);
stats.Given(annex).Given(Listing.List("Grandfather clock", annex.Id.Value, start));
await stats.CatchUp();
Check("the largest enum within the houses inside a house ([Max] Within)",
    stats.Row(christies.Id.Value) is { Largest: null, LargestWithin: LotSize.Large } && stats.Row(sothebys.Id.Value) is { LargestWithin: LotSize.Large }
    && stats.Row(annex.Id.Value) is { Largest: LotSize.Large });

// §29: a count matched by the row's own column (the parent's listings), and a max over the houses' own rollup
var groups = ProjectionTest<HouseGroupRow>.Create();
var phillips = House.Found("Phillips", start);
var wing = House.Found("Phillips Wing", start, phillips.Id.Value);
groups.Given(phillips).Given(wing).Given(Listing.List("Desk", phillips.Id.Value, start)).Given(Listing.List("Wardrobe", wing.Id.Value, start));
await groups.CatchUp();
Check("a count matched by the row's own column, and a max over a rollup ([Count] On, [Max] over [Max])",
    groups.Row(wing.Id.Value) is { ParentListings: 1, LargestInside: null } && groups.Row(phillips.Id.Value) is { ParentListings: 0, LargestInside: LotSize.Large });

// the hosted service with DI, read-your-writes through IProjectionPositions
var json = new JsonSerializerOptions { TypeInfoResolver = SmokeJson.Default };
var services = new ServiceCollection();
new TarolBuilder(services, json, new EventCodec(json).Add<Auction>()).UseInMemoryStore().UseInMemoryReadModels()
    .AddProjections(p => p.Add<AuctionRow>(o => o.Poll = TimeSpan.FromMilliseconds(5)));
await using (var provider = services.BuildServiceProvider())
{
    var hosted = provider.GetServices<IHostedService>().ToList();
    foreach (var service in hosted)
        await service.StartAsync(default);
    var store = provider.GetRequiredService<IAggregateStore>();
    var opened = Auction.Open("Hosted", start.AddDays(1), start);
    var context = OperationContext.Start(Actor.User("alice"), Option.None, TimeProvider.System);
    _ = await store.Append(opened, 0, context, Option.None, default);
    var head = GlobalPosition.Start;
    await foreach (var e in provider.GetRequiredService<IEventFeed>().ReadAll(GlobalPosition.Start, 100, default))
        head = e.Position;
    var caughtUp = await provider.GetRequiredService<IProjectionPositions>().WaitFor<AuctionRow>(head, TimeSpan.FromSeconds(15), default);
    Check("hosted projection, read-your-writes", caughtUp
                                                && (await provider.GetRequiredService<IReadModels>().Store<AuctionRow>().Find(new RowKey(Guid.Empty, opened.Id.Value), default))?.Row.Title == "Hosted");
    foreach (var service in hosted)
        await service.StopAsync(default);
}

Console.WriteLine(failures == 0 ? "Tarol.Queries AOT smoke: all checks passed" : $"Tarol.Queries AOT smoke: {failures} check(s) failed");
return failures == 0 ? 0 : 1;
