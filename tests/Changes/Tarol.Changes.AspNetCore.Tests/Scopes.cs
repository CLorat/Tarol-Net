using System.Security.Claims;
using Tarol.Queries;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>
/// The auctions of the sellers a caller follows for a family (TN-6, Tatalu's "parents see their own children" on the auction
/// list): the set is domain data the scope reads, not a claim, and a missing scope fails at startup.
/// </summary>
[Endpoint("GET /family/auctions", RequiresScope = true)]
public sealed record FamilyAuctions(AuctionStatus? Status = null) : IQuery<AuctionRow>;

/// <summary>
/// The scope of <see cref="FamilyAuctions"/>: a parent follows two sellers; a substitute follows three until a day; an expired
/// substitute and a stranger follow none (an empty page, never an unfiltered one).
/// </summary>
public sealed class FamilyScope : IListScope<FamilyAuctions>
{
    public static readonly Dictionary<string, (string[] Sellers, DateTimeOffset? Until)> Directory = new(StringComparer.Ordinal)
    {
        ["paula"] = (["alice", "bob"], null),
        ["vera"] = (["alice", "bob", "carl"], TimeProvider.System.GetUtcNow().AddDays(14)),
        ["vince"] = (["alice"], TimeProvider.System.GetUtcNow().AddDays(-1)),
    };

    public int Calls { get; private set; }

    public ValueTask<ListScope> Scope(ChangeContext context, System.Security.Claims.ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        Calls++;
        var subject = principal.FindFirst("sub")?.Value;
        if (subject is null || !Directory.TryGetValue(subject, out var access) || access.Until < context.Now)
            return ValueTask.FromResult(ListScope.None);
        return ValueTask.FromResult(ListScope.In(nameof(AuctionRow.Seller), access.Sellers));
    }
}

/// <summary>The auctions assigned to the caller (N-16): the list side of the <see cref="Assignments"/> relation.</summary>
[Endpoint("GET /assigned/auctions")]
public sealed record AssignedAuctions(AuctionStatus? Status = null) : IQuery<AuctionRow>;

/// <summary>
/// Which auctions an assistant is assigned to (N-16): one relation grants the rename on those auctions
/// (<c>MayRelated</c>) and restricts <see cref="AssignedAuctions"/> to them (<c>AddRelationScope</c>).
/// </summary>
public sealed class Assignments : Tarol.Security.IRelation
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<Guid>> _assigned = new(StringComparer.Ordinal);

    public int Calls { get; private set; }

    public void Assign(string subject, Guid auction) => _assigned.GetOrAdd(subject, static _ => []).Add(auction);

    public ValueTask<IReadOnlySet<Guid>> Related(System.Security.Claims.ClaimsPrincipal user, Tarol.Kernel.OperationContext operation, CancellationToken cancellationToken)
    {
        Calls++;
        IReadOnlySet<Guid> related = user.FindFirst("sub")?.Value is { } subject && _assigned.TryGetValue(subject, out var set) ? set : new HashSet<Guid>();
        return ValueTask.FromResult(related);
    }
}

/// <summary>One bid: a row per entity has no aggregate a row rule could judge, so the caller's scope decides.</summary>
[Endpoint("GET /bid-rows/{bid}", RequiresScope = true)]
public sealed record BidRowById(Guid Bid) : IRowQuery<BidRow>;

/// <summary>The scope of one row: a bidder reads their own bids, an admin every bid.</summary>
public sealed class OwnBids : IListScope<BidRowById>
{
    public ValueTask<ListScope> Scope(ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
        => ValueTask.FromResult(principal.IsInRole("admin") ? ListScope.All
            : principal.FindFirst("sub")?.Value is { } sub ? ListScope.Where(nameof(BidRow.Bidder), sub) : ListScope.None);
}

/// <summary>Says that the row rules of an auction do not apply to a seller's total: whoever has the grant reads every one.</summary>
public sealed class EverySellerTotal : IListScope<SellerTotal>
{
    public ValueTask<ListScope> Scope(ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken) => ValueTask.FromResult(ListScope.All);
}

/// <summary>A finding over the auction list (as Tarol-Language generates one): an open auction ends within a week.</summary>
internal static class AuctionFindings
{
    public static readonly FindingRule[] Rules =
    [
        new FindingRule<AuctionRow, Auction>("auction-ending",
            static (c, q) => q with { Filters = [new("status", AuctionStatus.Open)], Ranges = [new("ends_on", RangeBound.AtMost, c.Today.AddDays(7))] },
            static r => r.Id,
            static r => r.Bids == 0 ? FindingSeverity.Warning : FindingSeverity.Info,
            static r => new Dictionary<string, string> { ["title"] = r.Title, ["endsOn"] = FindingValues.Of(r.EndsOn) }),
    ];
}

/// <summary>A caller who is only a reader sees the findings of their own auctions (the model's `can read Auction where seller == currentUser`).</summary>
internal sealed class ReaderFindingScope : IFindingScope<Auction>
{
    public ValueTask<ListScope> Scope(ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
        => ValueTask.FromResult(principal.IsInRole("bidder") || principal.IsInRole("admin")
            ? ListScope.All
            : principal.FindFirst("sub")?.Value is { } sub ? ListScope.Where("seller", sub) : ListScope.None);
}

