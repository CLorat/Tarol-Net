namespace Tarol.Queries;

/// <summary>
/// One copied member of a row (<see cref="FromAttribute{TFrom}"/>, generated into <see cref="IProjection{TRow}.Copies"/>): the
/// member, the reference column holding the referenced row's id, and the referenced projection. The stores keep it in step
/// (<see cref="ProjectionCopies{TRow}"/>); docs/migration/queries.md §21 explains the ordering.
/// </summary>
/// <typeparam name="TRow">The row record holding the copy.</typeparam>
public abstract class ProjectionCopy<TRow>
    where TRow : class, IProjection<TRow>
{
    private ProjectionColumn<TRow>? _column;
    private ProjectionColumn<TRow>? _referenceColumn;

    private protected ProjectionCopy(string member, string reference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        Member = member;
        Reference = reference;
    }

    /// <summary>The row member holding the copy (<c>SystemName</c>).</summary>
    public string Member { get; }

    /// <summary>The row member holding the referenced row's id (<c>System</c>).</summary>
    public string Reference { get; }

    /// <summary>The copy's column.</summary>
    public ProjectionColumn<TRow> Column => _column ??= ColumnOf(Member);

    /// <summary>The reference column (a <see cref="ColumnType.Uuid"/>); the Npgsql read table indexes it with the tenant.</summary>
    public ProjectionColumn<TRow> ReferenceColumn => _referenceColumn ??= ColumnOf(Reference);

    /// <summary>The referenced projection's name.</summary>
    public abstract string FromName { get; }

    /// <summary>The referenced projection's version.</summary>
    public abstract int FromVersion { get; }

    /// <summary>The stream type of the referenced projection: its events are the ones that change a referenced row.</summary>
    public abstract string FromStreamType { get; }

    /// <summary>The referenced row's id in <paramref name="row"/>, or <see langword="null"/> when it references none (<see cref="Guid.Empty"/> counts as none).</summary>
    /// <param name="row">The row.</param>
    /// <returns>The id.</returns>
    public abstract Guid? ReferenceOf(TRow row);

    internal abstract ValueTask<ProjectionCheckpoint> FromCheckpoint(IReadModels models, CancellationToken cancellationToken);

    internal abstract ValueTask<CopyValues> Load(IReadModels models, IReadOnlyCollection<RowKey> referenced, CancellationToken cancellationToken);

    internal abstract TRow Clear(TRow row);

    // the projections this one copies from, transitively: a cycle would wait on itself forever
    internal abstract void Visit(List<(string Name, int Version)> path);

    // the stream types whose events may change a referenced row: the referenced projection's own and, through a chain, those it copies from
    internal abstract void StreamTypes(HashSet<string> types, HashSet<(string, int)> seen);

    // the stream types whose values reach the referenced row only through its own copies
    internal abstract void Chained(HashSet<string> types);

    // the referenced rows the touched streams (by stream type) may have changed: their own streams, and through a chain the
    // referenced rows whose own copies reference a changed row
    internal abstract ValueTask<HashSet<RowKey>> Changed(IReadModels models, IReadOnlyDictionary<string, HashSet<RowKey>> touched, CancellationToken cancellationToken);

    // an erasure (§21.2): the referenced rows that hold a copy of an erased stream's row, erased streams excluded, and their values
    // without what they copied from it, whether their own copies were cleared already or not
    internal abstract ValueTask<(IReadOnlyCollection<RowKey> Referenced, CopyValues Values)> Erased(IReadModels models, IReadOnlyDictionary<string, HashSet<RowKey>> erased,
        CancellationToken cancellationToken);

    // the rows with this copy as it reads once the erased streams' copies are cleared all along the chain
    internal abstract ValueTask<IReadOnlyList<Versioned<TRow>>> Erase(IReadModels models, IReadOnlyList<Versioned<TRow>> rows, IReadOnlyDictionary<string, HashSet<RowKey>> erased,
        CancellationToken cancellationToken);

    // ProjectionTest: the referenced projection's host, and the hosts it needs in turn
    internal abstract IEnumerable<ProjectionHost> Hosts(Persistence.IEventFeed feed, IReadModels models, ProjectionOptions? options, HashSet<(string, int)> seen);

    private static ProjectionColumn<TRow> ColumnOf(string member)
        => TRow.Columns.FirstOrDefault(c => c.Member == member)
           ?? throw new InvalidOperationException($"'{member}' of {typeof(TRow).Name} is not a column; the generator checks this (TQRY007).");

    /// <summary>The loaded referenced values of one copy: applies them to rows.</summary>
    internal abstract class CopyValues
    {
        /// <summary>The row with the copy set from the loaded values; the same instance when it is unchanged or its reference was not loaded.</summary>
        public abstract TRow Apply(Guid tenant, TRow row);
    }
}

/// <summary>
/// The generated descriptor of a copied member: <c>new ProjectionCopy&lt;ComponentRow, SystemRow, string&gt;("SystemName",
/// "System", static r =&gt; r.System, static s =&gt; s.Name, static (r, v) =&gt; r with { SystemName = v }, "")</c>. No reflection.
/// </summary>
/// <typeparam name="TRow">The row record holding the copy.</typeparam>
/// <typeparam name="TFrom">The referenced row record.</typeparam>
/// <typeparam name="TValue">The copied member's type.</typeparam>
public sealed class ProjectionCopy<TRow, TFrom, TValue> : ProjectionCopy<TRow>
    where TRow : class, IProjection<TRow>
    where TFrom : class, IProjection<TFrom>
{
    private readonly Func<TRow, Guid?> _reference;
    private readonly Func<TFrom, TValue> _value;
    private readonly Func<TRow, TValue> _current;
    private readonly Func<TRow, TValue, TRow> _with;
    private readonly TValue _empty;

    /// <summary>Creates the descriptor (generated code).</summary>
    /// <param name="member">The row member holding the copy.</param>
    /// <param name="reference">The row member holding the referenced row's id.</param>
    /// <param name="referenceOf">Reads the referenced row's id.</param>
    /// <param name="value">Reads the copied member of a referenced row.</param>
    /// <param name="current">Reads the copy of a row.</param>
    /// <param name="with">Returns the row with another copy (<c>r with { SystemName = v }</c>).</param>
    /// <param name="empty">The value without a referenced row.</param>
    public ProjectionCopy(string member, string reference, Func<TRow, Guid?> referenceOf, Func<TFrom, TValue> value, Func<TRow, TValue> current,
        Func<TRow, TValue, TRow> with, TValue empty)
        : base(member, reference)
    {
        ArgumentNullException.ThrowIfNull(referenceOf);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(with);
        _reference = referenceOf;
        _value = value;
        _current = current;
        _with = with;
        _empty = empty;
    }

    /// <inheritdoc />
    public override string FromName => TFrom.Name;

    /// <inheritdoc />
    public override int FromVersion => TFrom.Version;

    /// <inheritdoc />
    public override string FromStreamType => TFrom.StreamType;

    /// <inheritdoc />
    public override Guid? ReferenceOf(TRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return _reference(row) is { } id && id != Guid.Empty ? id : null;
    }

    internal override ValueTask<ProjectionCheckpoint> FromCheckpoint(IReadModels models, CancellationToken cancellationToken)
        => models.Store<TFrom>().Checkpoint(cancellationToken);

    internal override async ValueTask<CopyValues> Load(IReadModels models, IReadOnlyCollection<RowKey> referenced, CancellationToken cancellationToken)
    {
        var rows = referenced.Count == 0
            ? new Dictionary<RowKey, Versioned<TFrom>>()
            : await models.Store<TFrom>().Load(referenced, cancellationToken).ConfigureAwait(false);
        var values = new Dictionary<RowKey, TValue>(referenced.Count);
        foreach (var key in referenced)
            values[key] = rows.TryGetValue(key, out var row) ? _value(row.Row) : _empty;
        return new Values(this, values);
    }

    internal override TRow Clear(TRow row) => Set(row, _empty);

    internal override void Visit(List<(string Name, int Version)> path)
    {
        var at = (TFrom.Name, TFrom.Version);
        if (path.Contains(at))
            throw new InvalidOperationException(
                $"The copies of '{path[0].Name}' v{path[0].Version} form a cycle: {string.Join(" -> ", path.Append(at).Select(static p => $"'{p.Name}' v{p.Version}"))}. "
                + "Each projection would wait for the other; copy in one direction only.");
        path.Add(at);
        foreach (var copy in TFrom.Copies)
            copy.Visit(path);
        path.RemoveAt(path.Count - 1);
    }

    internal override void StreamTypes(HashSet<string> types, HashSet<(string, int)> seen)
    {
        if (!seen.Add((TFrom.Name, TFrom.Version)))
            return;
        types.Add(TFrom.StreamType);
        foreach (var copy in TFrom.Copies)
            copy.StreamTypes(types, seen);
    }

    internal override void Chained(HashSet<string> types) => types.UnionWith(ProjectionCopies<TFrom>.StreamTypes);

    internal override async ValueTask<HashSet<RowKey>> Changed(IReadModels models, IReadOnlyDictionary<string, HashSet<RowKey>> touched, CancellationToken cancellationToken)
    {
        var changed = touched.TryGetValue(TFrom.StreamType, out var own) ? new HashSet<RowKey>(own) : [];
        foreach (var copy in TFrom.Copies)
        {
            var reached = await copy.Changed(models, touched, cancellationToken).ConfigureAwait(false);
            if (reached.Count > 0)
                changed.UnionWith(await models.Store<TFrom>().Referencing(copy.ReferenceColumn, reached, cancellationToken).ConfigureAwait(false));
        }
        return changed;
    }

    internal override async ValueTask<(IReadOnlyCollection<RowKey> Referenced, CopyValues Values)> Erased(IReadModels models,
        IReadOnlyDictionary<string, HashSet<RowKey>> erased, CancellationToken cancellationToken)
    {
        var referenced = await Changed(models, erased, cancellationToken).ConfigureAwait(false);
        if (erased.TryGetValue(TFrom.StreamType, out var own))
            referenced.ExceptWith(own);
        return (referenced, await LoadErased(models, referenced, erased, cancellationToken).ConfigureAwait(false));
    }

    // a referenced row that is not stored says nothing: the copy stays as it is
    private async ValueTask<Values> LoadErased(IReadModels models, HashSet<RowKey> referenced, IReadOnlyDictionary<string, HashSet<RowKey>> erased, CancellationToken cancellationToken)
    {
        IReadOnlyList<Versioned<TFrom>> rows = referenced.Count == 0 ? [] : [.. (await models.Store<TFrom>().Load(referenced, cancellationToken).ConfigureAwait(false)).Values];
        if (rows.Count > 0)
            foreach (var copy in TFrom.Copies)
                rows = await copy.Erase(models, rows, erased, cancellationToken).ConfigureAwait(false);
        return new Values(this, rows.ToDictionary(static r => r.Key, r => _value(r.Row)));
    }

    internal override async ValueTask<IReadOnlyList<Versioned<TRow>>> Erase(IReadModels models, IReadOnlyList<Versioned<TRow>> rows,
        IReadOnlyDictionary<string, HashSet<RowKey>> erased, CancellationToken cancellationToken)
    {
        var own = erased.GetValueOrDefault(TFrom.StreamType);
        var others = new HashSet<RowKey>();
        foreach (var row in rows)
            if (ReferenceOf(row.Row) is { } id && new RowKey(row.Key.Tenant, id) is var key && own?.Contains(key) != true)
                others.Add(key);
        var values = TFrom.Copies.Count == 0 ? null : await LoadErased(models, others, erased, cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(row =>
        {
            var next = ReferenceOf(row.Row) is { } id && own?.Contains(new RowKey(row.Key.Tenant, id)) == true ? Clear(row.Row)
                : values?.Apply(row.Key.Tenant, row.Row) ?? row.Row;
            return ReferenceEquals(next, row.Row) ? row : row with { Row = next };
        })];
    }

    internal override IEnumerable<ProjectionHost> Hosts(Persistence.IEventFeed feed, IReadModels models, ProjectionOptions? options, HashSet<(string, int)> seen)
    {
        if (!seen.Add((TFrom.Name, TFrom.Version)))
            yield break;
        foreach (var copy in TFrom.Copies)
            foreach (var host in copy.Hosts(feed, models, options, seen))
                yield return host;
        yield return new ProjectionHost<TFrom>(feed, models.Store<TFrom>(), options);
    }

    private TRow Set(TRow row, TValue value) => EqualityComparer<TValue>.Default.Equals(_current(row), value) ? row : _with(row, value);

    private sealed class Values(ProjectionCopy<TRow, TFrom, TValue> copy, Dictionary<RowKey, TValue> values) : CopyValues
    {
        public override TRow Apply(Guid tenant, TRow row)
        {
            if (copy._reference(row) is not { } id || id == Guid.Empty)
                return copy.Set(row, copy._empty);
            return values.TryGetValue(new RowKey(tenant, id), out var value) ? copy.Set(row, value) : row;
        }
    }
}

/// <summary>
/// Keeps the copies of <typeparamref name="TRow"/> (<see cref="IProjection{TRow}.Copies"/>) in step: the read stores call it
/// in <see cref="IReadModelStore{TRow}.Write"/>, the host for the cap of a batch, the erasure participant before a re-fold's
/// replace. docs/migration/queries.md §21.
/// </summary>
/// <typeparam name="TRow">The row record.</typeparam>
public sealed class ProjectionCopies<TRow>
    where TRow : class, IProjection<TRow>
{
    private readonly ProjectionCopy<TRow>.CopyValues[] _values;
    private readonly IReadOnlySet<RowKey> _referenced;

    private ProjectionCopies(ProjectionCopy<TRow>.CopyValues[] values, IReadOnlySet<RowKey> referenced)
    {
        _values = values;
        _referenced = referenced;
    }

    /// <summary>Whether <typeparamref name="TRow"/> has copies.</summary>
    public static bool Any => TRow.Copies.Count > 0;

    // the stream types whose events may change a referenced row (transitively)
    internal static readonly IReadOnlySet<string> StreamTypes = Referenced().Types;

    // the projections whose rows a copy may hold (transitively)
    internal static readonly IReadOnlySet<(string Name, int Version)> Sources = Referenced().Projections;

    private static (HashSet<string> Types, HashSet<(string, int)> Projections) Referenced()
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<(string, int)> { (TRow.Name, TRow.Version) };
        foreach (var copy in TRow.Copies)
            copy.StreamTypes(types, seen);
        seen.Remove((TRow.Name, TRow.Version));
        return (types, seen);
    }

    /// <summary>The referenced rows a batch's events may have changed (<see cref="ProjectionBatch{TRow}.Referenced"/>), chains included.</summary>
    internal static async ValueTask<IReadOnlyCollection<RowKey>> Referenced(IReadModels models, IReadOnlyDictionary<string, HashSet<RowKey>> touched,
        CancellationToken cancellationToken)
    {
        var referenced = new HashSet<RowKey>();
        if (touched.Count == 0)
            return referenced;
        foreach (var copy in TRow.Copies)
            referenced.UnionWith(await copy.Changed(models, touched, cancellationToken).ConfigureAwait(false));
        return referenced;
    }

    /// <summary>
    /// What an erasure or a retention of <paramref name="erased"/> (per stream type) leaves of the copies that reached this row through a
    /// chain: the referenced rows that copied from an erased stream, and the values they have without it. The erased streams themselves
    /// are not among them (<see cref="Clear"/>). Empty for a row whose copies are no copies of copies.
    /// </summary>
    internal static async ValueTask<(IReadOnlyCollection<RowKey> Referenced, ProjectionCopies<TRow> Copies)> Erased(IReadModels models,
        IReadOnlyDictionary<string, HashSet<RowKey>> erased, CancellationToken cancellationToken)
    {
        var copies = TRow.Copies;
        var values = new ProjectionCopy<TRow>.CopyValues[copies.Count];
        var all = new HashSet<RowKey>();
        for (var i = 0; i < copies.Count; i++)
        {
            (var referenced, values[i]) = await copies[i].Erased(models, erased, cancellationToken).ConfigureAwait(false);
            all.UnionWith(referenced);
        }
        return (all, new ProjectionCopies<TRow>(values, all));
    }

    /// <summary>
    /// Loads the referenced values of <paramref name="rows"/> and of the <paramref name="referenced"/> streams (a batch's
    /// <see cref="ProjectionBatch{TRow}.Referenced"/>) from the referenced projections' stores.
    /// </summary>
    /// <param name="models">The read stores (the referenced projections' rows).</param>
    /// <param name="rows">The rows to fill.</param>
    /// <param name="referenced">The referenced streams whose referencing rows are re-copied.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>The values; <see cref="Apply"/> sets them.</returns>
    public static async ValueTask<ProjectionCopies<TRow>> Load(IReadModels models, IReadOnlyList<Versioned<TRow>> rows, IReadOnlyCollection<RowKey> referenced,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(referenced);
        var copies = TRow.Copies;
        var values = new ProjectionCopy<TRow>.CopyValues[copies.Count];
        for (var i = 0; i < copies.Count; i++)
        {
            var keys = new HashSet<RowKey>(referenced);
            foreach (var row in rows)
                if (copies[i].ReferenceOf(row.Row) is { } id)
                    keys.Add(new RowKey(row.Key.Tenant, id));
            values[i] = await copies[i].Load(models, keys, cancellationToken).ConfigureAwait(false);
        }
        return new ProjectionCopies<TRow>(values, referenced as IReadOnlySet<RowKey> ?? referenced.ToHashSet());
    }

    /// <summary>The row with every copy set from the loaded values; the same instance when nothing changed.</summary>
    /// <param name="row">The row.</param>
    /// <returns>The row.</returns>
    public Versioned<TRow> Apply(Versioned<TRow> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var next = row.Row;
        foreach (var values in _values)
            next = values.Apply(row.Key.Tenant, next);
        return ReferenceEquals(next, row.Row) ? row : row with { Row = next };
    }

    /// <summary>Whether <paramref name="row"/> references one of the loaded referenced streams (its copies may have to change).</summary>
    /// <param name="row">The row.</param>
    /// <returns>Whether it does.</returns>
    public bool References(Versioned<TRow> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        foreach (var copy in TRow.Copies)
            if (copy.ReferenceOf(row.Row) is { } id && _referenced.Contains(new RowKey(row.Key.Tenant, id)))
                return true;
        return false;
    }

    /// <summary>
    /// The row with the copies cleared whose reference is one of <paramref name="referenced"/> (an erased or deleted referenced
    /// stream); the same instance when nothing changed.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="referenced">The referenced streams.</param>
    /// <returns>The row.</returns>
    public static Versioned<TRow> Clear(Versioned<TRow> row, IReadOnlySet<RowKey> referenced)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(referenced);
        var next = row.Row;
        foreach (var copy in TRow.Copies)
            if (copy.ReferenceOf(next) is { } id && referenced.Contains(new RowKey(row.Key.Tenant, id)))
                next = copy.Clear(next);
        return ReferenceEquals(next, row.Row) ? row : row with { Row = next };
    }

    /// <summary>
    /// How far <typeparamref name="TRow"/> may read the feed: the lowest checkpoint of the projections it copies from (current
    /// when all of them are), or <see langword="null"/> without copies.
    /// </summary>
    /// <param name="models">The read stores.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>The cap.</returns>
    public static async ValueTask<ProjectionCheckpoint?> Cap(IReadModels models, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(models);
        ProjectionCheckpoint? lowest = null;
        var seen = new HashSet<(string, int)>();
        foreach (var copy in TRow.Copies)
        {
            if (!seen.Add((copy.FromName, copy.FromVersion)))
                continue;
            var at = await copy.FromCheckpoint(models, cancellationToken).ConfigureAwait(false);
            lowest = lowest is not { } low ? at
                : new ProjectionCheckpoint(at.Position < low.Position ? at.Position : low.Position,
                    at.State == ProjectionState.Current && low.State == ProjectionState.Current ? ProjectionState.Current : ProjectionState.Building);
        }
        return lowest;
    }

    /// <summary>Throws when the copies of <typeparamref name="TRow"/> form a cycle (each projection would wait for the other).</summary>
    /// <exception cref="InvalidOperationException">A cycle.</exception>
    public static void ThrowOnCycle()
    {
        var path = new List<(string Name, int Version)> { (TRow.Name, TRow.Version) };
        foreach (var copy in TRow.Copies)
            copy.Visit(path);
    }
}
