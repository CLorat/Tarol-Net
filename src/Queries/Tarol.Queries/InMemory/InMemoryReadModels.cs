using System.Collections.Concurrent;
using Tarol.Results;

namespace Tarol.Queries;

/// <summary>
/// The read store of one projection version in memory (tests, prototypes): rows and checkpoint under one lock, the guarded
/// write, and the list query semantics of the Npgsql store (ordinal text, uuids by their bytes, the id tie-break).
/// Thread-safe.
/// </summary>
/// <typeparam name="TRow">The row record.</typeparam>
public sealed class InMemoryReadModelStore<TRow> : IReadModelStore<TRow>, IInMemoryRollups
    where TRow : class, IProjection<TRow>
{
    private readonly Lock _gate = new();
    private readonly Dictionary<RowKey, Versioned<TRow>> _rows = [];
    private ProjectionCheckpoint _checkpoint;
    private int _refused;

    /// <summary>Every stored row (all tenants), in no particular order.</summary>
    public IReadOnlyList<Versioned<TRow>> Rows
    {
        get
        {
            lock (_gate)
                return [.. _rows.Values];
        }
    }

    /// <summary>How many writes the checkpoint guard refused (tests of two runners).</summary>
    public int Refused => Volatile.Read(ref _refused);

    /// <summary>
    /// The read stores the copied members read from (<see cref="IProjection{TRow}.Copies"/>, §21); <see cref="InMemoryReadModels"/>
    /// sets itself. A store without it refuses a row with copies.
    /// </summary>
    public IReadModels? ReadModels { get; init; }

    /// <inheritdoc />
    public ValueTask Prepare(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask<ProjectionCheckpoint> Checkpoint(CancellationToken cancellationToken)
    {
        lock (_gate)
            return ValueTask.FromResult(_checkpoint);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyDictionary<RowKey, Versioned<TRow>>> Load(IReadOnlyCollection<RowKey> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();
        var found = new Dictionary<RowKey, Versioned<TRow>>(keys.Count);
        lock (_gate)
        {
            foreach (var key in keys)
                if (_rows.TryGetValue(key, out var row))
                    found[key] = row;
        }
        return ValueTask.FromResult<IReadOnlyDictionary<RowKey, Versioned<TRow>>>(found);
    }

    /// <inheritdoc />
    public async ValueTask<bool> Write(ProjectionBatch<TRow> batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();
        var gate = RollupGate();
        if (gate is not null)
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // §21: the referenced values are read before the lock (another store's lock is never taken inside this one)
            var copies = ProjectionCopies<TRow>.Any
                ? await ProjectionCopies<TRow>.Load(Models(), batch.Rows, batch.Referenced, cancellationToken).ConfigureAwait(false)
                : null;
            // §23: this row's rollups from the referencing rows as they are (the rollup gate keeps them still)
            var rollups = ProjectionRollups<TRow>.Any && batch.Rows.Count > 0
                ? ProjectionRollups<TRow>.Compute(Models(), AsWritten(batch.Rows))
                : null;
            var changes = new List<(Guid, TRow?, TRow?)>();
            bool became;
            lock (_gate)
            {
                if (_checkpoint.Position != batch.From || _checkpoint.State > batch.State)
                {
                    _refused++;
                    return false;
                }
                became = _checkpoint.State != ProjectionState.Current && batch.State == ProjectionState.Current;
                foreach (var row in batch.Rows)
                    if (!_rows.TryGetValue(row.Key, out var old) || old.Version < row.Version)
                    {
                        var next = copies?.Apply(row) ?? row;
                        if (rollups is not null)
                            next = ProjectionRollups<TRow>.Apply(next, rollups);
                        changes.Add((row.Key.Tenant, old?.Row, next.Row));
                        _rows[row.Key] = next;
                    }
                if (copies is not null && batch.Referenced.Count > 0)
                    foreach (var row in _rows.Values.Where(copies.References).ToList())
                    {
                        var next = copies.Apply(row);
                        changes.Add((row.Key.Tenant, row.Row, next.Row));
                        _rows[row.Key] = next;
                    }
                _checkpoint = new ProjectionCheckpoint(batch.To, batch.State);
            }
            Recompute(changes, became);
            return true;
        }
        finally
        {
            gate?.Release();
        }
    }

    /// <summary>Test hook (§23): a store that leaves the rollups of other projections stale, to show a test fails without the recompute.</summary>
    internal bool SkipDependents { get; set; }

    // §23: the rollups of other projections over this one, recomputed for the rows the changes referenced before and after; all
    // of them once this projection has become current (a rebuild of it may leave rollups computed from its partial table)
    private void Recompute(List<(Guid Tenant, TRow? Before, TRow? After)> changes, bool all)
    {
        if (ReadModels is not { } models || ProjectionRollups<TRow>.Dependents.Count == 0 || SkipDependents)
            return;
        if (all)
        {
            foreach (var dependent in ProjectionRollups<TRow>.Dependents)
                (dependent.Store(models) as IInMemoryRollups)?.Recompute(null, null);
            return;
        }
        foreach (var (dependent, touched) in ProjectionRollups<TRow>.Touched(changes))
            (dependent.Store(models) as IInMemoryRollups)?.Recompute(touched, dependent.MatchedBy);
    }

    // the rows a write stores, by key: their rollups are computed from the values they are written with (§29: On, AndOn)
    private static Dictionary<RowKey, TRow> AsWritten(IEnumerable<Versioned<TRow>> rows)
    {
        var written = new Dictionary<RowKey, TRow>();
        foreach (var row in rows)
            written[row.Key] = row.Row;
        return written;
    }

    /// <inheritdoc />
    void IInMemoryRollups.Recompute(IReadOnlySet<RowKey>? keys, string? on)
    {
        var models = Models();
        Dictionary<RowKey, TRow> wanted;
        lock (_gate)
        {
            if (keys is not null && on is not null)
            {
                // §29: the touched keys are values of the column On: the rows holding one of them
                var column = TRow.Columns.First(c => c.Member == on);
                keys = _rows.Values.Where(r => column.Value(r.Row) is Guid value && keys.Contains(new RowKey(r.Key.Tenant, value)))
                    .Select(static r => r.Key).ToHashSet();
            }
            var chosen = keys is null ? _rows.Keys.ToHashSet()
                : ProjectionRollups<TRow>.Above(keys, k => _rows.TryGetValue(k, out var r) ? r.Row : null).Where(_rows.ContainsKey).ToHashSet();   // §27: and the rows above
            wanted = chosen.ToDictionary(static k => k, k => _rows[k].Row);
        }
        if (wanted.Count == 0)
            return;
        var values = ProjectionRollups<TRow>.Compute(models, wanted);           // other stores' rows, outside this store's lock
        var changes = new List<(Guid, TRow?, TRow?)>();
        lock (_gate)
            foreach (var key in wanted.Keys)
                if (_rows.TryGetValue(key, out var row) && ProjectionRollups<TRow>.Apply(row, values) is var next && !ReferenceEquals(next, row))
                {
                    _rows[key] = next;
                    changes.Add((key.Tenant, row.Row, next.Row));
                }
        // §29: a rollup over these rows' rollups is recomputed in turn (the rollup gate is still held)
        Recompute(changes, false);
    }

    // every write of a row that takes part in a rollup holds the gate of its InMemoryReadModels: the referencing and the
    // referenced rows stay still while a rollup is computed and written
    private SemaphoreSlim? RollupGate() => ProjectionRollups<TRow>.Participates ? (ReadModels as InMemoryReadModels)?.RollupGate ?? FallbackGate : null;

    private static readonly SemaphoreSlim FallbackGate = new(1, 1);

    /// <inheritdoc />
    public ValueTask<int> ClearCopies(IReadOnlyCollection<RowKey> referenced, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(referenced);
        var set = referenced as IReadOnlySet<RowKey> ?? referenced.ToHashSet();
        return Recopy(referenced, r => ProjectionCopies<TRow>.Clear(r, set), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<int> RefreshCopies(IReadOnlyCollection<RowKey> referenced, ProjectionCopies<TRow> copies, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(referenced);
        ArgumentNullException.ThrowIfNull(copies);
        return Recopy(referenced, r => copies.References(r) ? copies.Apply(r) : r, cancellationToken);
    }

    private async ValueTask<int> Recopy(IReadOnlyCollection<RowKey> referenced, Func<Versioned<TRow>, Versioned<TRow>> copy, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ProjectionCopies<TRow>.Any || referenced.Count == 0)
            return 0;
        var gate = RollupGate();
        if (gate is not null)
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var changes = new List<(Guid, TRow?, TRow?)>();
            lock (_gate)
                foreach (var row in _rows.Values.ToList())
                    if (copy(row) is var next && !ReferenceEquals(next, row))
                    {
                        _rows[row.Key] = next;
                        changes.Add((row.Key.Tenant, row.Row, next.Row));
                    }
            Recompute(changes, false);
            return changes.Count;
        }
        finally
        {
            gate?.Release();
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyCollection<RowKey>> Referencing(ProjectionColumn<TRow> reference, IReadOnlyCollection<RowKey> referenced, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(referenced);
        cancellationToken.ThrowIfCancellationRequested();
        var set = referenced as IReadOnlySet<RowKey> ?? referenced.ToHashSet();
        lock (_gate)
            return ValueTask.FromResult<IReadOnlyCollection<RowKey>>(
                [.. _rows.Values.Where(r => reference.Value(r.Row) is Guid id && set.Contains(new RowKey(r.Key.Tenant, id))).Select(static r => r.Key)]);
    }

    private IReadModels Models() => ReadModels ?? throw new InvalidOperationException(
        $"{typeof(TRow).Name} copies members of other projections' rows ([From]) or rolls them up ([Count], [Collect]); create its store through InMemoryReadModels, which reads the other rows.");

    /// <inheritdoc />
    public async ValueTask Replace(IReadOnlyList<Versioned<TRow>> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        cancellationToken.ThrowIfCancellationRequested();
        var gate = RollupGate();
        if (gate is not null)
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // §23: a re-fold does not see the referencing rows: its rollups are computed here, like a write's
            var rollups = ProjectionRollups<TRow>.Any && rows.Count > 0
                ? ProjectionRollups<TRow>.Compute(Models(), AsWritten(rows))
                : null;
            var changes = new List<(Guid, TRow?, TRow?)>();
            lock (_gate)
                foreach (var row in rows)
                {
                    var next = rollups is null ? row : ProjectionRollups<TRow>.Apply(row, rollups);
                    changes.Add((row.Key.Tenant, _rows.TryGetValue(row.Key, out var old) ? old.Row : null, next.Row));
                    _rows[row.Key] = next;
                }
            Recompute(changes, false);
        }
        finally
        {
            gate?.Release();
        }
    }

    /// <inheritdoc />
    public ValueTask<int> Remove(IReadOnlyCollection<RowKey> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();
        var wanted = keys.ToHashSet();
        return RemoveWhere(r => wanted.Contains(r.Key), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<int> RemoveStreams(IReadOnlyCollection<RowKey> streams, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(streams);
        cancellationToken.ThrowIfCancellationRequested();
        var wanted = streams.ToHashSet();
        return RemoveWhere(r => wanted.Contains(new RowKey(r.Key.Tenant, r.Stream)), cancellationToken);
    }

    private async ValueTask<int> RemoveWhere(Func<Versioned<TRow>, bool> match, CancellationToken cancellationToken)
    {
        var gate = RollupGate();
        if (gate is not null)
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var changes = new List<(Guid, TRow?, TRow?)>();
            lock (_gate)
                foreach (var row in _rows.Values.Where(match).ToList())
                    if (_rows.Remove(row.Key))
                        changes.Add((row.Key.Tenant, row.Row, null));
            Recompute(changes, false);
            return changes.Count;
        }
        finally
        {
            gate?.Release();
        }
    }

    /// <inheritdoc />
    public ValueTask<Versioned<TRow>?> Find(RowKey key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            return ValueTask.FromResult(_rows.TryGetValue(key, out var row) ? row : null);
    }

    /// <inheritdoc />
    public ValueTask<Result<Page<TRow>>> Search(ListQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        var planned = ListQueryPlan<TRow>.Create(query);
        if (!planned.TryGetValue(out ListQueryPlan<TRow>? plan))
            return ValueTask.FromResult<Result<Page<TRow>>>(planned.TryGetValue(out Violation? invalid) ? invalid : Error.Internal("Query.Plan"));
        List<Versioned<TRow>> matching;
        ProjectionCheckpoint checkpoint;
        lock (_gate)
        {
            checkpoint = _checkpoint;
            matching = [.. _rows.Values.Where(r => r.Key.Tenant == query.Tenant && plan.Matches(r))];
        }
        var sign = query.Descending ? -1 : 1;
        matching.Sort((a, b) => sign * Compare(plan.Sort, a, b));
        IEnumerable<Versioned<TRow>> rows = matching;
        if (plan.HasCursor)
            rows = rows.Where(r => sign * CompareToCursor(plan, r) > 0);
        else if (plan.Offset > 0)
            rows = rows.Skip(plan.Offset);
        var page = plan.ToPage([.. rows.Take(plan.Limit + 1)], checkpoint.Position, query.Count ? matching.Count : null,
            plan.Facets.Count > 0 ? plan.CountFacets(matching) : null);
        return ValueTask.FromResult<Result<Page<TRow>>>(page);
    }

    private static int Compare(ProjectionColumn<TRow>? sort, Versioned<TRow> a, Versioned<TRow> b)
    {
        var bySort = sort is null ? 0 : sort.CompareTo(a.Row, sort.Value(b.Row));
        return bySort != 0 ? bySort : ColumnValues.CompareIds(a.Key.Id, b.Key.Id);
    }

    private static int CompareToCursor(ListQueryPlan<TRow> plan, Versioned<TRow> row)
    {
        var bySort = plan.Sort is null ? 0 : plan.Sort.CompareTo(row.Row, plan.CursorValue);
        return bySort != 0 ? bySort : ColumnValues.CompareIds(row.Key.Id, plan.CursorId);
    }
}

/// <summary>The in-memory read stores of an application: one <see cref="InMemoryReadModelStore{TRow}"/> per row type.</summary>
public sealed class InMemoryReadModels : IReadModels
{
    private readonly ConcurrentDictionary<Type, object> _stores = new();

    /// <inheritdoc />
    IReadModelStore<TRow> IReadModels.Store<TRow>() => Store<TRow>();

    /// <summary>The typed in-memory store of <typeparamref name="TRow"/> (inspect its rows in tests).</summary>
    /// <typeparam name="TRow">The row record.</typeparam>
    /// <returns>The store.</returns>
    public InMemoryReadModelStore<TRow> Store<TRow>()
        where TRow : class, IProjection<TRow>
        => (InMemoryReadModelStore<TRow>)_stores.GetOrAdd(typeof(TRow), _ =>
        {
            ProjectionRollups<TRow>.Register();
            return new InMemoryReadModelStore<TRow> { ReadModels = this };
        });

    /// <summary>Held by every write of a row that takes part in a rollup (§23), so the rows a rollup is computed from stay still.</summary>
    internal SemaphoreSlim RollupGate { get; } = new(1, 1);
}

/// <summary>An in-memory store whose rows hold rollups: recomputes them (all rows for <see langword="null"/>).</summary>
internal interface IInMemoryRollups
{
    /// <summary>Recomputes <paramref name="keys"/> (all rows for <see langword="null"/>); with <paramref name="on"/> the keys are values of that column (§29).</summary>
    void Recompute(IReadOnlySet<RowKey>? keys, string? on);
}
