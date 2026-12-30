using Tarol.Primitives;

namespace Tarol.Persistence;

/// <summary>
/// The global, ordered feed of every committed event, for projections and catch-up readers (docs/architecture/persistence.md §9).
/// A reader stores the <see cref="PositionedEvent.Position"/> of the last event it handled and continues after it; the
/// feed never returns an event behind a position it already returned.
/// <code>
/// await foreach (var e in feed.ReadAll(checkpoint, 500, ct)) { Project(e.Event); checkpoint = e.Position; }
/// </code>
/// </summary>
public interface IEventFeed
{
    /// <summary>Reads up to <paramref name="limit"/> events after <paramref name="after"/>, in commit order, across tenants.</summary>
    /// <param name="after">The last position handled; <see cref="GlobalPosition.Start"/> for the beginning.</param>
    /// <param name="limit">The maximum number of events.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The events.</returns>
    IAsyncEnumerable<PositionedEvent> ReadAll(GlobalPosition after, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Reads like <see cref="ReadAll(GlobalPosition, int, CancellationToken)"/>, but an event whose stored data cannot be decoded
    /// (a <see cref="System.Text.Json.JsonException"/> or <see cref="System.Security.Cryptography.CryptographicException"/>) is
    /// added to <paramref name="unreadable"/> instead of failing the whole page: one broken event must not stop a reader of every
    /// tenant's events. A missing master key (<see cref="MasterKeyException"/>) still fails the page. The reader decides what happens to it; it counts towards <paramref name="limit"/>. The default (a feed of
    /// your own) reports none and fails as before.
    /// </summary>
    /// <param name="after">The last position handled; <see cref="GlobalPosition.Start"/> for the beginning.</param>
    /// <param name="limit">The maximum number of events, the unreadable ones included.</param>
    /// <param name="unreadable">Receives the unreadable events of the page, in feed order; complete once the events are read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The readable events.</returns>
    IAsyncEnumerable<PositionedEvent> ReadAll(GlobalPosition after, int limit, ICollection<UnreadableEvent> unreadable, CancellationToken cancellationToken)
        => ReadAll(after, limit, cancellationToken);

    /// <summary>
    /// The position of the newest committed event, also of one that <see cref="ReadAll(GlobalPosition, int, CancellationToken)"/>
    /// still leaves out because an older transaction is open: a reader behind it that reads nothing has not seen everything yet.
    /// The default (a feed of your own that leaves nothing out) says <see cref="GlobalPosition.Start"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The position; <see cref="GlobalPosition.Start"/> without events.</returns>
    ValueTask<GlobalPosition> Head(CancellationToken cancellationToken) => ValueTask.FromResult(GlobalPosition.Start);
}

/// <summary>An event of the <see cref="IEventFeed"/> whose stored data cannot be decoded.</summary>
/// <param name="Position">Its position.</param>
/// <param name="Stream">Its stream.</param>
/// <param name="EventId">The event's id.</param>
/// <param name="Error">Why it cannot be decoded.</param>
public sealed record UnreadableEvent(GlobalPosition Position, StreamRef Stream, Guid EventId, Exception Error)
{
    /// <summary>Whether <paramref name="error"/> is about the event's stored data (not about its type, the code, the master key or the key store's reach).</summary>
    internal static bool Is(Exception error) => error is System.Text.Json.JsonException or (System.Security.Cryptography.CryptographicException and not MasterKeyException);
}

/// <summary>
/// A position in the <see cref="IEventFeed"/>, totally ordered by (<see cref="Transaction"/>, <see cref="Position"/>).
/// A plain sequence is not enough: positions are taken before commit, so a later commit can hold an earlier one.
/// </summary>
/// <param name="Transaction">The commit (PostgreSQL: the transaction id).</param>
/// <param name="Position">The event's sequence number.</param>
public readonly record struct GlobalPosition(ulong Transaction, long Position) : IComparable<GlobalPosition>
{
    /// <summary>Before the first event.</summary>
    public static GlobalPosition Start => default;

    /// <inheritdoc />
    public int CompareTo(GlobalPosition other)
    {
        var byTransaction = Transaction.CompareTo(other.Transaction);
        return byTransaction != 0 ? byTransaction : Position.CompareTo(other.Position);
    }

    /// <summary>Whether <paramref name="left"/> comes before <paramref name="right"/>.</summary>
    /// <param name="left">A position.</param>
    /// <param name="right">A position.</param>
    /// <returns>The comparison.</returns>
    public static bool operator <(GlobalPosition left, GlobalPosition right) => left.CompareTo(right) < 0;

    /// <summary>Whether <paramref name="left"/> comes after <paramref name="right"/>.</summary>
    /// <param name="left">A position.</param>
    /// <param name="right">A position.</param>
    /// <returns>The comparison.</returns>
    public static bool operator >(GlobalPosition left, GlobalPosition right) => left.CompareTo(right) > 0;

    /// <summary>Whether <paramref name="left"/> is not after <paramref name="right"/>.</summary>
    /// <param name="left">A position.</param>
    /// <param name="right">A position.</param>
    /// <returns>The comparison.</returns>
    public static bool operator <=(GlobalPosition left, GlobalPosition right) => left.CompareTo(right) <= 0;

    /// <summary>Whether <paramref name="left"/> is not before <paramref name="right"/>.</summary>
    /// <param name="left">A position.</param>
    /// <param name="right">A position.</param>
    /// <returns>The comparison.</returns>
    public static bool operator >=(GlobalPosition left, GlobalPosition right) => left.CompareTo(right) >= 0;
}

/// <summary>An event from the <see cref="IEventFeed"/>.</summary>
/// <param name="Position">Its position; store it as the reader's checkpoint.</param>
/// <param name="StreamType">The stream type of its aggregate.</param>
/// <param name="Event">The event with its commit facts.</param>
public sealed record PositionedEvent(GlobalPosition Position, string StreamType, RecordedEvent Event);
