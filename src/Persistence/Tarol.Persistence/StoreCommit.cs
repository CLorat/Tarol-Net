using Tarol.Kernel;
using Tarol.Primitives;
using Tarol.Results;

namespace Tarol.Persistence;

/// <summary>One commit as a part of it sees it (<see cref="IInMemoryCommitPart"/>, and <c>INpgsqlCommitPart</c> of Tarol.Persistence.Npgsql).</summary>
/// <param name="Stream">The stream the events are appended to.</param>
/// <param name="Aggregate">The aggregate's type.</param>
/// <param name="Context">The operation: who, for which tenant.</param>
/// <param name="Events">The commit's events, in order.</param>
public sealed record StoreCommit(StreamRef Stream, Type Aggregate, OperationContext Context, IReadOnlyList<StreamEvent> Events);

/// <summary>
/// What a package writes in the commit of the in-memory store: it happens with the events or not at all. Registered as a
/// singleton; <see cref="TarolBuilder.UseInMemoryStore"/> passes every registered part to the store.
/// </summary>
public interface IInMemoryCommitPart
{
    /// <summary>
    /// Joins a commit whose events are checked and will be stored, under the store's lock: it must not call the store. A refusal
    /// stores nothing of the commit; what parts before this one wrote is not taken back (the PostgreSQL store rolls it back).
    /// </summary>
    /// <param name="commit">The commit.</param>
    /// <returns><see langword="null"/>, or why the commit is refused.</returns>
    Violation? Join(StoreCommit commit);
}
