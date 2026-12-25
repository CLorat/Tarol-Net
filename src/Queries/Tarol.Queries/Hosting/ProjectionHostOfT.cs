using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.StronglyTypedId;

namespace Tarol.Queries;

/// <summary>
/// Runs the row projection <typeparamref name="TRow"/>: per batch, the events of its stream type, the stored rows of
/// their streams, <c>TRow.Apply</c> per event (events at or below a row's version are skipped, so a replay changes
/// nothing), and one guarded write of the changed rows and the checkpoint.
/// </summary>
/// <typeparam name="TRow">The <see cref="ProjectionAttribute"/> row record.</typeparam>
public sealed class ProjectionHost<TRow> : ProjectionHost
    where TRow : class, IProjection<TRow>
{
    private readonly IReadModelStore<TRow> _store;

    /// <summary>Creates the host.</summary>
    /// <param name="feed">The store's feed.</param>
    /// <param name="store">The read store of <typeparamref name="TRow"/>.</param>
    /// <param name="options">Batch, poll and backoff.</param>
    /// <param name="time">The clock of waits; default <see cref="TimeProvider.System"/>.</param>
    /// <param name="logger">Logs failed and refused batches; <see langword="null"/> = none.</param>
    /// <param name="signal">Wakes the host after a commit; <see langword="null"/> = poll.</param>
    /// <param name="gate">Lets one runner of the version work (step 15); <see langword="null"/> = every host runs.</param>
    /// <param name="meters">Creates the meter <see cref="ProjectionHost.MeterName"/>; <see langword="null"/> = a shared meter.</param>
    public ProjectionHost(IEventFeed feed, IReadModelStore<TRow> store, ProjectionOptions? options = null, TimeProvider? time = null,
        ILogger<ProjectionHost<TRow>>? logger = null, IFeedSignal? signal = null, IProjectionGate? gate = null, IMeterFactory? meters = null)
        : base(TRow.Name, TRow.Version, feed, options, time, logger, signal, gate, meters)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        ProjectionRollups<TRow>.Register();                                         // §23: the referencing writes recompute its rollups
    }

    /// <summary>The read store.</summary>
    public IReadModelStore<TRow> Store => _store;

    /// <summary>Test hook: called with the number of changed rows after they were computed and before the write; true throws (a crash).</summary>
    internal Func<int, bool>? CrashBeforeWrite { get; set; }

    /// <inheritdoc />
    protected override ValueTask Prepare(CancellationToken cancellationToken)
    {
        ProjectionCopies<TRow>.ThrowOnCycle();
        if (ProjectionCopies<TRow>.Any && _store.ReadModels is null)
            throw new InvalidOperationException($"{typeof(TRow).Name} copies members of other projections' rows ([From]); its store must come from IReadModels "
                + "(UseInMemoryReadModels, UseNpgsqlReadModels), which reads the referenced rows.");
        if (ProjectionRollups<TRow>.Any && _store.ReadModels is null)
            throw new InvalidOperationException($"{typeof(TRow).Name} rolls up the rows of other projections ([Count], [Collect]); its store must come from IReadModels "
                + "(UseInMemoryReadModels, UseNpgsqlReadModels), which reads the referencing rows.");
        return _store.Prepare(cancellationToken);
    }

    private protected override ValueTask<ProjectionCheckpoint?> Cap(CancellationToken cancellationToken)
        => ProjectionCopies<TRow>.Any && _store.ReadModels is { } models
            ? ProjectionCopies<TRow>.Cap(models, cancellationToken)
            : ValueTask.FromResult<ProjectionCheckpoint?>(null);

    /// <inheritdoc />
    protected override bool Reads(string streamType) => streamType == TRow.StreamType || ProjectionCopies<TRow>.StreamTypes.Contains(streamType);

    private protected override bool SkipsApplied => true;                              // by the row's version

    private protected override bool CopiesFrom(string projection, int version) => ProjectionCopies<TRow>.Sources.Contains((projection, version));

    /// <inheritdoc />
    protected override ValueTask<ProjectionCheckpoint> LoadCheckpoint(CancellationToken cancellationToken) => _store.Checkpoint(cancellationToken);

    /// <inheritdoc />
    protected override async ValueTask<(bool Written, int Rows)> Write(IReadOnlyList<PositionedEvent> events, GlobalPosition from,
        GlobalPosition through, ProjectionState state, CancellationToken cancellationToken)
    {
        var streamType = TRow.StreamType;
        var keys = new HashSet<RowKey>();
        var touched = new Dictionary<string, HashSet<RowKey>>(StringComparer.Ordinal);
        var types = ProjectionCopies<TRow>.StreamTypes;
        foreach (var e in events)
        {
            if (e.StreamType == streamType && Applies(e))
                keys.Add(KeyOf(e));
            if (types.Contains(e.StreamType))                                          // §21: a referenced row may have changed
            {
                if (!touched.TryGetValue(e.StreamType, out var streams))
                    touched[e.StreamType] = streams = [];
                streams.Add(new RowKey(TenantOf(e), e.Event.StreamId));
            }
        }
        var referenced = touched.Count == 0 || _store.ReadModels is not { } models
            ? []
            : await ProjectionCopies<TRow>.Referenced(models, touched, cancellationToken).ConfigureAwait(false);
        var stored = keys.Count == 0
            ? (IReadOnlyDictionary<RowKey, Versioned<TRow>>)new Dictionary<RowKey, Versioned<TRow>>()
            : await _store.Load(keys, cancellationToken).ConfigureAwait(false);
        var rows = new Dictionary<RowKey, Versioned<TRow>>(stored);
        var changed = new Dictionary<RowKey, Versioned<TRow>>();
        foreach (var e in events)
        {
            if (e.StreamType != streamType || !Applies(e))
                continue;
            var key = KeyOf(e);
            rows.TryGetValue(key, out var current);
            var version = e.Event.Event.Version;
            if (current is not null && version <= current.Version)
                continue;                                                              // applied before (a replay): idempotent by stream version
            var next = TRow.Apply(current?.Row, e.Event);
            if (next is null || ReferenceEquals(next, current?.Row))
                continue;                                                              // no row yet, or an event the projection ignores
            var versioned = new Versioned<TRow>(key, version, next) { Stream = e.Event.StreamId };
            rows[key] = versioned;
            changed[key] = versioned;
        }
        if (CrashBeforeWrite?.Invoke(changed.Count) == true)
            throw new InvalidOperationException("Test: crash before the write.");
        var written = await _store.Write(new ProjectionBatch<TRow>([.. changed.Values], from, through, state) { Referenced = referenced }, cancellationToken).ConfigureAwait(false);
        if (Observers.Count > 0)
        {
            // the rows the batch changed, and those whose copies it refreshed (§21): their tenants are told (IProjectionObserver)
            _changedTenants.Clear();
            foreach (var key in changed.Keys)
                _changedTenants.Add(key.Tenant);
            foreach (var key in referenced)
                _changedTenants.Add(key.Tenant);
        }
        return (written, changed.Count);
    }

    private readonly HashSet<Guid> _changedTenants = [];

    private protected override IReadOnlyCollection<Guid> ChangedTenants(IReadOnlyList<PositionedEvent> events, int rows) => [.. _changedTenants];

    // TN-54 (P-1): a row per entity takes the entity's events only, keyed by the entity id
    internal static bool Applies(PositionedEvent e) => !TRow.PerEntity || e.Event.Event.EntityId != Guid.Empty;

    internal static RowKey KeyOf(PositionedEvent e) => new(TenantOf(e), TRow.PerEntity ? e.Event.Event.EntityId : e.Event.StreamId);

    private static Guid TenantOf(PositionedEvent e) => e.Event.Context.Tenant.TryGetValue(out Id<ITenant> tenant) ? tenant.Value : Guid.Empty;
}
