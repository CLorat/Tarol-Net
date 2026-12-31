using Tarol.Persistence;
using Tarol.Results;

namespace Tarol.Queries;

/// <summary>The key of a per-stream row: the tenant (<see cref="Guid.Empty"/> for none) and the stream id.</summary>
/// <param name="Tenant">The tenant.</param>
/// <param name="Id">The stream id.</param>
public readonly record struct RowKey(Guid Tenant, Guid Id);

/// <summary>A row with its key and the stream version it reflects (events at or below it are skipped on a replay).</summary>
/// <typeparam name="TRow">The row record.</typeparam>
/// <param name="Key">The key.</param>
/// <param name="Version">The version of the last event applied.</param>
/// <param name="Row">The row.</param>
public sealed record Versioned<TRow>(RowKey Key, long Version, TRow Row)
{
    /// <summary>The row's stream: the key's id for a row per stream; the aggregate's stream for a row per entity (TN-54).</summary>
    public Guid Stream
    {
        get => field == Guid.Empty ? Key.Id : field;
        init;
    }
}

/// <summary>Whether a projection version is still catching up with the feed (QR-3: lists answer 503 while it builds).</summary>
public enum ProjectionState
{
    /// <summary>Reading the feed from the start; its rows are incomplete.</summary>
    Building,

    /// <summary>
    /// Has once handled every commit there was, also those an open transaction held back; its rows lag the commits by the
    /// projection's lag only. It never goes back to <see cref="Building"/>.
    /// </summary>
    Current,
}

/// <summary>The stored progress of a projection version.</summary>
/// <param name="Position">The position of the last event the projection handled.</param>
/// <param name="State">Building or current.</param>
public readonly record struct ProjectionCheckpoint(GlobalPosition Position, ProjectionState State);

/// <summary>One write of the host: the changed rows and the checkpoint move, applied together or not at all.</summary>
/// <typeparam name="TRow">The row record.</typeparam>
/// <param name="Rows">The rows that changed in the batch (one per stream, at its last version).</param>
/// <param name="From">The checkpoint the batch read after; the write is refused when the stored one differs (another runner).</param>
/// <param name="To">The position of the batch's last event (equal to <paramref name="From"/> when only the state changes).</param>
/// <param name="State">The state after the batch.</param>
public sealed record ProjectionBatch<TRow>(IReadOnlyList<Versioned<TRow>> Rows, GlobalPosition From, GlobalPosition To, ProjectionState State)
{
    /// <summary>
    /// The streams of the aggregates <typeparamref name="TRow"/> copies from (<c>IProjection&lt;TRow&gt;.Copies</c>) that the
    /// batch read events of, as (tenant, stream id): the store re-copies the value into every row referencing one of them.
    /// Empty by default.
    /// </summary>
    public IReadOnlyCollection<RowKey> Referenced { get; init; } = [];
}

/// <summary>
/// Where the rows and the checkpoint of one projection version live: <see cref="InMemoryReadModelStore{TRow}"/>, or the
/// read table of <c>Tarol.Queries.Npgsql</c>. Every read is tenant-scoped.
/// </summary>
/// <typeparam name="TRow">The row record.</typeparam>
public interface IReadModelStore<TRow>
    where TRow : class, IProjection<TRow>
{
    /// <summary>Creates the table and the checkpoint row if they do not exist (idempotent).</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask Prepare(CancellationToken cancellationToken);

    /// <summary>The stored checkpoint (<see cref="GlobalPosition.Start"/> and building before the first batch).</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The checkpoint.</returns>
    ValueTask<ProjectionCheckpoint> Checkpoint(CancellationToken cancellationToken);

    /// <summary>The stored rows of <paramref name="keys"/> (missing keys are absent).</summary>
    /// <param name="keys">The keys.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The rows by key.</returns>
    ValueTask<IReadOnlyDictionary<RowKey, Versioned<TRow>>> Load(IReadOnlyCollection<RowKey> keys, CancellationToken cancellationToken);

    /// <summary>
    /// Writes a batch: first moves the checkpoint from <see cref="ProjectionBatch{TRow}.From"/> to
    /// <see cref="ProjectionBatch{TRow}.To"/> (guarded: it must still be at <c>From</c>, and a current projection
    /// is not taken back to <see cref="ProjectionState.Building"/>), then upserts the rows whose version is above the stored
    /// one, in one transaction.
    /// </summary>
    /// <param name="batch">The batch.</param>
    /// <param name="cancellationToken">Cancels the write (nothing is written).</param>
    /// <returns><see langword="false"/> when another runner moved the checkpoint or made the projection current: nothing was written.</returns>
    ValueTask<bool> Write(ProjectionBatch<TRow> batch, CancellationToken cancellationToken);

    /// <summary>One row by key, within its tenant.</summary>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The row, or <see langword="null"/>.</returns>
    ValueTask<Versioned<TRow>?> Find(RowKey key, CancellationToken cancellationToken);

    /// <summary>A page of a list query (<see cref="ListQuery"/>: tenant, equality filters, sort, cursor or offset, limit).</summary>
    /// <param name="query">The query.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The page, or <see cref="Invalid"/> for a bad cursor, limit or offset (HTTP 400).</returns>
    /// <exception cref="ArgumentException">A filter or the sort names no column of the projection (a programming error).</exception>
    ValueTask<Result<Page<TRow>>> Search(ListQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces rows whatever their stored version (an erasure's re-fold, DP-5): the checkpoint does not move, and the rows
    /// carry the stream version of their last event. Unlike <see cref="Write"/>, a row at the same version is rewritten.
    /// </summary>
    /// <param name="rows">The rows.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask Replace(IReadOnlyList<Versioned<TRow>> rows, CancellationToken cancellationToken);

    /// <summary>Deletes rows (a re-fold that yields no row, or retention, DP-7); the checkpoint does not move.</summary>
    /// <param name="keys">The rows' keys.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many rows were deleted.</returns>
    ValueTask<int> Remove(IReadOnlyCollection<RowKey> keys, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes every row of the given streams (erasure and retention, TN-54): a row per stream is its key; rows per entity are found by
    /// their stream. The default removes by key, which is right for rows per stream.
    /// </summary>
    /// <param name="streams">(tenant, stream id) of each stream.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many rows were deleted.</returns>
    ValueTask<int> RemoveStreams(IReadOnlyCollection<RowKey> streams, CancellationToken cancellationToken) => Remove(streams, cancellationToken);

    /// <summary>
    /// The read stores the copied members of <typeparamref name="TRow"/> read from (<see cref="IProjection{TRow}.Copies"/>):
    /// set by <see cref="InMemoryReadModels"/> and <c>NpgsqlReadModels</c> on the stores they create. <see langword="null"/>
    /// (the default) for a store that keeps no copies; a projection with copies refuses such a store.
    /// </summary>
    IReadModels? ReadModels => null;

    /// <summary>
    /// The keys of the rows whose <paramref name="reference"/> column (a <see cref="ColumnType.Uuid"/>) holds one of
    /// <paramref name="referenced"/>'s ids in the same tenant: a chain of copies (a link copying its component's copy of the
    /// system's name) finds the rows a referenced change reached (docs/migration/queries.md §21). The default throws.
    /// </summary>
    /// <param name="reference">The reference column.</param>
    /// <param name="referenced">The referenced rows, as (tenant, id).</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The keys.</returns>
    /// <exception cref="NotSupportedException">The store does not implement this.</exception>
    ValueTask<IReadOnlyCollection<RowKey>> Referencing(ProjectionColumn<TRow> reference, IReadOnlyCollection<RowKey> referenced, CancellationToken cancellationToken)
        => throw new NotSupportedException($"{GetType().Name} cannot find the rows of {typeof(TRow).Name} by a reference column.");

    /// <summary>
    /// Clears the copied members whose reference is one of <paramref name="referenced"/> (erased or deleted streams of a
    /// referenced aggregate, as (tenant, stream id)): an erasure or retention changes the referenced rows without a feed event
    /// (docs/migration/queries.md §21). The checkpoint does not move. The default answers 0 for a row without copies and throws
    /// otherwise.
    /// </summary>
    /// <param name="referenced">The referenced streams.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many rows changed.</returns>
    /// <exception cref="NotSupportedException">The row has copies and the store does not implement this.</exception>
    ValueTask<int> ClearCopies(IReadOnlyCollection<RowKey> referenced, CancellationToken cancellationToken)
        => TRow.Copies.Count == 0 ? ValueTask.FromResult(0) : throw new NotSupportedException($"{GetType().Name} keeps no copies of {typeof(TRow).Name}.");

    /// <summary>
    /// Sets the copied members of the rows that reference one of <paramref name="referenced"/> from <paramref name="copies"/>: the
    /// referenced rows lost what they had copied from an erased or deleted stream themselves (a chain, docs/migration/queries.md §21.2).
    /// The checkpoint does not move. The default finds the rows, loads and replaces them, without a guard against a batch written meanwhile.
    /// </summary>
    /// <param name="referenced">The referenced rows whose copies changed.</param>
    /// <param name="copies">Their values.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>How many rows changed.</returns>
    async ValueTask<int> RefreshCopies(IReadOnlyCollection<RowKey> referenced, ProjectionCopies<TRow> copies, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(referenced);
        ArgumentNullException.ThrowIfNull(copies);
        if (referenced.Count == 0)
            return 0;
        var keys = new HashSet<RowKey>();
        foreach (var copy in TRow.Copies)
            keys.UnionWith(await Referencing(copy.ReferenceColumn, referenced, cancellationToken).ConfigureAwait(false));
        var rows = await Load(keys, cancellationToken).ConfigureAwait(false);
        var changed = rows.Values.Select(copies.Apply).Where(r => !ReferenceEquals(r, rows[r.Key])).ToList();
        if (changed.Count > 0)
            await Replace(changed, cancellationToken).ConfigureAwait(false);
        return changed.Count;
    }
}

/// <summary>The read stores of an application, one per projection version (<c>UseInMemoryReadModels</c>, <c>UseNpgsqlReadModels</c>).</summary>
public interface IReadModels
{
    /// <summary>The store of <typeparamref name="TRow"/>'s current version.</summary>
    /// <typeparam name="TRow">The row record.</typeparam>
    /// <returns>The store (the same instance on every call).</returns>
    IReadModelStore<TRow> Store<TRow>()
        where TRow : class, IProjection<TRow>;
}
