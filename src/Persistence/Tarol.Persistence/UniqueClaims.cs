using Tarol.Primitives;

namespace Tarol.Persistence;

/// <summary>
/// The maintenance of the claims of <c>[Unique]</c> keys (C-16): a store writes them in every commit, this rebuilds them from
/// the streams (for a store that holds streams from before a declaration, or after a declaration changed) and drops a
/// tenant's (its erasure). The in-memory and the Npgsql store implement it; <see cref="UniqueClaimsEraser"/> takes part in
/// <c>EraseTenant</c>.
/// </summary>
public interface IUniqueClaims
{
    /// <summary>
    /// Recomputes the claims of <typeparamref name="T"/> from its streams in every tenant: loads each stream, reads its keys
    /// (<c>T.UniqueKeys</c>) and replaces the stored claims of the type (those of a key no longer declared go). A key that
    /// several streams hold stays with the stream that holds its claim now, else with the lowest stream id; the others are
    /// reported, not claimed, and keep their key until a decision changes it (their next commit with it fails). Safe to rerun.
    /// </summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <param name="cancellationToken">Cancels the rebuild (nothing is replaced then).</param>
    /// <returns>What was claimed, and the duplicates found.</returns>
    ValueTask<UniqueClaimsRebuild> RebuildUniqueClaims<T>(CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>;

    /// <summary>Deletes every claim of a <c>[Unique]</c> key in a tenant (its erasure): its keys become free.</summary>
    /// <param name="tenant">The tenant (<see cref="Guid.Empty"/> = no tenant).</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many claims were deleted.</returns>
    ValueTask<int> DeleteUniqueClaims(Guid tenant, CancellationToken cancellationToken);
}

/// <summary>The outcome of <see cref="IUniqueClaims.RebuildUniqueClaims{T}"/>.</summary>
/// <param name="StreamType">The aggregate's stream type.</param>
/// <param name="Streams">How many streams were read.</param>
/// <param name="Claims">How many claims are stored now.</param>
/// <param name="Duplicates">The keys several streams hold; empty when every key is unique.</param>
public sealed record UniqueClaimsRebuild(string StreamType, int Streams, int Claims, IReadOnlyList<UniqueDuplicate> Duplicates)
{
    /// <summary>
    /// The rebuild's choice, for a store implementing <see cref="IUniqueClaims"/>: one claim per (tenant, lookup, key) that some
    /// stream holds, kept by the stream that holds the claim now when it still has the key, else by the lowest stream id; and
    /// the duplicates, ordered by tenant, lookup and key.
    /// </summary>
    /// <param name="streams">Per stream: its tenant, id and keys (<see cref="StoreLookups.KeysOf{T}"/>, only the <c>unique:</c> ones).</param>
    /// <param name="current">The claims stored now: (tenant, lookup, key) → stream.</param>
    /// <param name="names">Each claim's lookup (<c>unique:&lt;Name&gt;</c>) → the key's <c>Name</c>.</param>
    /// <returns>The claims to store and the duplicates.</returns>
    public static (IReadOnlyList<UniqueClaim> Claims, IReadOnlyList<UniqueDuplicate> Duplicates) Choose(
        IEnumerable<(Guid Tenant, Guid Stream, IReadOnlyList<(string Lookup, string? Key)> Keys)> streams,
        IReadOnlyDictionary<(Guid Tenant, string Lookup, string Key), Guid> current,
        IReadOnlyDictionary<string, string> names)
    {
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(names);
        var holders = new Dictionary<(Guid Tenant, string Lookup, string Key), List<Guid>>();
        foreach (var (tenant, stream, keys) in streams)
        {
            foreach (var (lookup, key) in keys)
            {
                if (key is null)
                    continue;
                if (!holders.TryGetValue((tenant, lookup, key), out var list))
                    holders[(tenant, lookup, key)] = list = [];
                list.Add(stream);
            }
        }

        var claims = new List<UniqueClaim>(holders.Count);
        var duplicates = new List<UniqueDuplicate>();
        foreach (var ((tenant, lookup, key), list) in holders.OrderBy(static h => h.Key.Tenant).ThenBy(static h => h.Key.Lookup, StringComparer.Ordinal)
                     .ThenBy(static h => h.Key.Key, StringComparer.Ordinal))
        {
            list.Sort();
            var holder = current.TryGetValue((tenant, lookup, key), out var owner) && list.Contains(owner) ? owner : list[0];
            claims.Add(new UniqueClaim(tenant, lookup, key, holder));
            if (list.Count > 1)
                duplicates.Add(new UniqueDuplicate(tenant, names[lookup], key, holder, [.. list.Where(s => s != holder)]));
        }
        return (claims, duplicates);
    }
}

/// <summary>A stored claim of a <c>[Unique]</c> key.</summary>
/// <param name="Tenant">The tenant (<see cref="Guid.Empty"/> = no tenant).</param>
/// <param name="Lookup">The claim's lookup: <c>unique:&lt;Name&gt;</c>.</param>
/// <param name="Key">The key as stored.</param>
/// <param name="Stream">The stream that holds it.</param>
public sealed record UniqueClaim(Guid Tenant, string Lookup, string Key, Guid Stream);

/// <summary>A key that several streams of one tenant hold (found by a rebuild).</summary>
/// <param name="Tenant">The tenant (<see cref="Guid.Empty"/> = no tenant).</param>
/// <param name="Name">The key's <c>Name</c>.</param>
/// <param name="Key">The key as stored (normalized; its parts separated by U+001F).</param>
/// <param name="Holder">The stream that holds the claim.</param>
/// <param name="Others">The other streams with the same key, ordered by id.</param>
public sealed record UniqueDuplicate(Guid Tenant, string Name, string Key, Guid Holder, IReadOnlyList<Guid> Others);

/// <summary>
/// The erasure participant of unique-key claims: erasing a tenant (<c>DataSubjects.EraseTenant</c>) deletes its claims, so its
/// names are free. Registered with a store that implements <see cref="IUniqueClaims"/>.
/// </summary>
/// <param name="claims">The store.</param>
public sealed class UniqueClaimsEraser(IUniqueClaims claims) : ErasureParticipant
{
    /// <inheritdoc />
    public override string Name => "unique-claims";

    /// <summary>A subject's erasure leaves the claims: a <c>[Unique]</c> key is never personal data (TPRM037).</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="subject">The erased subject.</param>
    /// <param name="streams">The streams that held its data.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A completed task.</returns>
    public override ValueTask Forget(Guid tenant, Guid subject, IReadOnlyList<StreamRef> streams, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public override async ValueTask ForgetTenant(Guid tenant, CancellationToken cancellationToken)
        => await claims.DeleteUniqueClaims(tenant, cancellationToken).ConfigureAwait(false);
}
