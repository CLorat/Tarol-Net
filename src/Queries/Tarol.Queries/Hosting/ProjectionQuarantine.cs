using System.Data.Common;
using System.Globalization;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.StronglyTypedId;

namespace Tarol.Queries;

/// <summary>
/// A stream one projection version cannot apply (<see cref="ProjectionHost.Quarantine"/>): its row stays as it was before
/// <see cref="From"/>, and none of its later events are applied until a retry applies all of them in order.
/// </summary>
/// <param name="Projection">The projection's name.</param>
/// <param name="Version">Its version: a new version starts without quarantined streams.</param>
/// <param name="Stream">The stream.</param>
/// <param name="From">The position of the first event that was not applied.</param>
/// <param name="EventId">That event's id.</param>
/// <param name="Attempts">How often it failed; 0 = not tried yet (a copy that must be read again).</param>
/// <param name="Error">Why it failed: the exception's type and SQL state, no values of the row (the log has the exception).</param>
/// <param name="At">When it failed last.</param>
public sealed record QuarantineEntry(string Projection, int Version, StreamRef Stream, GlobalPosition From, Guid EventId, int Attempts, string Error, DateTimeOffset At)
{
    /// <summary>Whether the projection's runner should try the stream again before its next batch.</summary>
    public bool RetryRequested { get; init; }

    /// <summary>The projection version's name in the dead letters: <c>systems v1</c>.</summary>
    public string Name => string.Create(CultureInfo.InvariantCulture, $"{Projection} v{Version}");
}

/// <summary>
/// Where the quarantined streams of the projections are kept (<see cref="ProjectionHost.Quarantine"/>): in memory
/// (<see cref="InMemoryProjectionQuarantine"/>) or in PostgreSQL (<c>NpgsqlProjectionQuarantine</c>). Both are also the dead
/// letters of kind <see cref="DeadLetterKinds.Projections"/>: list, re-drive and discard them there.
/// </summary>
public interface IProjectionQuarantine : IDeadLetterSource
{
    /// <summary>Every quarantined stream of a projection version; asked before every batch while there are any.</summary>
    /// <param name="projection">The projection.</param>
    /// <param name="version">Its version.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The streams.</returns>
    ValueTask<IReadOnlyList<QuarantineEntry>> Load(string projection, int version, CancellationToken cancellationToken);

    /// <summary>
    /// Records a stream, or the outcome of another attempt: one record per projection version and stream, which keeps its first
    /// <see cref="QuarantineEntry.From"/> and <see cref="QuarantineEntry.EventId"/>.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task.</returns>
    ValueTask Save(QuarantineEntry stream, CancellationToken cancellationToken);

    /// <summary>Forgets a stream whose events are applied (or gone).</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="transaction">The transaction that applied an SQL projection's events, so both commit together; <see langword="null"/> = its own.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><see langword="false"/> when there is no record: another runner released the stream.</returns>
    ValueTask<bool> Release(QuarantineEntry stream, DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>How many streams each projection's newest version has set aside (the signal <see cref="OperationsSignals.ProjectionsQuarantined"/>); discarded ones do not count.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The counts, tagged <c>tarol.projection</c>.</returns>
    Task<IReadOnlyList<SignalValue>> Count(CancellationToken cancellationToken);
}

/// <summary>Helpers over an <see cref="IProjectionQuarantine"/>.</summary>
public static class ProjectionQuarantineExtensions
{
    /// <summary>
    /// Asks the projection's runner to try those of <paramref name="streams"/> again that are quarantined (an erasure or a retention
    /// changed what they fold to).
    /// </summary>
    /// <param name="quarantine">The quarantine.</param>
    /// <param name="projection">The projection.</param>
    /// <param name="version">Its version.</param>
    /// <param name="streams">The streams.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The quarantined ones.</returns>
    public static async ValueTask<IReadOnlySet<StreamRef>> RequestRetry(this IProjectionQuarantine quarantine, string projection, int version, IEnumerable<StreamRef> streams,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(quarantine);
        ArgumentNullException.ThrowIfNull(streams);
        var found = new HashSet<StreamRef>();
        var quarantined = await quarantine.Load(projection, version, cancellationToken).ConfigureAwait(false);
        if (quarantined.Count == 0)
            return found;
        var wanted = streams.ToHashSet();
        foreach (var stream in quarantined.Where(q => wanted.Contains(q.Stream)))
        {
            await quarantine.Save(stream with { RetryRequested = true }, cancellationToken).ConfigureAwait(false);
            found.Add(stream.Stream);
        }
        return found;
    }
}

/// <summary>The quarantine of the in-memory read stores (tests, prototypes; lost on restart, as their rows are). Thread-safe.</summary>
public sealed class InMemoryProjectionQuarantine : IProjectionQuarantine
{
    private sealed record Row(long Id, QuarantineEntry Stream, bool Discarded);

    private readonly Lock _gate = new();
    private readonly Dictionary<(string, int, StreamRef), Row> _rows = [];
    private long _last;

    /// <inheritdoc />
    public Task<IReadOnlyList<SignalValue>> Count(CancellationToken cancellationToken)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<SignalValue>>([.. _rows.Values.Where(static r => Listed(r)).GroupBy(static r => r.Stream.Projection)
                .Select(static g => new SignalValue(g.Count(), "tarol.projection", g.Key))]);
    }

    private static bool Listed(Row row) => !row.Discarded && row.Stream.Attempts > 0;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<QuarantineEntry>> Load(string projection, int version, CancellationToken cancellationToken)
    {
        lock (_gate)
            return ValueTask.FromResult<IReadOnlyList<QuarantineEntry>>([.. _rows.Values.OrderBy(static r => r.Id).Select(static r => r.Stream)
                .Where(s => s.Projection == projection && s.Version == version)]);
    }

    /// <inheritdoc />
    public ValueTask Save(QuarantineEntry stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var key = (stream.Projection, stream.Version, stream.Stream);
        lock (_gate)
            _rows[key] = _rows.TryGetValue(key, out var old)
                ? old with { Stream = stream with { From = old.Stream.From, EventId = old.Stream.EventId } }
                : new Row(++_last, stream, false);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> Release(QuarantineEntry stream, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (_gate)
            return ValueTask.FromResult(_rows.Remove((stream.Projection, stream.Version, stream.Stream)));
    }

    /// <inheritdoc />
    string IDeadLetterSource.Kind => DeadLetterKinds.Projections;

    /// <inheritdoc />
    Task<DeadLetterPage> IDeadLetterSource.List(DeadLetterQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate)
        {
            DeadLetterItem[] items = [.. _rows.Values.Where(r => Listed(r) && r.Id > query.After
                    && (query.Name is null || r.Stream.Name == query.Name)
                    && (!query.Tenant.TryGetValue(out Id<ITenant> tenant) || r.Stream.Stream.Tenant == tenant.Value))
                .OrderBy(static r => r.Id).Take(query.Limit).Select(static r => Item(r.Id, r.Stream))];
            return Task.FromResult(new DeadLetterPage(items, items.Length == query.Limit ? items[^1].Id : null));
        }
    }

    private static DeadLetterItem Item(long id, QuarantineEntry s)
        => new(id, DeadLetterKinds.Projections, s.Name, s.Stream.Tenant == Guid.Empty ? Option.None : (Id<ITenant>)s.Stream.Tenant,
            $"{s.Stream.StreamType}/{s.Stream.Id}/{s.EventId}", s.Attempts, s.Error, s.At);

    /// <inheritdoc />
    Task<bool> IDeadLetterSource.Redrive(long id, string actor, CancellationToken cancellationToken)
        => Task.FromResult(Change(id, static r => r with { Stream = r.Stream with { RetryRequested = true }, Discarded = false }));

    /// <inheritdoc />
    Task<bool> IDeadLetterSource.Discard(long id, string actor, CancellationToken cancellationToken)
        => Task.FromResult(Change(id, static r => r with { Discarded = true }));

    private bool Change(long id, Func<Row, Row> change)
    {
        lock (_gate)
        {
            foreach (var (key, row) in _rows)
            {
                if (row.Id != id)
                    continue;
                var next = change(row);
                if (next == row)
                    return false;                                                      // discarded or requested already
                _rows[key] = next;
                return true;
            }
            return false;
        }
    }
}
