using Tarol.Primitives;
using Tarol.Queries;

namespace ArtFlow;

// ── the auction list (step 12): a projection the worker hosts and the API lists (docs/queries/README.md) ──────────────

/// <summary>One row per auction, built from its events; the API's list contract.</summary>
[Projection("auction-list", Version = 1)]
public sealed partial record AuctionRow(Guid Id, string Seller, decimal Reserve, [Sort] decimal HighestBid, int Bids, bool Settled, decimal Paid,
    [Sort] DateTimeOffset OpenedAt)
{
    public static AuctionRow When(Auction.Opened e, RecordedEvent r) => new(r.StreamId, e.Seller, e.Reserve, 0m, 0, false, 0m, r.RecordedAt);

    public AuctionRow When(Bid.Placed e) => this with { HighestBid = Math.Max(HighestBid, e.Amount), Bids = Bids + 1 };

    public AuctionRow When(Auction.Settled e) => this with { Settled = true };

    public AuctionRow When(Auction.Reopened e) => this with { Settled = false };

    public AuctionRow When(Auction.PaymentRecorded e) => this with { Paid = Paid + e.Amount };
}

// ── BC-22: a projection with a superseded version, for the admin entry's "drop" ──────────────────────────────────────────

/// <summary>The bids of an auction, version 2: the version the worker builds.</summary>
[Projection("bid-count", Version = 2)]
public sealed partial record BidCountRow(Guid Id, int Bids)
{
    public static BidCountRow When(Auction.Opened e, RecordedEvent r) => new(r.StreamId, 0);

    public BidCountRow When(Bid.Placed e) => this with { Bids = Bids + 1 };
}

/// <summary>The same rows as version 1: a version before a rebuild (QR-3). Nothing hosts or reads it, so it is superseded and
/// <c>DELETE /tarol/admin/projections/bid-count/1</c> drops it.</summary>
[Projection("bid-count", Version = 1)]
public sealed partial record BidCountRowV1(Guid Id, int Bids)
{
    public static BidCountRowV1 When(Auction.Opened e, RecordedEvent r) => new(r.StreamId, 0);

    public BidCountRowV1 When(Bid.Placed e) => this with { Bids = Bids + 1 };
}

/// <summary>Prepares bid-count v1's empty table at start, as if an older worker had built it; after a drop, the next start
/// prepares it again.</summary>
internal sealed class SupersededBidCounts(IReadModels readModels) : Microsoft.Extensions.Hosting.IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken) => await readModels.Store<BidCountRowV1>().Prepare(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
