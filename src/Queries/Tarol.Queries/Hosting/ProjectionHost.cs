using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tarol.Persistence;

namespace Tarol.Queries;

/// <summary>
/// Runs one projection version (QR-1): reads the <see cref="IEventFeed"/> after its stored checkpoint, a batch at a time,
/// and writes what the batch changed together with the checkpoint, guarded by the position the batch read from (a second
/// runner of the same projection is refused and re-reads). A hosted service: start it in the worker process, next to the
/// reaction worker. <see cref="ProjectionHost{TRow}"/> projects row records, <see cref="SqlProjectionHost"/> runs an
/// <see cref="ISqlProjection"/>.
/// </summary>
/// <remarks>
/// Every batch runs in an <see cref="ActivityKind.Internal"/> activity <c>project &lt;name&gt;</c> of
/// <see cref="ActivitySourceName"/>, linked to nothing (a batch mixes many commits). A failing batch is logged and retried
/// after a backoff; the projection stops, the decisions go on. A batch that fails because of the data of one stream is split
/// until that stream is found, and only it is set aside (<see cref="Quarantine"/>).
/// </remarks>
public abstract partial class ProjectionHost : BackgroundService
{
    /// <summary>The name of the <see cref="ActivitySource"/> of projections: add it to your tracing.</summary>
    public const string ActivitySourceName = "Tarol.Queries";

    private static readonly ActivitySource Source = new(ActivitySourceName);

    private readonly IEventFeed _feed;
    private readonly IFeedSignal? _signal;
    private readonly ProjectionOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _batch = new(1, 1);                                 // one batch at a time: another would write its events from the checkpoint this one moved
    private TaskCompletionSource _moved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ProjectionCheckpoint _checkpoint;
    private bool _loaded;
    private bool _prepared;
    private long _conflicts;
    private ProjectionFailure? _failure;
    private GlobalPosition? _goal;                                                     // what a building projection must have handled to be current
    private GlobalPosition? _head;                                                     // the feed's newest event, when this batch asked for it

    /// <summary>Creates a host. A host outside Tarol.Queries (search, step 18) derives from this class and implements
    /// <see cref="Prepare"/>, <see cref="LoadCheckpoint"/> and <see cref="Write"/>; the loop, gate, meters and waits are the same.</summary>
    /// <param name="name">The projection's name: the key of its checkpoint and of its gate.</param>
    /// <param name="version">Its version (≥ 1).</param>
    /// <param name="feed">The store's feed.</param>
    /// <param name="options">Batch, poll and backoff; <see langword="null"/> = the defaults.</param>
    /// <param name="time">The clock of waits; <see langword="null"/> = <see cref="TimeProvider.System"/>.</param>
    /// <param name="logger">The logger; <see langword="null"/> = none.</param>
    /// <param name="signal">Wakes the host after a commit; <see langword="null"/> = poll only.</param>
    /// <param name="gate">Lets one runner of the version work (step 15); <see langword="null"/> = every host runs.</param>
    /// <param name="meters">Creates the meter <see cref="MeterName"/>; <see langword="null"/> = a shared meter.</param>
    protected ProjectionHost(string name, int version, IEventFeed feed, ProjectionOptions? options, TimeProvider? time, ILogger? logger,
        IFeedSignal? signal, IProjectionGate? gate, IMeterFactory? meters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        ArgumentNullException.ThrowIfNull(feed);
        options = (options ?? new ProjectionOptions()).Copy();
        options.Validate();
        Name = name;
        Version = version;
        _feed = feed;
        _options = options;
        _time = time ?? TimeProvider.System;
        _log = logger ?? NullLogger.Instance;
        _signal = signal;
        _runnerGate = gate;
        var meter = meters?.Create(MeterName) ?? SharedMeter;
        _events = meter.CreateCounter<long>("tarol.projections.events", "{event}", "Feed events in projection batches, by outcome (written, refused).");
        _batches = meter.CreateCounter<long>("tarol.projections.batches", "{batch}", "Projection batches, by outcome (written, refused).");
        _quarantines = meter.CreateCounter<long>("tarol.projections.quarantines", "{stream}",
            "Streams a projection set aside because their data cannot be applied, by outcome (quarantined, failed, released).");
        _batchDuration = meter.CreateHistogram<double>("tarol.projections.batch.duration", "s", "Duration of a projection batch: read, apply, write.");
    }

    /// <summary>The name of the projections' meter (step 15).</summary>
    public const string MeterName = "Tarol.Queries";

    private static readonly Meter SharedMeter = new(MeterName);
    private readonly IProjectionGate? _runnerGate;
    private readonly Counter<long> _events;
    private readonly Counter<long> _batches;
    private readonly Counter<long> _quarantines;
    private readonly Histogram<double> _batchDuration;
    private IProjectionGateLease? _lease;

    /// <summary>
    /// Whether this host runs batches: it holds the projection's gate (<see cref="IProjectionGate"/>, step 15), or there is no
    /// gate. A host without the gate waits and asks again every <see cref="IProjectionGate.RetryEvery"/>.
    /// </summary>
    public bool IsRunner => _runnerGate is null || Volatile.Read(ref _lease) is not null;

    /// <summary>The projection's name.</summary>
    public string Name { get; }

    /// <summary>The projection's version.</summary>
    public int Version { get; }

    /// <summary>The position of the last event this host handled (as far as this process knows).</summary>
    public GlobalPosition Position
    {
        get
        {
            lock (_gate)
                return _checkpoint.Position;
        }
    }

    /// <summary>Building or current (as far as this process knows).</summary>
    public ProjectionState State
    {
        get
        {
            lock (_gate)
                return _checkpoint.State;
        }
    }

    /// <summary>How many batches the checkpoint guard refused because another runner moved it.</summary>
    public long Conflicts => Interlocked.Read(ref _conflicts);

    /// <summary>
    /// The last failure of the running loop while it keeps failing (it retries with backoff), <see langword="null"/> after a
    /// batch succeeds (Tatalu FB-F05.8-3: a read table that cannot be created kept the projection building, seen only as a
    /// warning). <see cref="ProjectionHosts.Failing"/> and the readiness check of
    /// <see cref="ProjectionsBuilder.ReadyWhenCurrent"/> name it.
    /// </summary>
    public ProjectionFailure? LastFailure => Volatile.Read(ref _failure);

    /// <summary>
    /// Told after every written batch that changed rows (<see cref="IProjectionObserver"/>), in order; empty by default.
    /// <see cref="ProjectionsBuilder"/> sets the observers registered in DI.
    /// </summary>
    public IReadOnlyList<IProjectionObserver> Observers { get; init; } = [];

    /// <summary>
    /// The process's limit on batches running at once (<see cref="ProjectionConcurrency"/>): the running loop waits for a slot
    /// before each batch and gives it back after. <see cref="ProjectionsBuilder"/> sets the one in DI; <see langword="null"/>
    /// (a host created directly) = no limit. <see cref="RunOnce"/> and <see cref="CatchUp"/> called by you are not limited.
    /// </summary>
    public ProjectionConcurrency? Concurrency { get; init; }

    /// <summary>Reads and writes one batch. While another one of this host runs, it waits for that one.</summary>
    /// <param name="cancellationToken">Cancels the batch (nothing is written).</param>
    /// <returns>
    /// 0 when there is nothing to do now. Otherwise the number of feed events read, or 1 when it read none and has to be called again:
    /// another runner moved the checkpoint, a quarantined stream is to be tried, or a building projection came to the end of the feed.
    /// </returns>
    public async Task<int> RunOnce(CancellationToken cancellationToken = default)
    {
        await _batch.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunBatch(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _batch.Release();
        }
    }

    private async Task<int> RunBatch(CancellationToken cancellationToken)
    {
        if (!_prepared)
        {
            await Prepare(cancellationToken).ConfigureAwait(false);
            _prepared = true;
        }
        if (!_loaded)
        {
            var stored = await LoadCheckpoint(cancellationToken).ConfigureAwait(false);
            if (Isolates)
                await LoadQuarantine(cancellationToken).ConfigureAwait(false);
            lock (_gate)
                _checkpoint = stored;
            _loaded = true;
        }
        if (Isolates && !await RetryRequested(cancellationToken).ConfigureAwait(false))
            return 1;                                                                  // another runner moved the checkpoint: read again
        ProjectionCheckpoint current;
        lock (_gate)
            current = _checkpoint;

        var events = new List<PositionedEvent>(Math.Min(_options.Batch, 4096));
        var unreadable = new List<UnreadableEvent>();
        // §21: a projection with copies never reads past the projections it copies from (their rows must hold the batch's events)
        var cap = await Cap(cancellationToken).ConfigureAwait(false);
        var capped = await Read(current.Position, cap?.Position, events, unreadable, cancellationToken).ConfigureAwait(false);
        var read = events.Count + unreadable.Count;
        var to = events.Count > 0 ? events[^1].Position : current.Position;
        if (unreadable.Count > 0 && unreadable[^1].Position > to)
            to = unreadable[^1].Position;
        var state = current.State;
        _head = null;
        var first = false;
        if (state == ProjectionState.Current)
            _goal = null;
        else if (capped ? cap!.Value.State == ProjectionState.Current : read < _options.Batch)
        {
            first = _goal is null;
            if (await Reached(to, cancellationToken).ConfigureAwait(false))
                state = ProjectionState.Current;
        }
        if (read == 0 && state == current.State)
            return _untried || first ? 1 : 0;                                          // 1: quarantined streams wait for their first try here, or the newest event may have come after the read

        var written = Isolates
            ? await WriteIsolated(events, unreadable, to, state, cancellationToken).ConfigureAwait(false)
            : await Commit(events, to, state, cancellationToken).ConfigureAwait(false);
        return written ? read : Math.Max(read, 1);
    }

    /// <summary>
    /// Whether a building projection that handled <paramref name="to"/> is current: it handled the event that was the newest when it
    /// first came to the end of the feed. An open transaction can hold that one back (§35). The newest of today would be a goal that
    /// moves while somebody writes; it only counts when it is older, because the streams behind it were deleted.
    /// </summary>
    private async ValueTask<bool> Reached(GlobalPosition to, CancellationToken cancellationToken)
    {
        var head = await _feed.Head(cancellationToken).ConfigureAwait(false);
        _head = head;
        if (_goal is not { } goal || head < goal)
            _goal = goal = head;
        return to >= goal;
    }

    // a page of the feed up to the cap; whether the cap cut it. With a quarantine an undecodable event does not fail the page
    private async ValueTask<bool> Read(GlobalPosition after, GlobalPosition? cap, List<PositionedEvent> events, List<UnreadableEvent> unreadable, CancellationToken cancellationToken)
    {
        var capped = false;
        var page = Isolates
            ? _feed.ReadAll(after, _options.Batch, unreadable, cancellationToken)
            : _feed.ReadAll(after, _options.Batch, cancellationToken);
        await foreach (var e in page.ConfigureAwait(false))
        {
            if (e.Position > cap)
            {
                capped = true;
                break;
            }
            events.Add(e);
        }
        return unreadable.RemoveAll(u => u.Position > cap) > 0 || capped;
    }

    // one guarded write from the known checkpoint; false: another runner moved it, the host reads again
    private async ValueTask<bool> Commit(List<PositionedEvent> events, GlobalPosition to, ProjectionState state, CancellationToken cancellationToken)
    {
        ProjectionCheckpoint current;
        lock (_gate)
            current = _checkpoint;
        var started = Stopwatch.GetTimestamp();
        using var activity = Source.StartActivity(ActivityKind.Internal, default(ActivityContext), name: "project " + Name);
        activity?.SetTag("tarol.projection", Name);
        activity?.SetTag("tarol.projection.version", Version);
        activity?.SetTag("tarol.events", events.Count);
        var (written, rows) = await Write(events, current.Position, to, state, cancellationToken).ConfigureAwait(false);
        activity?.SetTag("tarol.rows", rows);
        var tags = new TagList { { "tarol.projection", Name }, { "tarol.outcome", written ? "written" : "refused" } };
        _batches.Add(1, tags);
        _events.Add(events.Count, tags);
        _batchDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        if (!written)
        {
            activity?.SetTag("tarol.conflict", true);
            Conflict(current.Position);
            return false;
        }
        TaskCompletionSource moved;
        lock (_gate)
        {
            _checkpoint = new ProjectionCheckpoint(to, state);
            moved = _moved;
            _moved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        moved.TrySetResult();
        if (state != current.State)
            BecameCurrent(_log, Name, Version, to.Transaction, to.Position);
        if (rows > 0)
            Applied(events);
        if (Observers.Count > 0)
            Tell(events, rows, to, state);
        return true;
    }

    private void Conflict(GlobalPosition at)
    {
        Interlocked.Increment(ref _conflicts);
        _loaded = false;                                                               // another runner moved the checkpoint: re-read
        Refused(_log, Name, Version, at.Transaction, at.Position);
    }

    /// <summary>
    /// Runs batches until the feed has no more events (tests, one-off rebuilds). While an open transaction holds events back
    /// (persistence.md §9) it returns without them, and a projection that is <see cref="ProjectionState.Building"/> stays so.
    /// </summary>
    /// <param name="cancellationToken">Cancels the catch-up.</param>
    /// <returns>The number of feed events read.</returns>
    public async Task<long> CatchUp(CancellationToken cancellationToken = default)
    {
        long total = 0;
        for (int read; (read = await RunOnce(cancellationToken).ConfigureAwait(false)) > 0;)
            total += read;
        return total;
    }

    /// <summary>
    /// Read-your-writes in this process: waits until the projection has handled <paramref name="position"/> (a commit's
    /// position, <c>Tarol-Position</c>), up to <paramref name="timeout"/>.
    /// </summary>
    /// <param name="position">The position to pass.</param>
    /// <param name="timeout">The longest wait.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns><see langword="true"/> when the checkpoint passed it; <see langword="false"/> on timeout.</returns>
    public async Task<bool> WaitFor(GlobalPosition position, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var end = _time.GetTimestamp() + (long)(timeout.TotalSeconds * _time.TimestampFrequency);
        while (true)
        {
            Task moved;
            lock (_gate)
            {
                if (_checkpoint.Position >= position)
                    return true;
                moved = _moved.Task;
            }
            var left = end - _time.GetTimestamp();
            if (left <= 0)
                return false;
            try
            {
                await moved.WaitAsync(TimeSpan.FromSeconds((double)left / _time.TimestampFrequency), _time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return Position >= position;
            }
        }
    }

    /// <summary>
    /// Waits until this host has handled every commit there was once (<see cref="ProjectionState.Current"/>), up to
    /// <paramref name="timeout"/> (TN-26, Tatalu FB-INT2-3). The host must be running (or a test must drive it).
    /// </summary>
    /// <param name="timeout">The longest wait.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns><see langword="true"/> when it is current; <see langword="false"/> on timeout.</returns>
    public async Task<bool> WaitUntilCurrent(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var end = _time.GetTimestamp() + (long)(timeout.TotalSeconds * _time.TimestampFrequency);
        while (true)
        {
            Task moved;
            lock (_gate)
            {
                if (_checkpoint.State == ProjectionState.Current)
                    return true;
                moved = _moved.Task;
            }
            var left = end - _time.GetTimestamp();
            if (left <= 0)
                return false;
            try
            {
                await moved.WaitAsync(TimeSpan.FromSeconds((double)left / _time.TimestampFrequency), _time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return State == ProjectionState.Current;
            }
        }
    }

    /// <summary>How long an erasure waits for this host while it builds (<see cref="ProjectionOptions.ErasureWait"/>).</summary>
    internal TimeSpan ErasureWait => _options.ErasureWait;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var poll = _options.PollFor(_signal is not null);
        var failures = 0;
        try
        {
            await Loop(poll, failures, stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            if (Interlocked.Exchange(ref _lease, null) is { } lease)
                await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Holds the gate before a batch (step 15, O-8): false = another runner works, wait and ask again.</summary>
    private async ValueTask<bool> Gate(CancellationToken cancellationToken)
    {
        if (_runnerGate is null)
            return true;
        if (_lease is { } held)
        {
            if (await held.Held(cancellationToken).ConfigureAwait(false))
                return true;
            Volatile.Write(ref _lease, null);
            await held.DisposeAsync().ConfigureAwait(false);
            GateLost(_log, Name, Version);
        }
        var lease = await _runnerGate.TryEnter(Name, Version, cancellationToken).ConfigureAwait(false);
        if (lease is null)
            return false;
        _loaded = false;                                                               // the previous runner moved the checkpoint
        Volatile.Write(ref _lease, lease);
        GateTaken(_log, Name, Version);
        return true;
    }

    private async Task Loop(TimeSpan poll, int failures, CancellationToken stoppingToken)
    {
        var notifies = _signal is { Notifies: true };
        Task? word = null;                                                             // the wait for the signal's next word
        long asked = 0;                                                                // when that wait began
        var news = notifies;                                                           // whether something may have been committed that no read has shown
        var retry = TimeSpan.Zero;                                                     // the next look for events held back; zero = none are
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await Gate(stoppingToken).ConfigureAwait(false))
                {
                    (news, retry) = (notifies, TimeSpan.Zero);
                    await Task.Delay(_runnerGate!.RetryEvery, _time, stoppingToken).ConfigureAwait(false);
                    continue;
                }
                if (notifies && word is null)
                {
                    asked = _time.GetTimestamp();
                    word = _signal!.Wait(poll, stoppingToken).AsTask();                // before the read: a word that comes during it counts
                }
                var (read, held) = await Batch(news && retry == TimeSpan.Zero, stoppingToken).ConfigureAwait(false);
                failures = 0;
                Volatile.Write(ref _failure, null);
                if (read > 0)
                {
                    (news, retry) = (notifies, TimeSpan.Zero);
                    continue;                                                          // after a partial batch too: one more read finds nothing or the next commits
                }
                if (held)
                    retry = FirstRetry;
                if (retry > TimeSpan.Zero && retry < poll)                             // the transaction that holds them back ends without a word
                {
                    await word!.WaitAsync(retry, _time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (!word.IsCompleted)
                    {
                        retry *= 2;                                                    // up to the poll: a long transaction costs a handful of reads
                        continue;
                    }
                }
                var idle = word ?? _signal?.Wait(poll, stoppingToken).AsTask() ?? Task.Delay(poll, _time, stoppingToken);
                word = null;
                var busy = idle.IsCompleted;                                           // it ended while the host worked: no telling by what
                await idle.ConfigureAwait(false);
                news = notifies && (busy || _time.GetElapsedTime(asked) < poll);       // a word, not the poll
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _loaded = false;
                failures++;
                var wait = TimeSpan.FromTicks(Math.Min(_options.MaxBackoff.Ticks, _options.Backoff.Ticks * (1L << Math.Min(failures - 1, 20))));
                Volatile.Write(ref _failure, new ProjectionFailure(Describe(e), failures, _time.GetUtcNow(), Prepared: _prepared));
                if (!_prepared)
                    PrepareFailed(_log, e, Name, Version, failures, wait);
                else
                    BatchFailed(_log, e, Name, Version, failures, wait);
                try
                {
                    await Task.Delay(wait, _time, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>The first look for events that an open transaction holds back; each further one waits twice as long, up to the poll.</summary>
    internal static readonly TimeSpan FirstRetry = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// One batch of the running loop, inside a slot of <see cref="Concurrency"/> (it holds a pooled connection); with
    /// <paramref name="look"/> an empty one also says whether the feed holds events back.
    /// </summary>
    private async Task<(int Read, bool Held)> Batch(bool look, CancellationToken cancellationToken)
    {
        if (Concurrency is null)
            return await Once().ConfigureAwait(false);
        using var slot = await Concurrency.Enter(cancellationToken).ConfigureAwait(false);
        return await Once().ConfigureAwait(false);

        async Task<(int Read, bool Held)> Once()
        {
            var read = await RunOnce(cancellationToken).ConfigureAwait(false);
            return (read, look && read == 0 && (_head ?? await _feed.Head(cancellationToken).ConfigureAwait(false)) > Position);
        }
    }

    private void Tell(IReadOnlyList<PositionedEvent> events, int rows, GlobalPosition to, ProjectionState state)
    {
        var tenants = ChangedTenants(events, rows);
        if (tenants.Count == 0)
            return;
        var written = new ProjectionWritten(Name, Version, tenants, to, state);
        foreach (var observer in Observers)
        {
            try
            {
                observer.Written(written);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                ObserverFailed(_log, e, Name, Version, observer.GetType().Name);              // the projection goes on
            }
        }
    }

    /// <summary>
    /// The tenants whose rows the last written batch changed (<see cref="IProjectionObserver"/>; asked only with observers):
    /// by default those of every event of the batch when <see cref="Write"/> reported rows, none otherwise.
    /// </summary>
    private protected virtual IReadOnlyCollection<Guid> ChangedTenants(IReadOnlyList<PositionedEvent> events, int rows)
    {
        if (rows == 0)
            return [];
        var tenants = new HashSet<Guid>();
        foreach (var e in events)
            tenants.Add(e.Event.Context.Tenant.TryGetValue(out Tarol.StronglyTypedId.Id<Tarol.Kernel.ITenant> tenant) ? tenant.Value : Guid.Empty);
        return tenants;
    }

    /// <summary>How far the feed may be read (§21: the lowest checkpoint of the projections a row copies from); <see langword="null"/> = to its head.</summary>
    private protected virtual ValueTask<ProjectionCheckpoint?> Cap(CancellationToken cancellationToken) => ValueTask.FromResult<ProjectionCheckpoint?>(null);

    /// <summary>Creates what the projection stores into (idempotent); called once before the first batch.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task.</returns>
    protected abstract ValueTask Prepare(CancellationToken cancellationToken);

    /// <summary>Reads the stored checkpoint (<see cref="GlobalPosition.Start"/> and building before the first batch).</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The checkpoint.</returns>
    protected abstract ValueTask<ProjectionCheckpoint> LoadCheckpoint(CancellationToken cancellationToken);

    /// <summary>
    /// Applies and writes a batch with the guarded checkpoint move: the checkpoint moves from <paramref name="from"/> to
    /// <paramref name="through"/> only while it is still at <paramref name="from"/>, together with what the batch wrote.
    /// </summary>
    /// <param name="events">The feed events of the batch, in order (every stream type); empty when only the state changes.</param>
    /// <param name="from">The checkpoint the batch read after.</param>
    /// <param name="through">The position of the batch's last event (equal to <paramref name="from"/> when only the state changes).</param>
    /// <param name="state">The state after the batch.</param>
    /// <param name="cancellationToken">Cancels the batch (nothing is written).</param>
    /// <returns>Whether it was written (<see langword="false"/>: another runner moved the checkpoint, the host reads again) and how many rows changed.</returns>
    protected abstract ValueTask<(bool Written, int Rows)> Write(IReadOnlyList<PositionedEvent> events, GlobalPosition from, GlobalPosition through,
        ProjectionState state, CancellationToken cancellationToken);

    [LoggerMessage(EventId = 12012, Level = LogLevel.Warning, Message = "Projection {Projection} v{Version}: the observer {Observer} failed; the projection goes on")]
    private static partial void ObserverFailed(ILogger logger, Exception exception, string projection, int version, string observer);

    [LoggerMessage(EventId = 12010, Level = LogLevel.Information, Message = "Projection {Projection} v{Version}: this host is the runner")]
    private static partial void GateTaken(ILogger logger, string projection, int version);

    [LoggerMessage(EventId = 12011, Level = LogLevel.Warning, Message = "Projection {Projection} v{Version}: the runner's gate was lost; asking again")]
    private static partial void GateLost(ILogger logger, string projection, int version);

    private static string Describe(Exception e)
    {
        var inner = e is AggregateException { InnerException: { } first } ? first : e;
        return inner.GetType().Name + ": " + inner.Message;
    }

    [LoggerMessage(EventId = 12004, Level = LogLevel.Error, Message = "Projection {Projection} v{Version}: its storage cannot be prepared (attempt {Failures}); it stays building and tries again in {Wait}")]
    private static partial void PrepareFailed(ILogger logger, Exception exception, string projection, int version, int failures, TimeSpan wait);

    [LoggerMessage(EventId = 12001, Level = LogLevel.Warning, Message = "Projection {Projection} v{Version}: batch {Failures} failed; trying again in {Wait}")]
    private static partial void BatchFailed(ILogger logger, Exception exception, string projection, int version, int failures, TimeSpan wait);

    [LoggerMessage(EventId = 12002, Level = LogLevel.Information, Message = "Projection {Projection} v{Version}: another runner moved the checkpoint from {Transaction}.{Position}; reading again")]
    private static partial void Refused(ILogger logger, string projection, int version, ulong transaction, long position);

    [LoggerMessage(EventId = 12003, Level = LogLevel.Information, Message = "Projection {Projection} v{Version} is current at {Transaction}.{Position}")]
    private static partial void BecameCurrent(ILogger logger, string projection, int version, ulong transaction, long position);
}

/// <summary>Why a projection's loop failed (<see cref="ProjectionHost.LastFailure"/>).</summary>
/// <param name="Message">The exception's type and message (no values of rows: database errors name columns and SQL states).</param>
/// <param name="Failures">How many attempts in a row failed.</param>
/// <param name="At">When the last attempt failed.</param>
/// <param name="Prepared">Whether the storage was prepared; <see langword="false"/>: creating the read table failed.</param>
public sealed record ProjectionFailure(string Message, int Failures, DateTimeOffset At, bool Prepared);
