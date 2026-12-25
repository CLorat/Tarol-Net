using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.StronglyTypedId;

namespace Tarol.Queries;

// One stream whose data cannot be applied must not stop the projection for everyone (docs/migration/queries.md §31).
public abstract partial class ProjectionHost
{
    /// <summary>
    /// How many streams in a row are set aside on the word of an earlier success (docs/migration/queries.md §31.2); the next one
    /// waits until a stream further on in the feed is applied, so an error that hits every stream stops the projection.
    /// </summary>
    internal const int QuarantineStreak = 10;

    /// <summary>How often a quarantined stream is tried again by itself, once per batch in which it got new events.</summary>
    internal const int AutomaticAttempts = 10;

    /// <summary>How many streams that another process set aside one batch tries again.</summary>
    internal const int RetriesPerBatch = 100;

    /// <summary>How often a runner without quarantined streams looks for requests of other processes.</summary>
    internal static readonly TimeSpan QuarantineRecheck = TimeSpan.FromMinutes(1);

    /// <summary>How many streams of the feed one attempt tries in the search for one that can be applied.</summary>
    internal const int ProbeStreams = 100;

    private readonly Dictionary<StreamRef, QuarantineEntry> _quarantined = [];
    private readonly HashSet<StreamRef> _healthy = [];                                 // streams applied lately, at most QuarantineStreak + 1
    private readonly HashSet<StreamRef> _probed = [];                                  // streams that failed in the running search
    private readonly HashSet<StreamRef> _skipped = [];                                 // quarantined streams with new events in this batch
    private readonly HashSet<StreamRef> _tried = [];                                   // quarantined streams this process could not apply
    private bool _untried;                                                             // a batch left some of the others for the next one
    private int _streak;
    private GlobalPosition _provenBefore;
    private GlobalPosition _probeFor;                                                  // the event the running search is for, and how far it read
    private GlobalPosition? _probeAfter;
    private bool _recheck;
    private long _quarantineRead;

    /// <summary>
    /// Where streams go whose data cannot be applied; <see langword="null"/> (a host created directly) = the whole projection waits
    /// for each of them. <see cref="ProjectionsBuilder"/> and <c>AddSearch</c> set the one in DI. It needs a feed that also reads
    /// single streams (<see cref="IDataProtectionStore"/>, as both Tarol stores do).
    /// </summary>
    /// <remarks>
    /// When a batch fails with a data error (<see cref="ProjectionDataException"/>, a JSON or cryptographic error, SQLSTATE classes
    /// 22 and 54, 23502, 23514), the host splits it until one event fails alone, records that event's stream, logs 12005 and goes
    /// on; later events of the stream are not applied. Every other failure is retried as before. A stream is only set aside while
    /// other streams can be applied: an error that hits all of them stops the projection. A host derived outside this package
    /// must accept a <see cref="Write"/> whose <c>from</c> equals <c>through</c> and that repeats events.
    /// </remarks>
    public IProjectionQuarantine? Quarantine { get; init; }

    /// <summary>How many streams of this version are quarantined, as far as this process knows (the runner).</summary>
    public int QuarantinedStreams => _quarantined.Count;

    /// <summary>The other hosts of the process: those that copy from this one read a released row again.</summary>
    internal Func<IEnumerable<ProjectionHost>>? Siblings { get; init; }

    private bool Isolates => Quarantine is not null && _feed is IDataProtectionStore;

    /// <summary>
    /// Whether the projection applies events of a stream type. An undecodable event of another type is passed over, and streams of
    /// other types say nothing about whether the projection works. Default: every type.
    /// </summary>
    /// <param name="streamType">The stream type.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    protected virtual bool Reads(string streamType) => true;

    /// <summary>Whether <see cref="Write"/> skips events it applied before, so a retry may start at the stream's first event.</summary>
    private protected virtual bool SkipsApplied => false;

    /// <summary>Whether its rows hold values of that projection's rows (chains included).</summary>
    private protected virtual bool CopiesFrom(string projection, int version) => false;

    /// <summary>Tries events ahead of the checkpoint, which stays: whether they can be applied, and how many rows they change.</summary>
    private protected virtual ValueTask<(bool Written, int Rows)> Probe(IReadOnlyList<PositionedEvent> events, ProjectionCheckpoint at, CancellationToken cancellationToken)
        => Write(events, at.Position, at.Position, at.State, cancellationToken);

    /// <summary>Applies the missed events of a quarantined stream at the checkpoint, which stays, and releases the stream.</summary>
    private protected virtual async ValueTask<(bool Written, int Rows)> Replay(QuarantineEntry stream, IReadOnlyList<PositionedEvent> events, ProjectionCheckpoint at,
        CancellationToken cancellationToken)
    {
        var result = await Write(events, at.Position, at.Position, at.State, cancellationToken).ConfigureAwait(false);
        if (!result.Written)
            return result;
        await RefreshCopies(stream, cancellationToken).ConfigureAwait(false);
        _ = await Quarantine!.Release(stream, null, cancellationToken).ConfigureAwait(false);   // this write repeats: a second runner's changes nothing
        return result;
    }

    private readonly record struct Item(GlobalPosition Position, StreamRef Stream, Guid EventId, PositionedEvent? Event, Exception? Error);

    private static StreamRef StreamOf(PositionedEvent e)
        => new(e.Event.Context.Tenant.TryGetValue(out Id<ITenant> tenant) ? tenant.Value : Guid.Empty, e.StreamType, e.Event.StreamId);

    private async ValueTask LoadQuarantine(CancellationToken cancellationToken)
    {
        _quarantined.Clear();
        _quarantineRead = _time.GetTimestamp();
        foreach (var stream in await Quarantine!.Load(Name, Version, cancellationToken).ConfigureAwait(false))
            _quarantined[stream.Stream] = stream;
        _tried.IntersectWith(_quarantined.Keys);
    }

    /// <summary>Writes a batch without its quarantined streams; a data error is narrowed down to its stream.</summary>
    private async ValueTask<bool> WriteIsolated(List<PositionedEvent> events, List<UnreadableEvent> unreadable, GlobalPosition to, ProjectionState state,
        CancellationToken cancellationToken)
    {
        _skipped.Clear();
        List<PositionedEvent> pending = _quarantined.Count == 0 ? events : [.. events.Where(e => !Skips(StreamOf(e), e.Position))];
        var error = unreadable.FirstOrDefault(u => Reads(u.Stream.StreamType) && !Skips(u.Stream, u.Position))?.Error;
        if (error is null)
        {
            try
            {
                if (!await Commit(pending, to, state, cancellationToken).ConfigureAwait(false))
                    return false;
            }
            catch (Exception e) when (pending.Count > 0 && ProjectionDataErrors.IsData(e))
            {
                error = e;
            }
        }
        if (error is not null)
        {
            Item[] items = [.. events.Select(static e => new Item(e.Position, StreamOf(e), e.Event.EventId, e, null))
                .Concat(unreadable.Where(u => Reads(u.Stream.StreamType)).Select(static u => new Item(u.Position, u.Stream, u.EventId, null, u.Error)))
                .OrderBy(static i => i.Position)];
            if (!await Narrow(items, error, cancellationToken).ConfigureAwait(false))
                return false;
            if ((Position != to || State != state) && !await Commit([], to, state, cancellationToken).ConfigureAwait(false))
                return false;
        }
        if (_skipped.Count > 0 && !await StillQuarantined(events, cancellationToken).ConfigureAwait(false))
            return false;
        // a stream that moved on may have become applicable (the text was shortened): try it whole, a few times by itself
        foreach (var stream in _skipped)
            if (_quarantined.TryGetValue(stream, out var entry) && entry.Attempts < AutomaticAttempts && !await Retry(entry, cancellationToken).ConfigureAwait(false))
                return false;
        return true;
    }

    /// <summary>
    /// Without <see cref="IProjectionGate"/> another runner may release a stream while this one passes over its events: what was
    /// passed over is recorded again, so nothing is lost.
    /// </summary>
    private async ValueTask<bool> StillQuarantined(List<PositionedEvent> events, CancellationToken cancellationToken)
    {
        var stored = (await Quarantine!.Load(Name, Version, cancellationToken).ConfigureAwait(false)).Select(static q => q.Stream).ToHashSet();
        var all = true;
        foreach (var stream in _skipped)
        {
            if (!_quarantined.TryGetValue(stream, out var entry) || stored.Contains(stream) || events.Find(e => e.Position > entry.From && StreamOf(e) == stream) is not { } passed)
                continue;
            await Quarantine.Save(entry with { From = passed.Position, EventId = passed.Event.EventId, RetryRequested = true }, cancellationToken).ConfigureAwait(false);
            all = false;
        }
        return all;
    }

    private bool Skips(StreamRef stream, GlobalPosition position)
    {
        if (!_quarantined.TryGetValue(stream, out var entry) || position < entry.From)
            return false;
        if (position > entry.From)
            _skipped.Add(stream);
        return true;
    }

    /// <summary>
    /// Writes items that fail together, half by half: what works is written with its checkpoint, so each event is applied exactly
    /// once, until one event fails alone. <paramref name="known"/> is the error they failed with.
    /// </summary>
    private async ValueTask<bool> Narrow(ReadOnlyMemory<Item> items, Exception? known, CancellationToken cancellationToken)
    {
        var pending = new List<Item>(items.Length);
        foreach (var item in items.ToArray())
            if (!Skips(item.Stream, item.Position))
                pending.Add(item);
        if (pending.Count == 0)
            return true;                                                               // the next write moves the checkpoint past them
        var error = known ?? pending.Find(static i => i.Error is not null).Error;
        if (error is null)
        {
            try
            {
                return await Commit([.. pending.Select(static i => i.Event!)], items.Span[^1].Position, State, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (ProjectionDataErrors.IsData(e))
            {
                error = e;
            }
        }
        if (pending.Count == 1)
            return await SetAside(pending[0], pending[0].Error ?? error, cancellationToken).ConfigureAwait(false);
        var half = items.Length / 2;
        return await Narrow(items[..half], null, cancellationToken).ConfigureAwait(false)
            && await Narrow(items[half..], null, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> SetAside(Item item, Exception error, CancellationToken cancellationToken)
    {
        var others = await OthersWork(item, cancellationToken).ConfigureAwait(false);
        var at = Position;
        if ((await LoadCheckpoint(cancellationToken).ConfigureAwait(false)).Position != at)
        {
            Conflict(at);                                                              // the word of a runner that lost its place does not count, whatever it is
            return false;
        }
        if (!others)
            ExceptionDispatchInfo.Throw(error);                                        // nothing else works either: the loop retries, as for every other error
        var entry = new QuarantineEntry(Name, Version, item.Stream, item.Position, item.EventId, 1, ProjectionDataErrors.Describe(error), _time.GetUtcNow());
        await Quarantine!.Save(entry, cancellationToken).ConfigureAwait(false);        // before the checkpoint passes the event: a crash in between loses nothing
        _quarantined[item.Stream] = entry;
        _tried.Add(item.Stream);
        _healthy.Remove(item.Stream);
        _streak++;
        Count("quarantined");
        Quarantined(_log, error, Name, Version, item.Stream.StreamType, item.Stream.Id, item.Stream.Tenant, item.EventId, item.Position.Transaction, item.Position.Position);
        return true;
    }

    // rows were written for these events: their streams can be applied
    private void Applied(IReadOnlyList<PositionedEvent> events)
    {
        if (!Isolates)
            return;
        if (_streak > 0)
            _healthy.Clear();
        _streak = 0;
        foreach (var e in events)
        {
            if (_healthy.Count > QuarantineStreak)
                break;
            if (Reads(e.StreamType))
                _healthy.Add(StreamOf(e));
        }
    }

    /// <summary>
    /// Whether streams other than the failing one can be applied. Few failures in a row are believed after a success; more must be
    /// proved by a stream further on in the feed. So one tenant's streams, however many, never stop the others, while an error that
    /// hits every stream (wrong code) sets nothing more aside.
    /// </summary>
    private async ValueTask<bool> OthersWork(Item failing, CancellationToken cancellationToken)
    {
        if (failing.Position < _provenBefore || (_streak < QuarantineStreak && _healthy.Any(s => s != failing.Stream)))
            return true;
        var at = _checkpoint;
        var cap = (await Cap(cancellationToken).ConfigureAwait(false))?.Position;
        if (_probeAfter is null || _probeFor != failing.Position)
        {
            _probed.Clear();
            (_probeFor, _probeAfter) = (failing.Position, failing.Position);
        }
        _probed.Add(failing.Stream);
        var events = new List<PositionedEvent>();
        var unreadable = new List<UnreadableEvent>();
        _ = await Read(_probeAfter.Value, cap, events, unreadable, cancellationToken).ConfigureAwait(false);
        _probed.UnionWith(unreadable.Select(static u => u.Stream));
        var tried = 0;
        foreach (var stream in events.Where(e => Reads(e.StreamType)).GroupBy(StreamOf))
        {
            if (_quarantined.ContainsKey(stream.Key))
                _probed.Add(stream.Key);                                               // it may be released before the search ends: these events come first
            if (_probed.Contains(stream.Key))
                continue;
            if (++tried > ProbeStreams)
                break;
            try
            {
                var (written, rows) = await Probe([.. stream], at, cancellationToken).ConfigureAwait(false);
                if (!written)
                    return false;
                if (rows == 0)
                {
                    _probed.Add(stream.Key);
                    continue;
                }
                Applied([.. stream]);
                if (Observers.Count > 0)
                    Tell([.. stream], rows, at.Position, at.State);
                _provenBefore = stream.First().Position;
                _probeAfter = null;
                return true;
            }
            catch (Exception e) when (ProjectionDataErrors.IsData(e))
            {
                _probed.Add(stream.Key);                                               // its later events must not be tried without this one
            }
        }
        // the next attempt goes on in this page or behind it; at the head of the feed the search starts again
        if (tried <= ProbeStreams)
            _probeAfter = events.Count > 0 || unreadable.Count > 0 ? Last(events, unreadable) : null;
        return false;
    }

    private static GlobalPosition Last(List<PositionedEvent> events, List<UnreadableEvent> unreadable)
    {
        var last = events.Count > 0 ? events[^1].Position : GlobalPosition.Start;
        return unreadable.Count > 0 && unreadable[^1].Position > last ? unreadable[^1].Position : last;
    }

    /// <summary>
    /// Tries the streams an operator, an erasure or a released projection asked for, and once those that another process set aside
    /// (this one may have the fix); false when another runner moved the checkpoint.
    /// </summary>
    private async ValueTask<bool> RetryRequested(CancellationToken cancellationToken)
    {
        _untried = false;                                                              // also when none is left: the loop must wait then
        if (_quarantined.Count == 0 && !Volatile.Read(ref _recheck) && _time.GetElapsedTime(_quarantineRead) < QuarantineRecheck)
            return true;
        Volatile.Write(ref _recheck, false);
        await LoadQuarantine(cancellationToken).ConfigureAwait(false);                 // another runner may have released one
        foreach (var entry in _quarantined.Values.Where(static q => q.RetryRequested).ToArray())
        {
            if (!await Retry(entry, cancellationToken).ConfigureAwait(false))
                return false;
        }
        StreamRef[] untried = [.. _quarantined.Values.Where(q => !q.RetryRequested && !_tried.Contains(q.Stream) && q.From <= _checkpoint.Position).Select(static q => q.Stream)];
        foreach (var stream in untried.Take(RetriesPerBatch))
        {
            if (!await Retry(_quarantined[stream], cancellationToken, counted: false).ConfigureAwait(false))
                return false;
            _untried |= untried.Length > RetriesPerBatch && (_tried.Contains(stream) || !_quarantined.ContainsKey(stream));
        }
        return true;
    }

    /// <summary>
    /// Applies all missed events of a quarantined stream, in order, and releases it. Whatever fails here fails for this stream only
    /// and never stops the projection. A failure that is not <paramref name="counted"/> changes nothing in the record.
    /// </summary>
    private async ValueTask<bool> Retry(QuarantineEntry entry, CancellationToken cancellationToken, bool counted = true)
    {
        var at = _checkpoint;
        if (entry.From > at.Position)
            return true;                                                               // the feed still brings the event; another runner may just have passed it
        try
        {
            var events = await ((IDataProtectionStore)_feed).ReadStream(entry.Stream, cancellationToken).ConfigureAwait(false);
            List<PositionedEvent> missed = [.. events.Where(e => e.Position <= at.Position && (SkipsApplied || e.Position >= entry.From))];
            var rows = 0;
            if (missed.Count == 0)                                                     // the stream was deleted
                _ = await Quarantine!.Release(entry, null, cancellationToken).ConfigureAwait(false);
            else
            {
                (var written, rows) = await Replay(entry, missed, at, cancellationToken).ConfigureAwait(false);
                if (!written)
                {
                    Conflict(at.Position);
                    return false;
                }
            }
            _quarantined.Remove(entry.Stream);
            Count("released");
            Released(_log, Name, Version, entry.Stream.StreamType, entry.Stream.Id, entry.Stream.Tenant, missed.Count);
            if (Observers.Count > 0 && missed.Count > 0)
                Tell(missed, rows, at.Position, at.State);
        }
        catch (Exception e) when (e is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            // the database is away: try again; the save fails too then, and the loop backs off
            var transient = ProjectionDataErrors.IsTransient(e);
            var next = !counted ? entry : transient
                ? entry with { RetryRequested = true }
                : entry with { RetryRequested = false, Attempts = entry.Attempts + 1, Error = ProjectionDataErrors.Describe(e), At = _time.GetUtcNow() };
            if (counted)
                await Quarantine!.Save(next, cancellationToken).ConfigureAwait(false);
            _quarantined[entry.Stream] = next;
            if (!transient)
                _tried.Add(entry.Stream);
            Count("failed");
            RetryFailed(_log, e, Name, Version, entry.Stream.StreamType, entry.Stream.Id, entry.Stream.Tenant, next.Attempts);
        }
        return true;
    }

    /// <summary>
    /// A released row changed without a feed event: the projections that copy from this one read the stream's copies again, each
    /// in its own runner (another process sees the request when its runner loads the quarantine).
    /// </summary>
    private protected async ValueTask RefreshCopies(QuarantineEntry released, CancellationToken cancellationToken)
    {
        foreach (var host in Siblings?.Invoke() ?? [])
        {
            if (host.Quarantine is not { } quarantine || !host.CopiesFrom(Name, Version))
                continue;
            if ((await quarantine.RequestRetry(host.Name, host.Version, [released.Stream], cancellationToken).ConfigureAwait(false)).Count == 0)
            {
                var copies = new QuarantineEntry(host.Name, host.Version, released.Stream, released.From, released.EventId, 0, "copies " + released.Name, _time.GetUtcNow());
                await quarantine.Save(copies with { RetryRequested = true }, cancellationToken).ConfigureAwait(false);
            }
            Volatile.Write(ref host._recheck, true);
        }
    }

    private void Count(string outcome) => _quarantines.Add(1, new TagList { { "tarol.projection", Name }, { "tarol.outcome", outcome } });

    [LoggerMessage(EventId = 12005, Level = LogLevel.Error, Message = "Projection {Projection} v{Version}: {StreamType} {Stream} of tenant {Tenant} cannot be applied from event {Event} ({Transaction}.{Position}); "
        + "the stream is quarantined and its row stays as it was, the projection goes on")]
    private static partial void Quarantined(ILogger logger, Exception exception, string projection, int version, string streamType, Guid stream, Guid tenant, Guid @event, ulong transaction, long position);

    [LoggerMessage(EventId = 12006, Level = LogLevel.Information, Message = "Projection {Projection} v{Version}: {StreamType} {Stream} of tenant {Tenant} is released from quarantine, {Events} events read again")]
    private static partial void Released(ILogger logger, string projection, int version, string streamType, Guid stream, Guid tenant, int events);

    [LoggerMessage(EventId = 12007, Level = LogLevel.Warning, Message = "Projection {Projection} v{Version}: {StreamType} {Stream} of tenant {Tenant} stays in quarantine after {Attempts} attempts")]
    private static partial void RetryFailed(ILogger logger, Exception exception, string projection, int version, string streamType, Guid stream, Guid tenant, int attempts);
}
