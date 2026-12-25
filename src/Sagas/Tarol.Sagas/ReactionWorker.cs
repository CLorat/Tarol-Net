using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tarol.Changes;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Results;

namespace Tarol.Sagas;

/// <summary>What happened to one claimed row.</summary>
/// <param name="Row">The row as claimed.</param>
/// <param name="Verdict">Done, retried or buried.</param>
/// <param name="Reason">Why it was not done (the error code, or the exception).</param>
/// <param name="Kept">
/// Whether the outbox accepted the verdict; <see langword="false"/>: the lease was lost to another worker (also when the
/// heartbeat found it lost and stopped the run: <see cref="Verdict.Retry"/> then, with nothing recorded).
/// </param>
public sealed record ReactionAttempt(OutboxRow Row, Verdict Verdict, Option<string> Reason, bool Kept);

/// <summary>
/// One worker loop over an <see cref="IOutbox"/> (docs/architecture/sagas.md §3): claim a batch, run each row through its
/// <see cref="IOutboxRowHandler"/> (a reaction: <see cref="ReactionSet.Run"/> through the <see cref="ChangePipeline"/>, as
/// the system on behalf of the user, caused by the event, keyed by reaction and event id; a publication or an effect of
/// <c>Tarol.Messaging</c>), then complete, retry with backoff, or bury the row.
/// </summary>
/// <remarks>
/// <para>While a row runs, the worker extends its lease every <see cref="ReactionOptions.Lease"/>/3
/// (<see cref="IOutbox.Extend"/>), so a reaction or effect that takes longer than the lease is not claimed again and run
/// alongside itself. When the lease is lost all the same (the store was unreachable for longer than the lease), the token
/// the handler runs with is cancelled and no verdict is recorded: the row belongs to the worker that claimed it again.</para>
/// <para>Every row runs in its own <see cref="ActivityKind.Consumer"/> activity of <see cref="ActivitySourceName"/>, named by its
/// handler (<c>reaction &lt;name&gt;</c>, <c>publish &lt;contract&gt;</c>, <c>effect &lt;name&gt;</c>), linked to
/// the trace that committed the event (a saga's next step can be days later; it is never a child). The reaction's own
/// commit records that activity, so the next hop links to it.</para>
/// </remarks>
public sealed partial class ReactionWorker
{
    /// <summary>The name of the <see cref="ActivitySource"/> of reactions: add it to your tracing.</summary>
    public const string ActivitySourceName = "Tarol.Sagas";

    /// <summary>The name of the reactions' meter (step 15): <c>tarol.reactions.runs</c>, <c>.duration</c>, <c>.lateness</c>.</summary>
    public const string MeterName = "Tarol.Sagas";

    private static readonly ActivitySource Source = new(ActivitySourceName);
    private static readonly Meter SharedMeter = new(MeterName);
    private readonly Counter<long> _runs;
    private readonly Histogram<double> _duration;
    private readonly Histogram<double> _lateness;

    private readonly IOutbox _outbox;
    private readonly IOutboxRowHandler _rows;
    private readonly ChangePipeline _pipeline;
    private readonly TimeProvider _time;
    private readonly TimeProvider _infrastructure;
    private readonly ReactionOptions _options;
    private readonly ILogger _log;

    /// <summary>Creates a worker loop.</summary>
    /// <param name="outbox">The store's outbox.</param>
    /// <param name="rows">
    /// What runs the rows: the application's reactions (<c>GeneratedReactions.Set</c>, or a combined set), or
    /// <see cref="OutboxRows"/> joining them with publications and effects (<c>Tarol.Messaging</c>).
    /// </param>
    /// <param name="pipeline">The pipeline the reactions run through.</param>
    /// <param name="time">
    /// Business time: the lateness of a row (the store's clock decides what is due). Leases, retry backoffs and polling run on
    /// <see cref="ReactionOptions.InfrastructureTime"/>, by default this clock too (N-24).
    /// </param>
    /// <param name="options">Batch, lease, poll interval and policy.</param>
    /// <param name="logger">Logs retries, dead letters and lost leases; <see langword="null"/> = none.</param>
    /// <param name="meters">Creates the meter <see cref="MeterName"/> (the host's <see cref="IMeterFactory"/>); <see langword="null"/> = a shared meter.</param>
    public ReactionWorker(IOutbox outbox, IOutboxRowHandler rows, ChangePipeline pipeline, TimeProvider time, ReactionOptions? options = null,
        ILogger? logger = null, IMeterFactory? meters = null)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(time);
        options ??= new ReactionOptions();
        options.Validate();
        _outbox = outbox;
        _rows = rows;
        _pipeline = pipeline;
        _time = time;
        _infrastructure = options.InfrastructureTime ?? time;
        _options = options;
        _log = logger ?? NullLogger.Instance;
        var meter = meters?.Create(MeterName) ?? SharedMeter;
        _runs = meter.CreateCounter<long>("tarol.reactions.runs", "{row}", "Outbox rows handled, by reaction and outcome (completed, retried, buried).");
        _duration = meter.CreateHistogram<double>("tarol.reactions.duration", "s", "Duration of a reaction row, its verdict included.");
        _lateness = meter.CreateHistogram<double>("tarol.reactions.lateness", "s", "Start of a reaction row minus the time it was due.");
    }

    /// <summary>Claims one batch and handles it.</summary>
    /// <param name="cancellationToken">
    /// Cancels between rows and the reaction in flight (its row keeps its lease and comes back after it); a reaction that
    /// has run still gets its verdict recorded.
    /// </param>
    /// <returns>What happened to each claimed row; empty when nothing was due.</returns>
    public async Task<IReadOnlyList<ReactionAttempt>> RunOnce(CancellationToken cancellationToken = default)
    {
        // the whole batch shares one lease: a row is started only while at least half of it is left, so a slow batch does not
        // run its tail after the lease expired, alongside another worker that claimed those rows again. Only the row that
        // runs has its lease extended (Beat); the rows behind a slow one go back, or to the worker that claimed them since.
        var claimedAt = _infrastructure.GetUtcNow();
        var startBefore = claimedAt + _options.Lease / 2;
        var rows = await _outbox.Claim(_options.Batch, _options.Lease, cancellationToken).ConfigureAwait(false);
        var attempts = new List<ReactionAttempt>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_infrastructure.GetUtcNow() >= startBefore)
            {
                await ReleaseRest(rows, i).ConfigureAwait(false);
                break;
            }
            attempts.Add(await Handle(rows[i], claimedAt + _options.Lease, cancellationToken).ConfigureAwait(false));
        }
        return attempts;
    }

    /// <summary>Hands the rows from <paramref name="from"/> on back unrun (not counted as attempts); they are due again at once.</summary>
    private async Task ReleaseRest(IReadOnlyList<OutboxRow> rows, int from)
    {
        BatchOutlived(_log, rows.Count - from, rows.Count);
        for (var i = from; i < rows.Count; i++)
        {
            try
            {
                _ = await _outbox.Release(rows[i], CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                LoopFailed(_log, e);                                                    // the lease brings the rest back
                return;
            }
        }
    }

    /// <summary>Runs rounds until nothing is due: an event, its reactions, their events' reactions, … (tests, one-off jobs).</summary>
    /// <param name="cancellationToken">Cancels the drain.</param>
    /// <returns>Every attempt, in order.</returns>
    public async Task<IReadOnlyList<ReactionAttempt>> Drain(CancellationToken cancellationToken = default)
    {
        var all = new List<ReactionAttempt>();
        for (IReadOnlyList<ReactionAttempt> round; (round = await RunOnce(cancellationToken).ConfigureAwait(false)).Count > 0;)
            all.AddRange(round);
        return all;
    }

    /// <summary>Loops until <paramref name="cancellationToken"/> is cancelled: claim, handle, wait for rows when idle.</summary>
    /// <param name="cancellationToken">Stops the loop.</param>
    /// <returns>A task that completes when the loop stopped.</returns>
    public async Task Run(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if ((await RunOnce(cancellationToken).ConfigureAwait(false)).Count == 0)
                    await _outbox.WaitForRows(_options.PollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // the store is unreachable or a claim failed: the rows stay, so wait and try again
                LoopFailed(_log, e);
                try
                {
                    await Task.Delay(_options.PollInterval * 10, _infrastructure, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Handles a row claimed just now with <see cref="ReactionOptions.Lease"/> (the test kit's drain).</summary>
    internal Task<ReactionAttempt> Handle(OutboxRow row, CancellationToken cancellationToken)
        => Handle(row, _infrastructure.GetUtcNow() + _options.Lease, cancellationToken);

    /// <summary>Runs a claimed row and records its verdict; <paramref name="held"/> is until when its lease holds at the latest.</summary>
    internal async Task<ReactionAttempt> Handle(OutboxRow row, DateTimeOffset held, CancellationToken cancellationToken)
    {
        ActivityLink[]? links = row.Traceparent.TryGetValue(out string? traceparent) && ActivityContext.TryParse(traceparent, null, out var origin)
            ? [new ActivityLink(origin)]
            : null;
        using var activity = Source.StartActivity(ActivityKind.Consumer, default(ActivityContext), links: links, name: _rows.ActivityName(row.Reaction));
        activity?.SetTag("tarol.reaction", row.Reaction);
        activity?.SetTag("tarol.stream.type", row.Event.StreamType);
        activity?.SetTag("tarol.stream.id", row.Event.Event.StreamId.ToString());
        activity?.SetTag("messaging.message.id", row.Event.Event.EventId.ToString());
        activity?.SetTag("tarol.attempt", row.Attempts);
        var started = Stopwatch.GetTimestamp();
        if (row.DueAt is { } due)
            _lateness.Record(Math.Max(0, (_time.GetUtcNow() - due).TotalSeconds), new KeyValuePair<string, object?>("tarol.reaction", row.Reaction));

        Verdict verdict;
        string? reason = null;
        var versionConflict = false;
        var stopped = false;
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var beat = Beat(row, held, lease);
        try
        {
            var result = await _rows.RunPositioned(_pipeline, row.Reaction, row.Event, lease.Token).ConfigureAwait(false);
            verdict = DeliveryPolicy.Classify(result);
            if (result.TryGetValue(out Violation? violation))
            {
                reason = Describe(violation);
                versionConflict = violation is Error { Type: ErrorType.Conflict, Code: StoreErrors.VersionConflictCode };
            }
        }
        catch (OperationCanceledException) when (lease.IsCancellationRequested)
        {
            stopped = true;                                                         // shutdown, or the heartbeat lost the lease
            verdict = Verdict.Retry;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            verdict = Verdict.Retry;
            reason = e.GetType().Name + ": " + e.Message;
        }
        finally
        {
            await lease.CancelAsync().ConfigureAwait(false);                        // the run is over: stop the heartbeat
            await beat.ConfigureAwait(false);
        }
        if (stopped)
        {
            cancellationToken.ThrowIfCancellationRequested();                       // shutdown: the lease brings the row back
            // the lease is gone, or about to go with the store unreachable: the row is another worker's now, so no verdict
            activity?.SetTag("tarol.verdict", "LeaseLost");
            activity?.SetStatus(ActivityStatusCode.Error, LeaseLostReason);
            LeaseLost(_log, row.Reaction, row.Id, row.Attempts);
            return new ReactionAttempt(row, Verdict.Retry, LeaseLostReason, false);
        }
        if (verdict == Verdict.Retry && row.Attempts >= _options.Policy.MaxAttempts)
            verdict = Verdict.Bury;

        activity?.SetTag("tarol.verdict", verdict.ToString());
        if (verdict != Verdict.Done)
            activity?.SetStatus(ActivityStatusCode.Error, reason);

        // the reaction has run: record its verdict even while shutting down, so a finished row is not redelivered
        var kept = verdict == Verdict.Done
            ? await _outbox.Complete(row, CancellationToken.None).ConfigureAwait(false)
            : await Record(row, verdict, versionConflict, reason ?? "").ConfigureAwait(false);
        var tags = new TagList
        {
            { "tarol.reaction", row.Reaction },
            { "tarol.outcome", verdict switch { Verdict.Done => "completed", Verdict.Retry => "retried", _ => "buried" } },
        };
        _runs.Add(1, tags);
        _duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        if (!kept)
            LeaseLost(_log, row.Reaction, row.Id, row.Attempts);
        else if (verdict == Verdict.Retry)
            Retrying(_log, row.Reaction, row.Id, row.Attempts, reason);
        else if (verdict == Verdict.Bury)
            Buried(_log, row.Reaction, row.Id, row.Attempts, reason);
        return new ReactionAttempt(row, verdict, reason is null ? Option.None : reason, kept);
    }

    /// <summary>
    /// Records a retry or a dead letter. The reason is the only part that came from outside, so when the outbox cannot store it
    /// the verdict is recorded with a fixed one: the row must neither end the batch nor run for ever. When that fails too the
    /// store is down, and the exception ends the batch: the rows behind it would lose their verdicts as well.
    /// </summary>
    private async Task<bool> Record(OutboxRow row, Verdict verdict, bool versionConflict, string reason)
    {
        try
        {
            return await Write(reason).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            VerdictFailed(_log, row.Reaction, row.Id, reason, e);
            return await Write($"The reason could not be stored ({e.GetType().Name}); the worker's log has it").ConfigureAwait(false);
        }

        Task<bool> Write(string why) => verdict == Verdict.Retry
            ? _outbox.Retry(row, _infrastructure.GetUtcNow() + _options.Policy.Backoff(row.Id, row.Attempts, versionConflict), why, CancellationToken.None)
            : _outbox.Bury(row, why, CancellationToken.None);
    }

    /// <summary>The <see cref="ReactionAttempt.Reason"/> of a run the heartbeat stopped.</summary>
    internal const string LeaseLostReason = "Outbox.LeaseLost: the lease was lost while the row ran; the run was cancelled";

    /// <summary>
    /// Extends the row's lease every lease/3 while it runs; on a lost lease it cancels the run. A failed extension (the store
    /// is briefly unreachable) is logged and tried again at the next beat; when the lease would run out by then (less than
    /// half an interval after it), the run is cancelled, so another worker that claims the expired row does not run it
    /// alongside this one (as the job worker). An extension that does not answer counts as failed when the lease ends.
    /// </summary>
    private async Task Beat(OutboxRow row, DateTimeOffset held, CancellationTokenSource lease)
    {
        var interval = _options.Lease / 3;
        try
        {
            while (true)
            {
                // most rows are done long before the first beat: end without an exception per row
                await Task.Delay(interval, _infrastructure, lease.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (lease.IsCancellationRequested)
                    return;
                try
                {
                    var now = _infrastructure.GetUtcNow();                              // read before the call: never later than the store's
                    // a store that does not answer must not hold the beat past the lease: the call ends when the lease does
                    var call = _outbox.Extend(row, _options.Lease, lease.Token);
                    _ = call.ContinueWith(static t => _ = t.Exception, CancellationToken.None,     // observed also when nobody waits for it any more
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    if (!await call.WaitAsync(held > now ? held - now : TimeSpan.Zero, _infrastructure, lease.Token).ConfigureAwait(false))
                    {
                        await lease.CancelAsync().ConfigureAwait(false);
                        return;
                    }
                    held = now + _options.Lease;
                }
                catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException)
                {
                    // the next beat needs time for its round trip before the lease ends: half an interval of margin
                    if (_infrastructure.GetUtcNow() + interval + interval / 2 < held)
                    {
                        HeartbeatFailed(_log, row.Reaction, row.Id, held, e);         // the lease still holds: try again
                        continue;
                    }
                    HeartbeatGaveUp(_log, row.Reaction, row.Id, held, e);
                    await lease.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the run ended, or the worker stops, during a beat
        }
    }

    private static string Describe(Violation violation) => violation switch
    {
        Error e => $"{e.Type} {e.Code}" + (e.Detail is null ? "" : ": " + e.Detail),
        Invalid i => "Invalid " + string.Join(", ", i.Errors.Select(static f => f.Field + " " + f.Code)),
        _ => violation.ToString(),
    };

    [LoggerMessage(EventId = 9001, Level = LogLevel.Warning, Message = "Reaction {Reaction} (row {RowId}) failed at attempt {Attempt} and will be retried: {Reason}")]
    private static partial void Retrying(ILogger logger, string reaction, long rowId, int attempt, string? reason);

    [LoggerMessage(EventId = 9002, Level = LogLevel.Error, Message = "Reaction {Reaction} (row {RowId}) was given up after attempt {Attempt} and is a dead letter: {Reason}")]
    private static partial void Buried(ILogger logger, string reaction, long rowId, int attempt, string? reason);

    [LoggerMessage(EventId = 9003, Level = LogLevel.Warning, Message = "Reaction {Reaction} (row {RowId}, attempt {Attempt}) lost its lease; another worker owns the row")]
    private static partial void LeaseLost(ILogger logger, string reaction, long rowId, int attempt);

    [LoggerMessage(EventId = 9012, Level = LogLevel.Warning, Message = "The batch outlived half its lease; {Count} of {Batch} rows were handed back unrun (lower ReactionOptions.Batch or raise Lease)")]
    private static partial void BatchOutlived(ILogger logger, int count, int batch);

    [LoggerMessage(EventId = 9013, Level = LogLevel.Warning, Message = "The heartbeat of reaction {Reaction} (row {RowId}) failed; its lease holds until {Held} and the next beat tries again")]
    private static partial void HeartbeatFailed(ILogger logger, string reaction, long rowId, DateTimeOffset held, Exception exception);

    [LoggerMessage(EventId = 9014, Level = LogLevel.Error, Message = "The heartbeat of reaction {Reaction} (row {RowId}) failed and its lease runs out at {Held}; the run is cancelled")]
    private static partial void HeartbeatGaveUp(ILogger logger, string reaction, long rowId, DateTimeOffset held, Exception exception);

    [LoggerMessage(EventId = 9015, Level = LogLevel.Error, Message = "The failure of reaction {Reaction} (row {RowId}) could not be recorded with its reason; it is recorded without: {Reason}")]
    private static partial void VerdictFailed(ILogger logger, string reaction, long rowId, string reason, Exception exception);

    [LoggerMessage(EventId = 9004, Level = LogLevel.Error, Message = "The reaction worker loop failed; it waits and claims again")]
    private static partial void LoopFailed(ILogger logger, Exception exception);
}
