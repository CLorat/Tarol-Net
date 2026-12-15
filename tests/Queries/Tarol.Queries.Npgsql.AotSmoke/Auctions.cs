using System.Text.Json.Serialization;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Queries.Npgsql.AotSmoke;

public enum AuctionStatus
{
    Open,
    Closed,
}

public partial class Auction : AggregateRoot<Auction>
{
    public decimal HighestBid { get; private set; }

    public bool Closed { get; private set; }

    public static Auction Open(string title, DateTimeOffset endsAt, DateTimeOffset now)
    {
        var auction = new Auction(Id<Auction>.New(now));
        auction.Raise(new Opened(title, endsAt));
        return auction;
    }

    public Result Bid(decimal amount) => Closed || amount <= HighestBid ? Error.Conflict("Auction.Bid") : Raise(new BidPlaced(amount));

    public Result Close() => Closed ? Error.Conflict("Auction.Closed") : Raise(new WasClosed());

    public sealed record Opened(string Title, DateTimeOffset EndsAt) : Event;
    public sealed record BidPlaced(decimal Amount) : Event;
    public sealed record WasClosed : Event;

#pragma warning disable CA1822 // the title is not decided on
    private void On(Opened e) { }
#pragma warning restore CA1822
    private void On(BidPlaced e) => HighestBid = e.Amount;
    private void On(WasClosed e) => Closed = true;
}

[Projection("auction-list")]
public sealed partial record AuctionRow(Guid Id, string Title, [Sort] DateTimeOffset EndsAt, AuctionStatus Status, [Sort] decimal HighestBid, int Bids,
    string[] Bidders, [Sort] DateOnly EndsOn, TimeOnly EndsAtTime)
{
    public static AuctionRow When(Auction.Opened e, RecordedEvent r) => new(r.StreamId, e.Title, e.EndsAt, AuctionStatus.Open, 0m, 0, [],
        DateOnly.FromDateTime(e.EndsAt.UtcDateTime), TimeOnly.FromDateTime(e.EndsAt.UtcDateTime));

    public AuctionRow When(Auction.BidPlaced e) => this with { HighestBid = e.Amount, Bids = Bids + 1, Bidders = [.. Bidders, "b" + Bids] };

    public AuctionRow When(Auction.WasClosed e) => this with { Status = AuctionStatus.Closed };
}


/// <summary>An auction house and the lots it lists (Tarol Atlas 03: a column copied from a referenced row).</summary>
public partial class House : AggregateRoot<House>
{
    public string Name { get; private set; } = "";

    public static House Found(string name, DateTimeOffset now, Guid? within = null)
    {
        var house = new House(Id<House>.New(now));
        house.Raise(new Founded(name, within));
        return house;
    }

    public Result Rename(string name) => Raise(new Renamed(name));

    public sealed record Founded(string Name, Guid? Within = null) : Event;
    public sealed record Renamed(string Name) : Event;

    private void On(Founded e) => Name = e.Name;
    private void On(Renamed e) => Name = e.Name;
}

public partial class Listing : AggregateRoot<Listing>
{
    public Guid House { get; private set; }

    public static Listing List(string title, Guid house, DateTimeOffset now)
    {
        var listing = new Listing(Id<Listing>.New(now));
        listing.Raise(new Listed(title, house));
        return listing;
    }

    public sealed record Listed(string Title, Guid House) : Event;

    private void On(Listed e) => House = e.House;
}

[Projection("houses")]
public sealed partial record HouseRow(Guid Id, string Name)
{
    public static HouseRow When(House.Founded e, RecordedEvent r) => new(r.StreamId, e.Name);

    public HouseRow When(House.Renamed e) => this with { Name = e.Name };
}

public enum LotSize
{
    Small,
    Large,
}

[Projection("listings")]
public sealed partial record ListingRow(Guid Id, string Title, Guid House)
{
    [From<HouseRow>(nameof(House), nameof(HouseRow.Name))]
    [Sort] public string HouseName { get; init; } = "";

    public LotSize Size => Title.Length > 4 ? LotSize.Large : LotSize.Small;

    public int TitleLength => Title.Length;

    public static ListingRow When(Listing.Listed e, RecordedEvent r) => new(r.StreamId, e.Title, e.House);
}

/// <summary>Rollups (queries.md §23, §26, §27): the listings of a house counted, their ids collected, the largest size and shortest title, the largest size within the houses inside it.</summary>
[Projection("house-stats")]
public sealed partial record HouseStatsRow(Guid Id, string Name, Guid? Within)
{
    [Count<ListingRow>(nameof(ListingRow.House))]
    [Sort] public int Listings { get; init; }

    [Collect<ListingRow>(nameof(ListingRow.House), nameof(ListingRow.Id))]
    public IReadOnlyList<Guid> ListingIds { get; init; } = [];

    [Max<ListingRow>(nameof(ListingRow.House), nameof(ListingRow.Size))]
    public LotSize? Largest { get; init; }

    [Min<ListingRow>(nameof(ListingRow.House), nameof(ListingRow.TitleLength))]
    public int? Shortest { get; init; }

    [Max<ListingRow>(nameof(ListingRow.House), nameof(ListingRow.Size), Within = nameof(Within))]
    public LotSize? LargestWithin { get; init; }

    public static HouseStatsRow When(House.Founded e, RecordedEvent r) => new(r.StreamId, e.Name, e.Within);
}

/// <summary>§29: the listings of the house a house lies inside, matched by this row's own column (On), and the largest size of the houses inside it, a max over their rollup.</summary>
[Projection("house-groups")]
public sealed partial record HouseGroupRow(Guid Id, string Name, Guid? Within)
{
    [Count<ListingRow>(nameof(ListingRow.House), On = nameof(Within))]
    public int ParentListings { get; init; }

    [Max<HouseStatsRow>(nameof(HouseStatsRow.Within), nameof(HouseStatsRow.Largest))]
    public LotSize? LargestInside { get; init; }

    public static HouseGroupRow When(House.Founded e, RecordedEvent r) => new(r.StreamId, e.Name, e.Within);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Auction.Opened))]
[JsonSerializable(typeof(Auction.BidPlaced))]
[JsonSerializable(typeof(Auction.WasClosed))]
[JsonSerializable(typeof(AuctionRow))]
[JsonSerializable(typeof(House.Founded))]
[JsonSerializable(typeof(House.Renamed), TypeInfoPropertyName = "HouseRenamed")]
[JsonSerializable(typeof(Listing.Listed))]
[JsonSerializable(typeof(HouseRow))]
[JsonSerializable(typeof(ListingRow))]
[JsonSerializable(typeof(HouseStatsRow))]
[JsonSerializable(typeof(HouseGroupRow))]
internal sealed partial class SmokeJson : JsonSerializerContext;
