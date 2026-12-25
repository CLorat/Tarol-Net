namespace Tarol.Queries;

/// <summary>What a rollup computes from the referencing rows (<see cref="ProjectionRollup{TRow}.Kind"/>).</summary>
public enum RollupKind
{
    /// <summary>The number of referencing rows (<see cref="CountAttribute{TFrom}"/>).</summary>
    Count,

    /// <summary>The distinct values of one member of the referencing rows, sorted (<see cref="CollectAttribute{TFrom}"/>).</summary>
    Collect,

    /// <summary>The highest value of one member of the referencing rows, or <see langword="null"/> (<see cref="MaxAttribute{TFrom}"/>).</summary>
    Max,

    /// <summary>The lowest value of one member of the referencing rows, or <see langword="null"/> (<see cref="MinAttribute{TFrom}"/>).</summary>
    Min,
}

/// <summary>
/// One rollup member of a row (<see cref="CountAttribute{TFrom}"/>, <see cref="CollectAttribute{TFrom}"/>,
/// <see cref="MaxAttribute{TFrom}"/>, <see cref="MinAttribute{TFrom}"/>; generated into
/// <see cref="IProjection{TRow}.Rollups"/>): the member, the referencing projection and its reference, filter and collected
/// columns. The stores keep it in step (docs/migration/queries.md §23): the referencing projection's batch recomputes the rows it
/// referenced before and after, and a write of this row computes it from the referencing rows as they are.
/// </summary>
/// <typeparam name="TRow">The row record holding the rollup (the referenced row).</typeparam>
public abstract class ProjectionRollup<TRow> : IRollupSource
    where TRow : class, IProjection<TRow>
{
    private ProjectionColumn<TRow>? _column;
    private ProjectionColumn<TRow>? _within;
    private ProjectionColumn<TRow>? _withinWhere;
    private ProjectionColumn<TRow>? _on;
    private ProjectionColumn<TRow>? _andOn;

    private protected ProjectionRollup(string member, RollupKind kind, string reference, string? of, string? where)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        Member = member;
        Kind = kind;
        Reference = reference;
        Of = of;
        Where = where;
    }

    /// <summary>The row member holding the rollup (<c>Components</c>).</summary>
    public string Member { get; }

    /// <summary>Count, collect, max or min.</summary>
    public RollupKind Kind { get; }

    /// <summary>The member of the referencing row holding this row's id (<c>System</c>).</summary>
    public string Reference { get; }

    /// <summary>The member of the referencing row whose values are collected, or whose highest or lowest value is kept; <see langword="null"/> for a count.</summary>
    public string? Of { get; }

    /// <summary>The <see cref="bool"/> member of the referencing row that filters it (<c>IsActive</c>); <see langword="null"/> = every row.</summary>
    public string? Where { get; }

    /// <summary>The rollup's column in this row's table.</summary>
    public ProjectionColumn<TRow> Column => _column ??= TRow.Columns.FirstOrDefault(c => c.Member == Member)
        ?? throw new InvalidOperationException($"'{Member}' of {typeof(TRow).Name} is not a column; the generator checks this (TQRY008).");

    /// <summary>
    /// The member of <b>this</b> row naming the row it lies inside (<c>Parent</c>, <see cref="MaxAttribute{TFrom}.Within"/>, queries.md §27):
    /// the rollup reads the referencing rows of this row and of every row below it. <see langword="null"/>: this row's only.
    /// </summary>
    public string? Within { get; init; }

    /// <summary>With <see cref="Within"/>: the <see cref="bool"/> member of this row a row below must hold to be entered; <see langword="null"/> = every row.</summary>
    public string? WithinWhere { get; init; }

    /// <summary>The column of <see cref="Within"/> in this row's table (a <see cref="ColumnType.Uuid"/>); <see langword="null"/> without it.</summary>
    public ProjectionColumn<TRow>? WithinColumn => Within is null ? null : _within ??= TRow.Columns.FirstOrDefault(c => c.Member == Within)
        ?? throw new InvalidOperationException($"'{Within}' of {typeof(TRow).Name} is not a column; the generator checks this (TQRY008).");

    /// <summary>The column of <see cref="WithinWhere"/> in this row's table; <see langword="null"/> without it.</summary>
    public ProjectionColumn<TRow>? WithinWhereColumn => WithinWhere is null ? null : _withinWhere ??= TRow.Columns.FirstOrDefault(c => c.Member == WithinWhere)
        ?? throw new InvalidOperationException($"'{WithinWhere}' of {typeof(TRow).Name} is not a column; the generator checks this (TQRY008).");

    /// <summary>
    /// The member of <b>this</b> row the reference is matched to instead of this row's id (<c>Type</c>, <see cref="MaxAttribute{TFrom}.On"/>,
    /// queries.md §29): a referencing row counts for every row whose column holds the id its reference holds. <see langword="null"/>: the id.
    /// </summary>
    public string? On { get; init; }

    /// <summary>A second reference of the referencing row (<c>Sites</c>), matched to <see cref="AndOn"/>; <see langword="null"/> without one.</summary>
    public string? AndReference { get; init; }

    /// <summary>With <see cref="AndReference"/>: the member of this row it is matched to (<c>Site</c>).</summary>
    public string? AndOn { get; init; }

    /// <summary>The column of <see cref="On"/> in this row's table (a <see cref="ColumnType.Uuid"/>); <see langword="null"/> without it.</summary>
    public ProjectionColumn<TRow>? OnColumn => On is null ? null : _on ??= TRow.Columns.FirstOrDefault(c => c.Member == On)
        ?? throw new InvalidOperationException($"'{On}' of {typeof(TRow).Name} is not a column; the generator checks this (TQRY008).");

    /// <summary>The column of <see cref="AndOn"/> in this row's table; <see langword="null"/> without it.</summary>
    public ProjectionColumn<TRow>? AndOnColumn => AndOn is null ? null : _andOn ??= TRow.Columns.FirstOrDefault(c => c.Member == AndOn)
        ?? throw new InvalidOperationException($"'{AndOn}' of {typeof(TRow).Name} is not a column; the generator checks this (TQRY008).");

    /// <summary>Whether the rollup matches the referencing rows by this row's columns (<see cref="On"/> or <see cref="AndReference"/>) rather than by its id alone.</summary>
    public bool Matched => On is not null || AndReference is not null;

    /// <summary>The referencing projection's name.</summary>
    public abstract string FromName { get; }

    /// <summary>The referencing projection's version.</summary>
    public abstract int FromVersion { get; }

    /// <summary>The reference's column in the referencing table (a <see cref="ColumnType.Uuid"/>, or an array of them: <see cref="ReferenceIsArray"/>).</summary>
    public abstract string ReferenceColumn { get; }

    /// <summary>Whether the reference is a list of ids (<c>uuid[]</c>).</summary>
    public abstract bool ReferenceIsArray { get; }

    /// <summary>The collected (or maximised, minimised) column of the referencing table (<c>id</c> for the rows' ids); <see langword="null"/> for a count.</summary>
    public abstract string? OfColumn { get; }

    /// <summary>Whether the collected column is an array column (its elements are collected).</summary>
    public abstract bool OfIsArray { get; }

    /// <summary>The filter's column of the referencing table; <see langword="null"/> without a filter.</summary>
    public abstract string? WhereColumn { get; }

    /// <summary>The column of <see cref="AndReference"/> in the referencing table; <see langword="null"/> without it.</summary>
    public abstract string? AndReferenceColumn { get; }

    /// <summary>Whether <see cref="AndReference"/> is a list of ids (<c>uuid[]</c>).</summary>
    public abstract bool AndReferenceIsArray { get; }

    /// <summary>
    /// Whether the rollup reads a rollup of the referencing row (its reference, member or second reference is one, §29): a recompute of
    /// the referencing rows then recomputes this one, and its checkpoint and waits follow the referencing projection's sources too.
    /// </summary>
    public abstract bool ReadsRollup { get; }

    /// <summary>
    /// The row with the rollup set from <paramref name="values"/> (0, empty or <see langword="null"/> for a row nothing references); the same instance
    /// when the value is unchanged.
    /// </summary>
    /// <param name="key">The row's key.</param>
    /// <param name="row">The row.</param>
    /// <param name="values">The values computed for this rollup.</param>
    /// <returns>The row.</returns>
    public abstract TRow Apply(RowKey key, TRow row, RollupValues values);

    /// <summary>
    /// Prepares the referencing projection's store in <paramref name="models"/> (creates its table): this row's rollups are
    /// computed from it, so a store prepares it with its own table.
    /// </summary>
    /// <param name="models">The read stores.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task.</returns>
    public abstract ValueTask PrepareFrom(IReadModels models, CancellationToken cancellationToken);

    ValueTask<ProjectionCheckpoint> IRollupSource.FromCheckpoint(IReadModels models, CancellationToken cancellationToken) => FromCheckpoint(models, cancellationToken);

    ValueTask<bool> IRollupSource.FromWaitFor(IProjectionPositions positions, Persistence.GlobalPosition position, TimeSpan timeout, CancellationToken cancellationToken)
        => FromWaitFor(positions, position, timeout, cancellationToken);

    /// <summary>The referencing projection's checkpoint (a row with rollups is building while it is, §23).</summary>
    internal abstract ValueTask<ProjectionCheckpoint> FromCheckpoint(IReadModels models, CancellationToken cancellationToken);

    /// <summary>Waits until the referencing projection has handled <paramref name="position"/> (read-your-writes, §23).</summary>
    internal abstract ValueTask<bool> FromWaitFor(IProjectionPositions positions, Persistence.GlobalPosition position, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>Computes the values of <paramref name="rows"/> (the rows as written: their own columns) from the referencing rows of an in-memory store.</summary>
    internal abstract RollupValues Compute(IReadModels models, IReadOnlyDictionary<RowKey, TRow> rows);

    /// <summary>§29: the rollups upstream of this one that its value depends on through a rollup of the referencing row, to any depth.</summary>
    internal abstract void Upstream(List<IRollupSource> into, HashSet<Type> seen);

    /// <summary>§29: whether the chain of rollups read by rollups from this one reaches the projection <paramref name="name"/> (a cycle); <paramref name="path"/> names it.</summary>
    internal abstract bool Reaches(string name, int version, List<string> path, HashSet<object> seen);

    /// <summary>The stream types whose data the value may hold: the referencing projection's own, those it copies from, and those its rollups read (§29).</summary>
    internal abstract void StreamTypes(HashSet<string> types, HashSet<Type> seen);

    /// <summary>Registers this rollup at the referencing projection, whose writes recompute it.</summary>
    internal abstract void Register();

    // ProjectionTest: the referencing projection's host, and the hosts it needs in turn
    internal abstract IEnumerable<ProjectionHost> Hosts(Persistence.IEventFeed feed, IReadModels models, ProjectionOptions? options, HashSet<(string, int)> seen);
}

/// <summary>
/// The computed values of one rollup for a set of rows: a count per row key, or the collected values per row key in their stored
/// form (a <see cref="Guid"/>, <see cref="string"/>, <see cref="short"/>, <see cref="int"/> or <see cref="long"/>; for a max or min
/// also a <see cref="decimal"/>, <see cref="DateOnly"/> or <see cref="DateTimeOffset"/>, an enum as its number). For a max or min a
/// store may add every candidate or only the extreme one: <see cref="ProjectionRollup{TRow}.Apply"/> picks it. A store fills it (the
/// Npgsql store from its SQL), <see cref="ProjectionRollup{TRow}.Apply"/> reads it.
/// </summary>
public sealed class RollupValues
{
    private readonly Dictionary<RowKey, long> _counts = [];
    private readonly Dictionary<RowKey, HashSet<object>> _values = [];

    /// <summary>Sets the number of referencing rows of <paramref name="key"/>.</summary>
    /// <param name="key">The referenced row.</param>
    /// <param name="count">The number of referencing rows.</param>
    public void SetCount(RowKey key, long count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        _counts[key] = count;
    }

    /// <summary>Adds a collected value of <paramref name="key"/> (duplicates are kept once).</summary>
    /// <param name="key">The referenced row.</param>
    /// <param name="value">The value as stored.</param>
    public void Add(RowKey key, object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!_values.TryGetValue(key, out var set))
            _values[key] = set = [];
        set.Add(value);
    }

    internal void Increment(RowKey key) => _counts[key] = _counts.GetValueOrDefault(key) + 1;

    /// <summary>The number of referencing rows of <paramref name="key"/> (0 when none was set).</summary>
    /// <param name="key">The referenced row.</param>
    /// <returns>The count.</returns>
    public long CountOf(RowKey key) => _counts.GetValueOrDefault(key);

    /// <summary>The collected values of <paramref name="key"/> (empty when none were added), unordered.</summary>
    /// <param name="key">The referenced row.</param>
    /// <returns>The values.</returns>
    public IReadOnlyCollection<object> ValuesOf(RowKey key) => _values.TryGetValue(key, out var set) ? set : [];

    /// <summary>
    /// For a store that computes a maximum or minimum within a hierarchy (§32): carries the best value of every row to the rows it lies
    /// inside, from the innermost up, each row once however deep they are nested. What is left after that are loops: every row on one lies
    /// inside all the others, so all get the best value of the loop.
    /// </summary>
    /// <param name="inside">The pairs of computed rows where <c>Inner</c> lies below <c>Outer</c> with no other computed row between them; a row is <c>Inner</c> at most once.</param>
    /// <param name="type">The type of the rollup's column.</param>
    /// <param name="kind"><see cref="RollupKind.Max"/> or <see cref="RollupKind.Min"/>.</param>
    public void Lift(IReadOnlyCollection<(RowKey Outer, RowKey Inner)> inside, ColumnType type, RollupKind kind)
    {
        ArgumentNullException.ThrowIfNull(inside);
        if (kind is not (RollupKind.Max or RollupKind.Min))
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only a maximum or a minimum is taken within a hierarchy.");
        var sign = kind == RollupKind.Max ? 1 : -1;
        var outer = new Dictionary<RowKey, RowKey>(inside.Count);
        var waiting = new Dictionary<RowKey, int>();                                   // how many rows inside have not brought their value yet
        foreach (var (above, below) in inside)
        {
            outer.Add(below, above);
            waiting[above] = waiting.GetValueOrDefault(above) + 1;
        }
        var ready = new Queue<RowKey>(outer.Keys.Where(k => !waiting.ContainsKey(k)));
        while (ready.TryDequeue(out var key))
        {
            if (!outer.Remove(key, out var above))
                continue;                                                               // an outermost row
            Raise(above, Best(key));
            if (--waiting[above] == 0)
                ready.Enqueue(above);
        }
        while (outer.Count > 0)
        {
            var loop = new List<RowKey>();
            object? best = null;
            for (var key = outer.Keys.First(); outer.Remove(key, out var above); key = above)
            {
                loop.Add(key);
                if (Best(key) is { } value && (best is null || sign * ColumnValues.Compare(type, value, best) > 0))
                    best = value;
            }
            foreach (var key in loop)
                Raise(key, best);
        }

        object? Best(RowKey key)
        {
            object? best = null;
            foreach (var value in ValuesOf(key))
                if (best is null || sign * ColumnValues.Compare(type, value, best) > 0)
                    best = value;
            return best;
        }

        // one value per row, not all of them: they would add up along a deep chain
        void Raise(RowKey key, object? value)
        {
            if (value is null)
                return;
            _values[key] = Best(key) is { } own && sign * ColumnValues.Compare(type, own, value) >= 0 ? [own] : [value];
        }
    }
}

/// <summary>
/// The part of a rollup the <b>referencing</b> projection <typeparamref name="TFrom"/> sees (registered by
/// <see cref="ProjectionRollups{TRow}.Register"/>): which referenced rows a change of a <typeparamref name="TFrom"/> row touches,
/// and the store of the projection holding the rollup. A store implementation calls it; application code does not.
/// </summary>
/// <typeparam name="TFrom">The referencing row record.</typeparam>
public abstract class RollupDependent<TFrom>
    where TFrom : class, IProjection<TFrom>
{
    private protected RollupDependent()
    {
    }

    /// <summary>The name of the projection holding the rollup.</summary>
    public abstract string Name { get; }

    /// <summary>The version of the projection holding the rollup.</summary>
    public abstract int Version { get; }

    /// <summary>
    /// Adds to <paramref name="touched"/> the rows a change of one <typeparamref name="TFrom"/> row may change: the rows it referenced
    /// before and after, when its reference, filter or collected value changed (nothing when none did).
    /// </summary>
    /// <param name="tenant">The row's tenant.</param>
    /// <param name="before">The row before (<see langword="null"/>: created).</param>
    /// <param name="after">The row after (<see langword="null"/>: removed).</param>
    /// <param name="touched">The referenced rows, as (tenant, id); with <c>On</c> (tenant, value of that column).</param>
    public abstract void Touched(Guid tenant, TFrom? before, TFrom? after, ISet<RowKey> touched);

    /// <summary>
    /// §29: the member of the dependent row whose value <see cref="Touched"/> reports instead of the row's id (a rollup matched by
    /// <c>On</c>); the store resolves the values to its rows. <see langword="null"/>: the touched keys are row keys.
    /// </summary>
    public virtual string? MatchedBy => null;

    /// <summary>The store of the projection holding the rollup (an <c>IReadModelStore</c> of its row record) in <paramref name="models"/>.</summary>
    /// <param name="models">The read stores.</param>
    /// <returns>The store.</returns>
    public abstract object Store(IReadModels models);
}

/// <summary>The rollup descriptors' shared code over the referencing row <typeparamref name="TFrom"/>.</summary>
/// <typeparam name="TRow">The row holding the rollup.</typeparam>
/// <typeparam name="TFrom">The referencing row.</typeparam>
public abstract class ProjectionRollup<TRow, TFrom> : ProjectionRollup<TRow>
    where TRow : class, IProjection<TRow>
    where TFrom : class, IProjection<TFrom>
{
    private ProjectionColumn<TFrom>? _reference;
    private ProjectionColumn<TFrom>? _of;
    private ProjectionColumn<TFrom>? _where;
    private ProjectionColumn<TFrom>? _andReference;
    private int _registered;

    private protected ProjectionRollup(string member, RollupKind kind, string reference, string? of, string? where)
        : base(member, kind, reference, of, where)
    {
    }

    /// <inheritdoc />
    public override string FromName => TFrom.Name;

    /// <inheritdoc />
    public override int FromVersion => TFrom.Version;

    /// <inheritdoc />
    public override string ReferenceColumn => ReferenceIsKey ? "id" : ReferenceOf.Name;

    /// <inheritdoc />
    public override bool ReferenceIsArray => !ReferenceIsKey && ReferenceOf.IsArray;

    /// <summary>
    /// §29: with <c>Reference = "Id"</c> (the referencing row's own key, matched by <see cref="ProjectionRollup{TRow}.On"/>), reads a
    /// referencing row's id (generated: <c>static c =&gt; c.Id</c>); a change of that row touches the rows whose <c>On</c> holds it.
    /// </summary>
    public Func<TFrom, Guid>? ReferenceKey { get; init; }

    // Reference = "Id": the referencing row's own key (§29), matched by On
    private bool ReferenceIsKey => Reference == "Id" && ColumnOf(Reference) is null;

    /// <inheritdoc />
    public override string? OfColumn => Of is null ? null : OfIsKey ? "id" : OfOf!.Name;

    /// <inheritdoc />
    public override bool OfIsArray => OfOf?.IsArray == true;

    /// <inheritdoc />
    public override string? WhereColumn => WhereOf?.Name;

    /// <inheritdoc />
    public override string? AndReferenceColumn => AndReferenceOf?.Name;

    /// <inheritdoc />
    public override bool AndReferenceIsArray => AndReferenceOf?.IsArray == true;

    /// <inheritdoc />
    public override bool ReadsRollup => TFrom.Rollups.Any(r => r.Member == Reference || r.Member == Of || r.Member == Where || r.Member == AndReference);

    private ProjectionColumn<TFrom> ReferenceOf => _reference ??= ColumnOf(Reference)
        ?? throw new InvalidOperationException($"'{Reference}' of {typeof(TFrom).Name} is not a column; the generator checks this (TQRY008).");

    // Of = "Id" collects the referencing rows' ids (the key, not a column)
    private bool OfIsKey => Of == "Id" && ColumnOf(Of) is null;

    private ProjectionColumn<TFrom>? OfOf => Of is null || OfIsKey ? null : _of ??= ColumnOf(Of)
        ?? throw new InvalidOperationException($"'{Of}' of {typeof(TFrom).Name} is not a column; the generator checks this (TQRY008).");

    private ProjectionColumn<TFrom>? WhereOf => Where is null ? null : _where ??= ColumnOf(Where)
        ?? throw new InvalidOperationException($"'{Where}' of {typeof(TFrom).Name} is not a column; the generator checks this (TQRY008).");

    private ProjectionColumn<TFrom>? AndReferenceOf => AndReference is null ? null : _andReference ??= ColumnOf(AndReference)
        ?? throw new InvalidOperationException($"'{AndReference}' of {typeof(TFrom).Name} is not a column; the generator checks this (TQRY008).");

    private static ProjectionColumn<TFrom>? ColumnOf(string member) => TFrom.Columns.FirstOrDefault(c => c.Member == member);

    /// <inheritdoc />
    public override ValueTask PrepareFrom(IReadModels models, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(models);
        return models.Store<TFrom>().Prepare(cancellationToken);
    }

    internal override ValueTask<ProjectionCheckpoint> FromCheckpoint(IReadModels models, CancellationToken cancellationToken)
        => models.Store<TFrom>().Checkpoint(cancellationToken);

    internal override ValueTask<bool> FromWaitFor(IProjectionPositions positions, Persistence.GlobalPosition position, TimeSpan timeout, CancellationToken cancellationToken)
        => positions.WaitFor<TFrom>(position, timeout, cancellationToken);

    internal override RollupValues Compute(IReadModels models, IReadOnlyDictionary<RowKey, TRow> rows)
    {
        var values = new RollupValues();
        if (rows.Count == 0)
            return values;
        if (models.Store<TFrom>() is not InMemoryReadModelStore<TFrom> from)
            throw new NotSupportedException($"The rollup '{Member}' of {typeof(TRow).Name} reads the rows of {typeof(TFrom).Name} from an in-memory store only.");
        var keys = rows.Keys.ToHashSet();
        // the rows a referencing row may count for, each with the wanted row it counts for: the wanted rows themselves, and with
        // Within (§27) every row below them, for the nearest wanted row above; the others above get its value afterwards
        Dictionary<RowKey, RowKey> reached;
        var inside = new List<(RowKey Outer, RowKey Inner)>();
        Dictionary<RowKey, TRow>? stored = null;
        if (WithinColumn is { } within)
        {
            if (models.Store<TRow>() is not InMemoryReadModelStore<TRow> tree)
                throw new NotSupportedException($"The rollup '{Member}' of {typeof(TRow).Name} reads the rows below a row from an in-memory store only.");
            var all = tree.Rows;
            reached = RollupHierarchy<TRow>.Below(all, keys, within, WithinWhereColumn, inside);
            if (Matched)
                stored = all.ToDictionary(static r => r.Key, static r => r.Row);
        }
        else
        {
            reached = keys.ToDictionary(static k => k, static k => k);
        }
        // §29: matched by this row's columns: the reached rows by (tenant, On value); a wanted row by the values it is written with
        TRow? RowOf(RowKey key) => rows.TryGetValue(key, out var row) ? row : stored?.GetValueOrDefault(key);
        Dictionary<RowKey, List<RowKey>>? byOn = null;
        if (OnColumn is { } on)
        {
            byOn = [];
            foreach (var key in reached.Keys)
                if (RowOf(key) is { } row && IdOf(on.Value(row)) is { } value)
                {
                    var match = new RowKey(key.Tenant, value);
                    if (!byOn.TryGetValue(match, out var list))
                        byOn[match] = list = [];
                    list.Add(key);
                }
        }
        var ids = new HashSet<Guid>();
        var second = new HashSet<Guid>();
        var wanted = new HashSet<RowKey>();
        foreach (var row in from.Rows)
        {
            if (WhereOf is { } where && where.Value(row.Row) is not true)
                continue;
            ids.Clear();
            if (ReferenceIsKey)
                ids.Add(row.Key.Id);
            else
                References(ReferenceOf, row.Row, ids);
            if (AndReferenceOf is { } andReference)
            {
                second.Clear();
                References(andReference, row.Row, second);
            }
            wanted.Clear();
            foreach (var id in ids)
            {
                var referenced = new RowKey(row.Key.Tenant, id);
                if (byOn is null)
                {
                    if (reached.TryGetValue(referenced, out var root) && Second(referenced))
                        wanted.Add(root);
                }
                else if (byOn.TryGetValue(referenced, out var matching))
                {
                    foreach (var candidate in matching)
                        if (Second(candidate))
                            wanted.Add(reached[candidate]);
                }
            }
            foreach (var key in wanted)
            {
                if (Kind == RollupKind.Count)
                {
                    values.Increment(key);
                    continue;
                }
                if (OfIsKey)
                {
                    values.Add(key, row.Key.Id);
                    continue;
                }
                var value = OfOf!.Value(row.Row);
                if (value is System.Collections.IEnumerable items and not string)
                {
                    foreach (var item in items)
                        if (item is not null)
                            values.Add(key, item);
                }
                else if (value is not null)
                {
                    values.Add(key, value);
                }
            }
        }
        if (inside.Count > 0)
            values.Lift(inside, Column.Type, Kind);
        return values;

        // the second reference holds the candidate's AndOn value
        bool Second(RowKey candidate)
            => AndOnColumn is not { } andOn || (RowOf(candidate) is { } row && IdOf(andOn.Value(row)) is { } value && second.Contains(value));
    }

    // a stored id, or none for null and Guid.Empty
    internal static Guid? IdOf(object? value) => value is Guid id && id != Guid.Empty ? id : null;

    // the ids a reference holds (Guid.Empty is none)
    private static void References(ProjectionColumn<TFrom> column, TFrom row, HashSet<Guid> into)
    {
        switch (column.Value(row))
        {
            case Guid id when id != Guid.Empty:
                into.Add(id);
                break;
            case Guid[] ids:
                foreach (var id in ids)
                    if (id != Guid.Empty)
                        into.Add(id);
                break;
        }
    }

    internal override void Register()
    {
        if (WithinWhere is not null && Within is null)
            throw new InvalidOperationException($"The rollup '{Member}' of {typeof(TRow).Name} has WithinWhere without Within; the generator checks this (TQRY008).");
        if (Within is not null && Kind is not (RollupKind.Max or RollupKind.Min))
            throw new InvalidOperationException($"The rollup '{Member}' of {typeof(TRow).Name} is a {Kind}; Within is offered for a max or min (TQRY008).");
        if (ReferenceIsKey && (On is null || ReferenceKey is null))
            throw new InvalidOperationException($"The rollup '{Member}' of {typeof(TRow).Name} references the referencing row's own Id; that needs On and ReferenceKey (TQRY008).");
        if ((AndReference is null) != (AndOn is null))
            throw new InvalidOperationException($"The rollup '{Member}' of {typeof(TRow).Name} has one of AndReference and AndOn; set both or neither (TQRY008).");
        if (ReadsRollup)
        {
            // §29: a rollup over a rollup that leads back here would recompute itself without end
            var path = new List<string> { TRow.Name };
            if (Reaches(TRow.Name, TRow.Version, path, []))
                throw new InvalidOperationException(
                    $"The rollup '{Member}' of {typeof(TRow).Name} reads a rollup of {typeof(TFrom).Name} in a cycle of rollups over rollups ({string.Join(" → ", path)}); a rollup may read a rollup only where the chain ends.");
        }
        if (Interlocked.Exchange(ref _registered, 1) == 0)
            ProjectionRollups<TFrom>.Add(new Dependent(this));
    }

    internal override void Upstream(List<IRollupSource> into, HashSet<Type> seen)
    {
        if (!ReadsRollup || !seen.Add(typeof(TFrom)))
            return;
        foreach (var rollup in TFrom.Rollups)
        {
            into.Add(rollup);
            rollup.Upstream(into, seen);
        }
    }

    internal override void StreamTypes(HashSet<string> types, HashSet<Type> seen)
    {
        if (!seen.Add(typeof(TFrom)))
            return;
        types.Add(TFrom.StreamType);
        types.UnionWith(ProjectionCopies<TFrom>.StreamTypes);
        foreach (var rollup in TFrom.Rollups)
            rollup.StreamTypes(types, seen);
    }

    internal override bool Reaches(string name, int version, List<string> path, HashSet<object> seen)
    {
        path.Add(TFrom.Name);
        if (TFrom.Name == name && TFrom.Version == version)
            return true;
        foreach (var rollup in TFrom.Rollups)
            if (rollup.ReadsRollup && seen.Add(rollup) && rollup.Reaches(name, version, path, seen))
                return true;
        path.RemoveAt(path.Count - 1);
        return false;
    }

    internal override IEnumerable<ProjectionHost> Hosts(Persistence.IEventFeed feed, IReadModels models, ProjectionOptions? options, HashSet<(string, int)> seen)
    {
        if (!seen.Add((TFrom.Name, TFrom.Version)))
            yield break;
        foreach (var copy in TFrom.Copies)
            foreach (var host in copy.Hosts(feed, models, options, seen))
                yield return host;
        // §29: a rollup over a rollup needs the hosts that rollup reads
        if (ReadsRollup)
            foreach (var host in ProjectionRollups<TFrom>.Hosts(feed, models, options, seen))
                yield return host;
        yield return new ProjectionHost<TFrom>(feed, models.Store<TFrom>(), options);
    }

    private static bool Same(ProjectionColumn<TFrom>? column, TFrom before, TFrom after)
    {
        if (column is null)
            return true;
        var (a, b) = (column.Value(before), column.Value(after));
        if (a is Array x && b is Array y)
        {
            if (x.Length != y.Length)
                return false;
            for (var i = 0; i < x.Length; i++)
                if (!Equals(x.GetValue(i), y.GetValue(i)))
                    return false;
            return true;
        }
        return Equals(a, b);
    }

    private sealed class Dependent(ProjectionRollup<TRow, TFrom> rollup) : RollupDependent<TFrom>
    {
        private readonly HashSet<Guid> _ids = [];

        public override string Name => TRow.Name;

        public override int Version => TRow.Version;

        public override string? MatchedBy => rollup.On;

        public override void Touched(Guid tenant, TFrom? before, TFrom? after, ISet<RowKey> touched)
        {
            ArgumentNullException.ThrowIfNull(touched);
            if (before is not null && after is not null
                && (rollup.ReferenceIsKey || Same(rollup.ReferenceOf, before, after)) && Same(rollup.WhereOf, before, after) && Same(rollup.OfOf, before, after)
                && Same(rollup.AndReferenceOf, before, after))
                return;
            // the referenced rows, or with On the values the store resolves to its rows (the second reference only narrows them)
            lock (_ids)
            {
                _ids.Clear();
                foreach (var row in (ReadOnlySpan<TFrom?>)[before, after])
                {
                    if (row is null)
                        continue;
                    if (rollup.ReferenceIsKey)
                        _ids.Add(rollup.ReferenceKey!(row));
                    else
                        References(rollup.ReferenceOf, row, _ids);
                }
                foreach (var id in _ids)
                    touched.Add(new RowKey(tenant, id));
            }
        }

        public override object Store(IReadModels models)
        {
            ArgumentNullException.ThrowIfNull(models);
            return models.Store<TRow>();
        }
    }
}

/// <summary>
/// The generated descriptor of a count (<see cref="CountAttribute{TFrom}"/>): <c>new ProjectionCount&lt;SystemRow, ComponentRow&gt;("Components",
/// "System", "IsActive", static r =&gt; r.Components, static (r, v) =&gt; r with { Components = v })</c>. No reflection.
/// </summary>
/// <typeparam name="TRow">The row holding the count.</typeparam>
/// <typeparam name="TFrom">The referencing row.</typeparam>
public sealed class ProjectionCount<TRow, TFrom> : ProjectionRollup<TRow, TFrom>
    where TRow : class, IProjection<TRow>
    where TFrom : class, IProjection<TFrom>
{
    private readonly Func<TRow, int> _current;
    private readonly Func<TRow, int, TRow> _with;

    /// <summary>Creates the descriptor (generated code).</summary>
    /// <param name="member">The row member holding the count.</param>
    /// <param name="reference">The member of <typeparamref name="TFrom"/> holding the referenced row's id.</param>
    /// <param name="where">The <see cref="bool"/> member of <typeparamref name="TFrom"/> that filters it, or <see langword="null"/>.</param>
    /// <param name="current">Reads the count of a row.</param>
    /// <param name="with">Returns the row with another count.</param>
    public ProjectionCount(string member, string reference, string? where, Func<TRow, int> current, Func<TRow, int, TRow> with)
        : base(member, RollupKind.Count, reference, null, where)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(with);
        _current = current;
        _with = with;
    }

    /// <inheritdoc />
    public override TRow Apply(RowKey key, TRow row, RollupValues values)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(values);
        var count = checked((int)values.CountOf(key));
        return _current(row) == count ? row : _with(row, count);
    }
}

/// <summary>
/// The generated descriptor of a collection (<see cref="CollectAttribute{TFrom}"/>): <c>new ProjectionCollect&lt;ComponentRow, LinkRow,
/// Guid&gt;("NeededBy", "Target", "Source", "IsActive", static r =&gt; r.NeededBy, static (r, v) =&gt; r with { NeededBy = v })</c>.
/// The values are distinct and sorted as PostgreSQL orders the column (<see cref="ColumnValues.Compare"/>). No reflection.
/// </summary>
/// <typeparam name="TRow">The row holding the collection.</typeparam>
/// <typeparam name="TFrom">The referencing row.</typeparam>
/// <typeparam name="TElement">The element type: <see cref="Guid"/>, <see cref="string"/>, <see cref="short"/>, <see cref="int"/> or <see cref="long"/>.</typeparam>
public sealed class ProjectionCollect<TRow, TFrom, TElement> : ProjectionRollup<TRow, TFrom>
    where TRow : class, IProjection<TRow>
    where TFrom : class, IProjection<TFrom>
{
    private readonly Func<TRow, IReadOnlyList<TElement>?> _current;
    private readonly Func<TRow, TElement[], TRow> _with;

    /// <summary>Creates the descriptor (generated code).</summary>
    /// <param name="member">The row member holding the collection.</param>
    /// <param name="reference">The member of <typeparamref name="TFrom"/> holding the referenced row's id.</param>
    /// <param name="of">The member of <typeparamref name="TFrom"/> whose values are collected (<c>Id</c>: the rows' ids).</param>
    /// <param name="where">The <see cref="bool"/> member of <typeparamref name="TFrom"/> that filters it, or <see langword="null"/>.</param>
    /// <param name="current">Reads the collection of a row.</param>
    /// <param name="with">Returns the row with another collection.</param>
    public ProjectionCollect(string member, string reference, string of, string? where, Func<TRow, IReadOnlyList<TElement>?> current, Func<TRow, TElement[], TRow> with)
        : base(member, RollupKind.Collect, reference, of, where)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(of);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(with);
        _current = current;
        _with = with;
    }

    /// <inheritdoc />
    public override TRow Apply(RowKey key, TRow row, RollupValues values)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(values);
        var type = Column.Type;
        var sorted = values.ValuesOf(key).ToList();
        sorted.Sort((a, b) => ColumnValues.Compare(type, a, b));
        var next = new TElement[sorted.Count];
        for (var i = 0; i < next.Length; i++)
            next[i] = (TElement)sorted[i];
        var current = _current(row);
        if (current is not null && current.Count == next.Length)
        {
            var same = true;
            for (var i = 0; i < next.Length && same; i++)
                same = EqualityComparer<TElement>.Default.Equals(current[i], next[i]);
            if (same)
                return row;
        }
        return _with(row, next);
    }
}

/// <summary>
/// The generated descriptor of a maximum (<see cref="MaxAttribute{TFrom}"/>): <c>new ProjectionMax&lt;SpaceRow, NeedRow,
/// ProtectionLevel?&gt;("Protection", "Space", "ProcessProtection", "IsActive", static r =&gt; r.Protection, static (r, v) =&gt; r with
/// { Protection = v }, static v =&gt; (ProtectionLevel)(int)v)</c>. The values are compared in their stored form, as PostgreSQL orders the
/// column (<see cref="ColumnValues.Compare"/>). No reflection.
/// </summary>
/// <typeparam name="TRow">The row holding the maximum.</typeparam>
/// <typeparam name="TFrom">The referencing row.</typeparam>
/// <typeparam name="TValue">The member's type: the nullable form of the column's type (<c>ProtectionLevel?</c>, <c>decimal?</c>, <c>string?</c>); <see langword="default"/> is "none".</typeparam>
public sealed class ProjectionMax<TRow, TFrom, TValue> : ProjectionRollup<TRow, TFrom>
    where TRow : class, IProjection<TRow>
    where TFrom : class, IProjection<TFrom>
{
    private readonly Func<TRow, TValue> _current;
    private readonly Func<TRow, TValue, TRow> _with;
    private readonly Func<object, TValue> _value;

    /// <summary>Creates the descriptor (generated code).</summary>
    /// <param name="member">The row member holding the maximum.</param>
    /// <param name="reference">The member of <typeparamref name="TFrom"/> holding the referenced row's id.</param>
    /// <param name="of">The member of <typeparamref name="TFrom"/> whose highest value is kept.</param>
    /// <param name="where">The <see cref="bool"/> member of <typeparamref name="TFrom"/> that filters it, or <see langword="null"/>.</param>
    /// <param name="current">Reads the maximum of a row.</param>
    /// <param name="with">Returns the row with another maximum.</param>
    /// <param name="value">Converts a stored value (an enum's number, …) to <typeparamref name="TValue"/>.</param>
    public ProjectionMax(string member, string reference, string of, string? where, Func<TRow, TValue> current, Func<TRow, TValue, TRow> with,
        Func<object, TValue> value)
        : base(member, RollupKind.Max, reference, of, where)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(of);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(with);
        ArgumentNullException.ThrowIfNull(value);
        _current = current;
        _with = with;
        _value = value;
    }

    /// <inheritdoc />
    public override TRow Apply(RowKey key, TRow row, RollupValues values)
        => RollupExtremes.Apply(this, key, row, values, 1, _current, _with, _value);
}

/// <summary>
/// The generated descriptor of a minimum (<see cref="MinAttribute{TFrom}"/>), the counterpart of
/// <see cref="ProjectionMax{TRow, TFrom, TValue}"/>. No reflection.
/// </summary>
/// <typeparam name="TRow">The row holding the minimum.</typeparam>
/// <typeparam name="TFrom">The referencing row.</typeparam>
/// <typeparam name="TValue">The member's type: the nullable form of the column's type; <see langword="default"/> is "none".</typeparam>
public sealed class ProjectionMin<TRow, TFrom, TValue> : ProjectionRollup<TRow, TFrom>
    where TRow : class, IProjection<TRow>
    where TFrom : class, IProjection<TFrom>
{
    private readonly Func<TRow, TValue> _current;
    private readonly Func<TRow, TValue, TRow> _with;
    private readonly Func<object, TValue> _value;

    /// <summary>Creates the descriptor (generated code).</summary>
    /// <param name="member">The row member holding the minimum.</param>
    /// <param name="reference">The member of <typeparamref name="TFrom"/> holding the referenced row's id.</param>
    /// <param name="of">The member of <typeparamref name="TFrom"/> whose lowest value is kept.</param>
    /// <param name="where">The <see cref="bool"/> member of <typeparamref name="TFrom"/> that filters it, or <see langword="null"/>.</param>
    /// <param name="current">Reads the minimum of a row.</param>
    /// <param name="with">Returns the row with another minimum.</param>
    /// <param name="value">Converts a stored value (an enum's number, …) to <typeparamref name="TValue"/>.</param>
    public ProjectionMin(string member, string reference, string of, string? where, Func<TRow, TValue> current, Func<TRow, TValue, TRow> with,
        Func<object, TValue> value)
        : base(member, RollupKind.Min, reference, of, where)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(of);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(with);
        ArgumentNullException.ThrowIfNull(value);
        _current = current;
        _with = with;
        _value = value;
    }

    /// <inheritdoc />
    public override TRow Apply(RowKey key, TRow row, RollupValues values)
        => RollupExtremes.Apply(this, key, row, values, -1, _current, _with, _value);
}

/// <summary>The shared code of <see cref="ProjectionMax{TRow, TFrom, TValue}"/> and <see cref="ProjectionMin{TRow, TFrom, TValue}"/>.</summary>
internal static class RollupExtremes
{
    /// <summary>The row with the highest (<paramref name="sign"/> 1) or lowest (-1) stored value, <see langword="default"/> for none.</summary>
    public static TRow Apply<TRow, TValue>(ProjectionRollup<TRow> rollup, RowKey key, TRow row, RollupValues values, int sign,
        Func<TRow, TValue> current, Func<TRow, TValue, TRow> with, Func<object, TValue> value)
        where TRow : class, IProjection<TRow>
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(values);
        var type = rollup.Column.Type;
        object? best = null;
        foreach (var candidate in values.ValuesOf(key))
            if (best is null || sign * ColumnValues.Compare(type, candidate, best) > 0)
                best = candidate;
        var next = best is null ? default! : value(best);
        return EqualityComparer<TValue>.Default.Equals(current(row), next) ? row : with(row, next);
    }
}

/// <summary>
/// Keeps the rollups of <typeparamref name="TRow"/> (<see cref="IProjection{TRow}.Rollups"/>) and the rollups other projections
/// compute over <typeparamref name="TRow"/> (<see cref="Dependents"/>) in step: the read stores call it when they write rows.
/// docs/migration/queries.md §23.
/// </summary>
/// <typeparam name="TRow">The row record.</typeparam>
public static class ProjectionRollups<TRow>
    where TRow : class, IProjection<TRow>
{
    private static readonly Lock Gate = new();
    private static RollupDependent<TRow>[] _dependents = [];
    private static (ProjectionColumn<TRow> Within, ProjectionColumn<TRow>? Where)[]? _hierarchies;
    private static int _hierarchy;

    /// <summary>Whether <typeparamref name="TRow"/> has rollups.</summary>
    public static bool Any => TRow.Rollups.Count > 0;

    /// <summary>
    /// The rollups of other projections over <typeparamref name="TRow"/> (registered by their <see cref="Register"/>): a write of
    /// <typeparamref name="TRow"/> rows recomputes the rows they touch.
    /// </summary>
    public static IReadOnlyList<RollupDependent<TRow>> Dependents => Volatile.Read(ref _dependents);

    /// <summary>Whether a write of <typeparamref name="TRow"/> rows takes part in a rollup: it has rollups, or others roll up over it.</summary>
    public static bool Participates => Any || Dependents.Count > 0;

    /// <summary>
    /// Registers the rollups of <typeparamref name="TRow"/> at the projections they read, whose writes recompute them (idempotent).
    /// The read stores (<see cref="InMemoryReadModels"/>, <c>NpgsqlReadModels</c>), <see cref="ProjectionHost{TRow}"/> and
    /// <see cref="ProjectionsBuilder.Add{TRow}"/> call it: register the projection in every process that writes either side.
    /// </summary>
    public static void Register()
    {
        foreach (var rollup in TRow.Rollups)
            rollup.Register();
        // §27: a rollup within a hierarchy depends on this projection's own rows too: a row moved, entered or left recomputes its
        // old and new parent (and the stores their ancestors)
        if (Hierarchies.Count > 0 && Interlocked.Exchange(ref _hierarchy, 1) == 0)
            Add(new RollupHierarchy<TRow>(Hierarchies, Rematched));
    }

    /// <summary>
    /// The most levels a change is carried up a hierarchy (§32). A change below more of them is refused with a
    /// <see cref="ProjectionDataException"/>, so its stream is quarantined and does not hold up the projection for the others.
    /// </summary>
    public const int MaxDepth = 10_000;

    /// <summary>
    /// The hierarchies the rollups of <typeparamref name="TRow"/> are taken within (<see cref="ProjectionRollup{TRow}.Within"/>, §27): each
    /// distinct pair of the parent column and the column a row below must hold (or <see langword="null"/>). Empty without one.
    /// </summary>
    public static IReadOnlyList<(ProjectionColumn<TRow> Within, ProjectionColumn<TRow>? Where)> Hierarchies =>
        _hierarchies ??= [.. TRow.Rollups.Where(static r => r.WithinColumn is not null).Select(static r => (r.WithinColumn!, r.WithinWhereColumn)).Distinct()];

    // §29: the columns of this row a rollup within a hierarchy is matched by (On, AndOn): a row whose value changes changes its ancestors
    private static IReadOnlyList<ProjectionColumn<TRow>> Rematched =>
        [.. TRow.Rollups.Where(static r => r.WithinColumn is not null).SelectMany(static r => new[] { r.OnColumn, r.AndOnColumn }).OfType<ProjectionColumn<TRow>>().Distinct()];

    /// <summary>
    /// <paramref name="keys"/> and every row above them in <see cref="Hierarchies"/> whose rollups a change below may change (§27): a row's
    /// parent, while the row itself may be entered (its <c>WithinWhere</c> holds), and so on up; a loop ends at the first row seen again.
    /// </summary>
    /// <param name="keys">The rows whose rollups are recomputed.</param>
    /// <param name="find">Reads a stored row (<see langword="null"/>: none).</param>
    /// <returns>The rows, <paramref name="keys"/> included.</returns>
    public static IReadOnlySet<RowKey> Above(IEnumerable<RowKey> keys, Func<RowKey, TRow?> find)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(find);
        var all = keys.ToHashSet();
        foreach (var (within, where) in Hierarchies)
        {
            var queue = new Queue<RowKey>(all);
            var seen = new HashSet<RowKey>(all);
            while (queue.TryDequeue(out var key))
            {
                if (find(key) is not { } row || (where is not null && where.Value(row) is not true)
                    || RollupHierarchy<TRow>.Parent(within, row) is not { } parent)
                    continue;
                var up = new RowKey(key.Tenant, parent);
                if (seen.Add(up))
                    queue.Enqueue(up);
                all.Add(up);
            }
        }
        return all;
    }

    /// <summary>
    /// Refuses a change that lies more than <see cref="MaxDepth"/> levels deep in one of the <see cref="Hierarchies"/> (§32). A store calls it
    /// for a batch of the feed only: an erasure or a removal goes through whatever the depth.
    /// </summary>
    /// <param name="keys">The rows whose rollups are recomputed, before the rows above were added.</param>
    /// <param name="find">Reads a stored row (<see langword="null"/>: none).</param>
    /// <exception cref="ProjectionDataException">The hierarchy is deeper.</exception>
    public static void CheckDepth(IEnumerable<RowKey> keys, Func<RowKey, TRow?> find)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(find);
        foreach (var (within, where) in Hierarchies)
        {
            var level = keys.ToHashSet();
            var seen = new HashSet<RowKey>(level);
            for (var depth = 0; level.Count > 0; depth++)
            {
                if (depth > MaxDepth)
                    throw new ProjectionDataException($"The hierarchy of {typeof(TRow).Name} over '{within.Member}' is deeper than {MaxDepth} levels; limit its depth where a row gets its parent.");
                var above = new HashSet<RowKey>();
                foreach (var key in level)
                    if (find(key) is { } row && (where is null || where.Value(row) is true) && RollupHierarchy<TRow>.Parent(within, row) is { } parent
                        && new RowKey(key.Tenant, parent) is var up && seen.Add(up))
                        above.Add(up);
                level = above;
            }
        }
    }

    internal static void Add(RollupDependent<TRow> dependent)
    {
        lock (Gate)
            Volatile.Write(ref _dependents, [.. _dependents, dependent]);
    }

    /// <summary>
    /// The rows each dependent rollup must recompute after <paramref name="changes"/> (rows of <typeparamref name="TRow"/> before and
    /// after a write): those referenced before or after, where the reference, the filter or the collected value changed.
    /// </summary>
    /// <param name="changes">(tenant, row before or <see langword="null"/>, row after or <see langword="null"/>).</param>
    /// <returns>The touched rows per dependent; dependents without touched rows are left out.</returns>
    public static IReadOnlyList<(RollupDependent<TRow> Dependent, IReadOnlySet<RowKey> Touched)> Touched(IEnumerable<(Guid Tenant, TRow? Before, TRow? After)> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var dependents = Dependents;
        if (dependents.Count == 0)
            return [];
        var list = changes as IReadOnlyCollection<(Guid Tenant, TRow? Before, TRow? After)> ?? [.. changes];
        var result = new List<(RollupDependent<TRow>, IReadOnlySet<RowKey>)>(dependents.Count);
        foreach (var dependent in dependents)
        {
            var touched = new HashSet<RowKey>();
            foreach (var (tenant, before, after) in list)
                dependent.Touched(tenant, before, after, touched);
            if (touched.Count > 0)
                result.Add((dependent, touched));
        }
        return result;
    }

    /// <summary>The row with every rollup set from <paramref name="values"/> (one per <see cref="IProjection{TRow}.Rollups"/>, in order); the same instance when nothing changed.</summary>
    /// <param name="row">The row.</param>
    /// <param name="values">The values.</param>
    /// <returns>The row.</returns>
    public static Versioned<TRow> Apply(Versioned<TRow> row, IReadOnlyList<RollupValues> values)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(values);
        var rollups = TRow.Rollups;
        if (values.Count != rollups.Count)
            throw new ArgumentException($"{typeof(TRow).Name} has {rollups.Count} rollups; {values.Count} values were given.", nameof(values));
        var next = row.Row;
        for (var i = 0; i < rollups.Count; i++)
            next = rollups[i].Apply(row.Key, next, values[i]);
        return ReferenceEquals(next, row.Row) ? row : row with { Row = next };
    }

    // the in-memory computation over the referencing stores
    internal static RollupValues[] Compute(IReadModels models, IReadOnlyDictionary<RowKey, TRow> rows)
        => [.. TRow.Rollups.Select(r => r.Compute(models, rows))];

    /// <summary>
    /// The projections this row's rollups read (§23), and with a rollup over a rollup (§29) the projections those rollups read, to any
    /// depth: each once, nearest first.
    /// </summary>
    internal static IReadOnlyList<IRollupSource> Chain()
    {
        var all = new List<IRollupSource>(TRow.Rollups);
        var seen = new HashSet<Type>();
        foreach (var rollup in TRow.Rollups)
            rollup.Upstream(all, seen);
        var names = new HashSet<(string, int)>();
        return [.. all.Where(s => names.Add((s.FromName, s.FromVersion)))];
    }

    /// <summary>
    /// The checkpoint a list of <typeparamref name="TRow"/> answers with (§23): <paramref name="own"/>, but
    /// <see cref="ProjectionState.Building"/> while a projection it rolls up over is still building (its rows are incomplete, so
    /// the rollups are; lists answer 503). Without rollups <paramref name="own"/> unchanged.
    /// </summary>
    /// <param name="models">The read stores.</param>
    /// <param name="own">The projection's own checkpoint.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>The checkpoint.</returns>
    public static async ValueTask<ProjectionCheckpoint> Checkpoint(IReadModels models, ProjectionCheckpoint own, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(models);
        if (own.State != ProjectionState.Current || !Any)
            return own;
        // §29: a rollup over a rollup is incomplete while a projection anywhere up its chain is building
        foreach (var source in Chain())
            if ((await source.FromCheckpoint(models, cancellationToken).ConfigureAwait(false)).State != ProjectionState.Current)
                return own with { State = ProjectionState.Building };
        return own;
    }

    /// <summary>
    /// Read-your-writes for a row with rollups (§23): after the projection's own wait, waits until every projection it rolls up
    /// over has handled <paramref name="position"/> too (a change to a referencing row reaches the rollup through that
    /// projection's write). <see langword="true"/> at once without rollups.
    /// </summary>
    /// <param name="positions">The positions to wait on.</param>
    /// <param name="position">A commit's position.</param>
    /// <param name="timeout">The time left of the wait.</param>
    /// <param name="time">The clock of the wait.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns><see langword="false"/> when one of them has not passed the position in time.</returns>
    public static async ValueTask<bool> WaitForSources(IProjectionPositions positions, Persistence.GlobalPosition position, TimeSpan timeout, TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(time);
        if (!Any || RollupWait.Nested.Value)
            return true;
        // the projections this one rolls up over, and with a rollup over a rollup (§29) theirs up the chain, all at this level: two
        // projections may roll up over each other's own columns, so a nested wait would never end
        RollupWait.Nested.Value = true;
        var start = time.GetTimestamp();
        foreach (var source in Chain())
        {
            var left = timeout - time.GetElapsedTime(start);
            if (!await source.FromWaitFor(positions, position, left < TimeSpan.Zero ? TimeSpan.Zero : left, cancellationToken).ConfigureAwait(false))
                return false;
        }
        return true;
    }

    /// <summary>The (name, version) of every projection <typeparamref name="TRow"/> rolls up over (for a store that reads checkpoints itself).</summary>
    public static IReadOnlyList<(string Name, int Version)> Sources => [.. Chain().Select(static r => (r.FromName, r.FromVersion))];

    internal static IEnumerable<ProjectionHost> Hosts(Persistence.IEventFeed feed, IReadModels models, ProjectionOptions? options, HashSet<(string, int)> seen)
        => TRow.Rollups.SelectMany(r => r.Hosts(feed, models, options, seen));
}

/// <summary>
/// The rollups of <typeparamref name="TRow"/> taken within a hierarchy of its own rows (§27), seen as a dependent of
/// <typeparamref name="TRow"/> itself: a row whose parent or whose <c>WithinWhere</c> changed (or that was created or removed) touches its
/// parent before and after; the store adds their ancestors.
/// </summary>
internal sealed class RollupHierarchy<TRow>(IReadOnlyList<(ProjectionColumn<TRow> Within, ProjectionColumn<TRow>? Where)> hierarchies,
    IReadOnlyList<ProjectionColumn<TRow>> rematched) : RollupDependent<TRow>
    where TRow : class, IProjection<TRow>
{
    public override string Name => TRow.Name;

    public override int Version => TRow.Version;

    public override void Touched(Guid tenant, TRow? before, TRow? after, ISet<RowKey> touched)
    {
        ArgumentNullException.ThrowIfNull(touched);
        foreach (var (within, where) in hierarchies)
        {
            if (before is not null && after is not null
                && Equals(within.Value(before), within.Value(after)) && (where is null || Equals(where.Value(before), where.Value(after)))
                && rematched.All(c => Equals(c.Value(before), c.Value(after))))
                continue;
            if (before is not null && Parent(within, before) is { } old)
                touched.Add(new RowKey(tenant, old));
            if (after is not null && Parent(within, after) is { } parent)
                touched.Add(new RowKey(tenant, parent));
        }
    }

    public override object Store(IReadModels models)
    {
        ArgumentNullException.ThrowIfNull(models);
        return models.Store<TRow>();
    }

    /// <summary>The row's parent id (<see langword="null"/> for none or <see cref="Guid.Empty"/>).</summary>
    public static Guid? Parent(ProjectionColumn<TRow> within, TRow row) => within.Value(row) is Guid id && id != Guid.Empty ? id : null;

    /// <summary>
    /// The rows of <paramref name="roots"/> and every row below them, to any depth, each with the nearest of the roots above it: a row
    /// has one parent, so each is visited once, however deep the roots lie in each other. Where a root lies below another one (or
    /// itself, in a loop), <paramref name="inside"/> gets the pair and the walk of the outer one ends.
    /// </summary>
    public static Dictionary<RowKey, RowKey> Below(IReadOnlyList<Versioned<TRow>> rows, IReadOnlySet<RowKey> roots, ProjectionColumn<TRow> within,
        ProjectionColumn<TRow>? where, List<(RowKey Outer, RowKey Inner)> inside)
    {
        var children = new Dictionary<RowKey, List<RowKey>>();
        foreach (var row in rows)
        {
            if (Parent(within, row.Row) is not { } parent || (where is not null && where.Value(row.Row) is not true))
                continue;
            var key = new RowKey(row.Key.Tenant, parent);
            if (!children.TryGetValue(key, out var list))
                children[key] = list = [];
            list.Add(row.Key);
        }
        var nearest = roots.ToDictionary(static r => r, static r => r);
        var queue = new Queue<RowKey>(roots);
        while (queue.TryDequeue(out var key))
        {
            if (!children.TryGetValue(key, out var below))
                continue;
            foreach (var child in below)
            {
                if (roots.Contains(child))
                {
                    inside.Add((nearest[key], child));
                    continue;
                }
                nearest[child] = nearest[key];
                queue.Enqueue(child);
            }
        }
        return nearest;
    }
}

/// <summary>A projection a rollup reads (§23), seen without its row types: the chain of a rollup over a rollup (§29).</summary>
internal interface IRollupSource
{
    string FromName { get; }

    int FromVersion { get; }

    ValueTask<ProjectionCheckpoint> FromCheckpoint(IReadModels models, CancellationToken cancellationToken);

    ValueTask<bool> FromWaitFor(IProjectionPositions positions, Persistence.GlobalPosition position, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>Set while <see cref="ProjectionRollups{TRow}.WaitForSources"/> waits for the referencing projections (an async-local scope).</summary>
internal static class RollupWait
{
    public static readonly AsyncLocal<bool> Nested = new();
}
