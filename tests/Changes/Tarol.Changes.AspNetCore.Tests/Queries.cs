using Tarol.Primitives;
using Tarol.Queries;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>The auction list (queries.md §3): one row per auction, bids from the entity's creation event.</summary>
[Projection("auction-list")]
public sealed partial record AuctionRow(Guid Id, string Title, string Seller, [Sort] DateTimeOffset EndsAt, AuctionStatus Status, [Sort] decimal HighestBid, int Bids,
    [Sort] DateOnly EndsOn, TimeOnly EndsAtTime)
{
    public static AuctionRow When(Auction.Opened e, RecordedEvent r) => new(r.StreamId, e.Title, e.Seller, e.EndsAt, AuctionStatus.Open, 0m, 0,
        DateOnly.FromDateTime(e.EndsAt.UtcDateTime), TimeOnly.FromDateTime(e.EndsAt.UtcDateTime));

    public AuctionRow When(Bid.Placed e) => this with { HighestBid = Math.Max(HighestBid, e.Amount), Bids = Bids + 1 };

    public AuctionRow When(Auction.Closed e) => this with { Status = AuctionStatus.Closed };
}

public enum AuctionSort
{
    EndsAt,
    [Descending] HighestBid,
    Id,
}

/// <summary>Open or closed auctions of a seller, ending soonest first.</summary>
[Endpoint("GET /auctions", Policy = "auctions:read")]
public sealed record AuctionSearch(AuctionStatus? Status, string? Seller, AuctionSort Sort = AuctionSort.EndsAt) : IQuery<AuctionRow>;

/// <summary>The caller's own auctions: the seller is the caller's subject, never a request value (QR-6).</summary>
[Endpoint("GET /my/auctions")]
public sealed record MyAuctions([FromClaim("sub")] string Seller, AuctionStatus? Status = null) : IQuery<AuctionRow>;

public enum DaySort
{
    EndsOn,
    Id,
}

/// <summary>The auctions ending on a calendar day, at a time of day (TN-7: DateOnly and TimeOnly filters and sorts).</summary>
[Endpoint("GET /auctions/by-day")]
public sealed record AuctionsByDay(DateOnly? EndsOn, TimeOnly? EndsAtTime, DaySort Sort = DaySort.EndsOn) : IQuery<AuctionRow>;

/// <summary>The auctions ending between two days, both inclusive and both optional (TN-44: range filters).</summary>
[Endpoint("GET /auctions/between")]
public sealed record AuctionsBetween([AtLeast(nameof(AuctionRow.EndsOn))] DateOnly? From, [AtMost(nameof(AuctionRow.EndsOn))] DateOnly? Until,
    [AtLeast(nameof(AuctionRow.HighestBid))] decimal? MinBid, DaySort Sort = DaySort.EndsOn) : IQuery<AuctionRow>;

/// <summary>The auctions whose title or seller contains a text (queries.md §36).</summary>
[Endpoint("GET /auctions/search")]
public sealed record AuctionsContaining([Contains(nameof(AuctionRow.Title), nameof(AuctionRow.Seller))] string? Q, AuctionStatus? Status, DaySort Sort = DaySort.EndsOn) : IQuery<AuctionRow>;

/// <summary>N-19: the words of an auction's title as an array column, found by a set filter from the query string.</summary>
[Projection("auction-words")]
public sealed partial record AuctionWordsRow(Guid Id, string Title, string Seller, string[] Words, AuctionStatus Status, [Sort] DateTimeOffset EndsAt)
{
    public static AuctionWordsRow When(Auction.Opened e, RecordedEvent r)
        => new(r.StreamId, e.Title, e.Seller, e.Title.Split(' ', StringSplitOptions.RemoveEmptyEntries), AuctionStatus.Open, e.EndsAt);

    public AuctionWordsRow When(Auction.Closed e) => this with { Status = AuctionStatus.Closed };
}

/// <summary>N-19: ?words=a&amp;words=b shares a word with the title; ?status=Open&amp;status=Closed is one of the statuses.</summary>
[Endpoint("GET /auctions/by-words")]
public sealed record AuctionsByWords(string[]? Words, IReadOnlyList<AuctionStatus>? Status, string? Seller) : IQuery<AuctionWordsRow>;

/// <summary>A seller's auctions from the route.</summary>
[Endpoint("GET /sellers/{seller}/auctions")]
public sealed record SellerAuctions(string Seller, AuctionSort Sort = AuctionSort.HighestBid) : IQuery<AuctionRow>;

/// <summary>TN-54 (P-2): the rows of an SQL projection (auctions per seller), read with the Read&lt;Auction&gt; grant.</summary>
[Projection("seller-totals", Sql = true, Aggregate = typeof(Auction))]
public sealed partial record SellerTotalRow(Guid Id, string Seller, [Sort] int Auctions);

public enum SellerTotalSort
{
    [Descending] Auctions,
    Id,
}

/// <summary>The sellers with the most auctions first.</summary>
[Endpoint("GET /seller-totals", Policy = "auctions:read")]
public sealed record SellerTotals(string? Seller, SellerTotalSort Sort = SellerTotalSort.Auctions) : IQuery<SellerTotalRow>;

/// <summary>One seller's total.</summary>
[Endpoint("GET /seller-totals/{id}", Policy = "auctions:read")]
public sealed record SellerTotal(Guid Id) : IRowQuery<SellerTotalRow>;

/// <summary>Tarol Atlas 07 (queries.md §23): one row per bid, referencing its auction.</summary>
[Projection("bid-list", PerEntity = true)]
public sealed partial record BidRow(Guid Id, Guid Auction, string Bidder, decimal Amount)
{
    public static BidRow When(Bid.Placed e, RecordedEvent r) => new(r.Event.EntityId, r.StreamId, e.Bidder, e.Amount);
}

/// <summary>One auction's row: the row rules of its aggregate judge it like a view.</summary>
[Endpoint("GET /auction-rows/{auction}", Sensitive = true)]
public sealed record AuctionRowById(Tarol.StronglyTypedId.Id<Auction> Auction) : IRowQuery<AuctionRow>;

/// <summary>The auctions with their bids rolled up: a count (an integer) and the bids' ids (an array of uuid).</summary>
[Projection("auction-bids")]
public sealed partial record AuctionBidsRow(Guid Id, string Title, string Seller)
{
    [Count<BidRow>(nameof(BidRow.Auction))]
    [Sort] public int BidCount { get; init; }

    [Collect<BidRow>(nameof(BidRow.Auction), nameof(BidRow.Id))]
    public IReadOnlyList<Guid> BidIds { get; init; } = [];

    public static AuctionBidsRow When(Auction.Opened e, RecordedEvent r) => new(r.StreamId, e.Title, e.Seller);
}

public enum BidCountSort
{
    [Descending] BidCount,
    Id,
}

/// <summary>The auctions with at least some bids, the most bid on first: a filter and a sort on a rollup column.</summary>
[Endpoint("GET /auctions/bid-counts", Policy = "auctions:read")]
public sealed record AuctionBidCounts([AtLeast(nameof(AuctionBidsRow.BidCount))] int? MinBids, BidCountSort Sort = BidCountSort.BidCount)
    : IQuery<AuctionBidsRow>;

/// <summary>One auction's bid counts: the row's ETag is its stream's version, which a new bid does not change.</summary>
[Endpoint("GET /auction-bids/{auction}", Policy = "auctions:read")]
public sealed record AuctionBidsById(Guid Auction) : IRowQuery<AuctionBidsRow>;

/// <summary>An enum only a row uses, first as an optional column (Tarol Atlas upstream Net 7).</summary>
public enum Mood { Calm, Busy }

/// <summary>Tarol Atlas upstream Net 7: a row with an optional enum column before the same enum as a required one.</summary>
[Projection("auction-moods", Sql = true, Aggregate = typeof(Auction))]
public sealed partial record AuctionMoodRow(Guid Id, Mood? Previous, Mood Mood);

/// <summary>The auctions' moods.</summary>
[Endpoint("GET /auction-moods", Policy = "auctions:read")]
public sealed record AuctionMoods(Mood? Mood) : IQuery<AuctionMoodRow>;

/// <summary>Facets (queries.md §28): the auctions with an enum, a boolean, an optional category and tags (an id array) to count by.</summary>
[Projection("auction-facets")]
public sealed partial record AuctionFacetRow(Guid Id, [Sort] string Title, AuctionStatus Status, bool HighReserve, Guid? Category, Guid[] Tags)
{
    public static readonly Guid Antiques = Guid.Parse("0196f000-0000-7000-8000-0000000000a1");
    public static readonly Guid Furniture = Guid.Parse("0196f000-0000-7000-8000-0000000000a2");
    public static readonly Guid Glass = Guid.Parse("0196f000-0000-7000-8000-0000000000a3");

    // a title's first word is its category ("Old …": antiques), its other words its tags
    private static Guid? Tag(string word) => word switch { "Old" => Antiques, "Chair" => Furniture, "Vase" => Glass, _ => null };

    public static AuctionFacetRow When(Auction.Opened e, RecordedEvent r)
    {
        var words = e.Title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return new(r.StreamId, e.Title, AuctionStatus.Open, e.Reserve >= 500, Tag(words[0]), [.. words.Skip(1).Select(Tag).OfType<Guid>()]);
    }

    public AuctionFacetRow When(Auction.Closed e) => this with { Status = AuctionStatus.Closed };
}

/// <summary>Facets: ?facets=status,highReserve,category,tags counts the rows of the filters per value; the title is no facet.</summary>
[Endpoint("GET /auctions/facets", Policy = "auctions:read")]
public sealed record AuctionFacets(AuctionStatus? Status, bool? HighReserve, Guid? Category, Guid[]? Tags, string? Title) : IQuery<AuctionFacetRow>;
