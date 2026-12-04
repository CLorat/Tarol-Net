using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Results;
using Tarol.Security;
using Tarol.Validations;

namespace ArtFlow;

// ── the HTTP entries of the worker's changes: attributes on partial declarations of the same records (C-5) ──────────────

[Endpoint("POST /auctions/{auction}/bids")]
public sealed partial record PlaceBid;

[Endpoint("POST /auctions/{auction}/settle")]
public sealed partial record SettleAuction;

/// <summary>BC-22: a note; the worker's <c>AcknowledgeNote</c> reaction fails for the text "poison" until it is dead-lettered,
/// so a browser e2e can make a dead letter and re-drive or discard it.</summary>
[Endpoint("POST /auctions/{auction}/notes")]
public sealed partial record NoteAuction;

public sealed partial record RecordPayment
{
    /// <summary>The payment provider's webhook: its contract mapped to the change (anti-corruption layer).</summary>
    [Webhook("payments", "payment.succeeded", Version = "1")]
    public static RecordPayment From(PaymentSucceeded p) => new((Tarol.StronglyTypedId.Id<Auction>)p.Reference, p.Amount, p.PaymentId);
}

/// <summary>The provider's own contract.</summary>
public sealed record PaymentSucceeded(string PaymentId, Guid Reference, decimal Amount);

/// <summary>BC-9: one validation rule on a change, so a browser e2e gets a deterministic 400 on the right field (<c>reserve</c>).</summary>
[Endpoint("POST /auctions")]
public sealed partial record CreateAuction([Range(1, 1_000_000)] decimal Reserve) : ICreation<Auction>, IValidatable
{
    public Result<Auction> Execute(ChangeContext context) => Auction.Create(context.Operation.Actor.Id, Reserve, context.Now);
}

/// <summary>GET by id: the view, not the stored state.</summary>
[Endpoint("GET /auctions/{auction}")]
public sealed record AuctionView(Guid Id, string Seller, decimal Reserve, int Bids, bool Settled, decimal Paid) : IView<Auction, AuctionView>
{
    public static AuctionView From(Auction auction)
        => new(auction.Id.Value, auction.Seller, auction.Reserve, auction.Bids.Count, auction.IsSettled, auction.Paid);
}

/// <summary>The order of the auction list: the highest bids first, or the newest auctions first.</summary>
public enum AuctionSort
{
    [Tarol.Queries.Descending] HighestBid,
    [Tarol.Queries.Descending] OpenedAt,
}

/// <summary>GET /auctions?settled=false&amp;sort=OpenedAt: the auction list (a list needs Read&lt;Auction&gt;; row rules do not run).</summary>
[Endpoint("GET /auctions")]
public sealed record AuctionSearch(bool? Settled, string? Seller, AuctionSort Sort = AuctionSort.HighestBid) : Tarol.Queries.IQuery<AuctionRow>;

/// <summary>GET /my/auctions: the caller's own auctions; the seller is the token's subject, never a request value.</summary>
[Endpoint("GET /my/auctions")]
public sealed record MyAuctions([FromClaim("sub")] string Seller, bool? Settled = null) : Tarol.Queries.IQuery<AuctionRow>;

/// <summary>Only the seller settles their auction (a row rule on top of the seller role).</summary>
public sealed class SettleOwnAuction : ChangeHandler<SettleAuction, Auction>
{
    protected override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, SettleAuction change, Auction auction)
    {
        if (context.User.FindFirst("sub")?.Value != auction.Seller)
            Deny(context, "Auction.NotSeller");
        return Task.CompletedTask;
    }
}

[JsonSerializable(typeof(CreateAuction)), JsonSerializable(typeof(PlaceBid)), JsonSerializable(typeof(SettleAuction)), JsonSerializable(typeof(NoteAuction))]
[JsonSerializable(typeof(PaymentSucceeded)), JsonSerializable(typeof(AuctionView)), JsonSerializable(typeof(decimal))]
internal sealed partial class AppJson;
