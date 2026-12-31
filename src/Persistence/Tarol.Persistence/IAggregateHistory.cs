using Tarol.Kernel;
using Tarol.Options;
using Tarol.Primitives;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence;

/// <summary>
/// Loads an aggregate as it was right after one of its events, scoped to the tenant of the <see cref="OperationContext"/>.
/// A publication that maps an event together with its aggregate's state (<c>[Publishes&lt;T&gt;]</c> taking the aggregate,
/// docs/architecture/messaging.md §4) reads through it, so a retried row maps the same state as the first attempt even when
/// later commits have changed the aggregate since.
/// </summary>
/// <remarks>
/// Both stores implement it. When the version asked is the stream's current version the stored state is returned,
/// as <see cref="IAggregateReader.Load{T}(Id{T}, OperationContext, CancellationToken)"/> does; otherwise the history up to that version is replayed.
/// </remarks>
public interface IAggregateHistory
{
    /// <summary>Loads the aggregate with <paramref name="id"/> as it was right after its event at <paramref name="version"/>.</summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <param name="id">The stream id.</param>
    /// <param name="version">The stream version of the event, 1 or more.</param>
    /// <param name="context">The operation; its tenant scopes the read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// The aggregate with no uncommitted changes and <see cref="AggregateRoot{TSelf}.Version"/> = <paramref name="version"/>, or
    /// <c>None</c> when the stream does not exist in this tenant or has not reached that version.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version"/> is less than 1.</exception>
    ValueTask<Option<T>> LoadAt<T>(Id<T> id, long version, OperationContext context, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>;
}
