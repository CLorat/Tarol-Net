using System.Net;
using System.Text.Json;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>Rollup columns over HTTP (queries.md §23): filtered and sorted from the query string, described in OpenAPI.</summary>
public sealed class RollupEndpointTests : IAsyncLifetime
{
    private TestApp _app = null!;

    public async ValueTask InitializeAsync() => _app = await Start(endpoints: o => o.Queries.ReadAfterTimeout = TimeSpan.FromSeconds(10));

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<(string Id, string Position)> Create(string title)
    {
        var created = await _app.Post("/auctions", $$"""{"title":"{{title}}","reserve":100,"endsAt":"{{TimeProvider.System.GetUtcNow().AddDays(3):O}}"}""", Alice);
        created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
        return (JsonElement.Parse(created.Body).GetProperty("id").GetString()!, created.Response.Headers.GetValues(Positions.PositionHeader).Single());
    }

    private async Task<string> Bid(string auction, decimal amount)
    {
        var bid = await _app.Post($"/auctions/{auction}/bids", $$"""{"amount":{{amount}}}""", Bob);
        bid.Status.ShouldBe(HttpStatusCode.NoContent, bid.Body);
        return bid.Response.Headers.GetValues(Positions.PositionHeader).Single();
    }

    [Fact]
    public async Task A_rollup_column_filters_and_sorts_and_a_read_after_waits_for_the_referencing_projection()
    {
        var (quiet, _) = await Create("Quiet");
        var (busy, _) = await Create("Busy");
        var (some, _) = await Create("Some");
        await Bid(busy, 150);
        await Bid(busy, 200);
        await Bid(some, 150);
        var last = await Bid(busy, 300);

        var list = await _app.Get("/auctions/bid-counts?minBids=1", Alice, h => h.Add(Positions.ReadAfterHeader, last));

        list.Status.ShouldBe(HttpStatusCode.OK, list.Body);
        list.Response.Headers.Contains("Tarol-Stale").ShouldBeFalse();
        var items = JsonElement.Parse(list.Body).GetProperty("items").EnumerateArray().ToList();
        items.Select(i => (i.GetProperty("title").GetString(), i.GetProperty("bidCount").GetInt32())).ShouldBe([("Busy", 3), ("Some", 1)]);
        items[0].GetProperty("bidIds").GetArrayLength().ShouldBe(3);
        items[0].GetProperty("bidIds")[0].GetString().ShouldNotBeNull().ShouldNotBe(quiet);
        var all = await _app.Get("/auctions/bid-counts?sort=Id", Alice, h => h.Add(Positions.ReadAfterHeader, last));
        JsonElement.Parse(all.Body).GetProperty("items").GetArrayLength().ShouldBe(3);
    }

    [Fact]
    public async Task A_row_with_rollups_is_never_not_modified()
    {
        var (auction, created) = await Create("Lamp");
        var first = await _app.Get($"/auction-bids/{auction}", Alice, h => h.Add(Positions.ReadAfterHeader, created));
        first.Status.ShouldBe(HttpStatusCode.OK, first.Body);
        var etag = first.Response.Headers.ETag!.ToString();

        var bid = await Bid(auction, 150);
        var again = await _app.Get($"/auction-bids/{auction}", Alice, h =>
        {
            h.Add(Positions.ReadAfterHeader, bid);
            h.TryAddWithoutValidation("If-None-Match", etag);
        });

        again.Status.ShouldBe(HttpStatusCode.OK, again.Body);                      // the auction's stream is unchanged: same tag, new count
        again.Response.Headers.ETag!.ToString().ShouldBe(etag);
        JsonElement.Parse(again.Body).GetProperty("bidCount").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task The_document_describes_a_count_as_an_integer_and_collected_ids_as_an_array_of_uuid()
    {
        var document = JsonElement.Parse(await _app.Client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken));
        var get = document.GetProperty("paths").GetProperty("/auctions/bid-counts").GetProperty("get");
        var parameters = get.GetProperty("parameters").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);
        var row = document.GetProperty("components").GetProperty("schemas").GetProperty("AuctionBidsRow").GetProperty("properties");

        parameters["minBids"].GetProperty("schema").GetProperty("type").ToString().ShouldContain("integer");
        parameters["sort"].GetProperty("schema").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ShouldBe(["BidCount", "Id"]);
        row.GetProperty("bidCount").GetProperty("type").ToString().ShouldContain("integer");
        row.GetProperty("bidCount").GetProperty("format").GetString().ShouldBe("int32");
        row.GetProperty("bidIds").GetProperty("type").ToString().ShouldContain("array");
        row.GetProperty("bidIds").GetProperty("items").GetProperty("type").ToString().ShouldContain("string");
        row.GetProperty("bidIds").GetProperty("items").GetProperty("format").GetString().ShouldBe("uuid");
    }
}
