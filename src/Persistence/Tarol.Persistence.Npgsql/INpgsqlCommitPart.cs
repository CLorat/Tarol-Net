using Npgsql;
using Tarol.Results;

namespace Tarol.Persistence.Npgsql;

/// <summary>
/// What a package writes in the transaction of an append: it commits with the events or not at all. Registered as a singleton;
/// <c>UseNpgsqlStore</c> passes every registered part to the store.
/// </summary>
public interface INpgsqlCommitPart
{
    /// <summary>
    /// Joins a commit after its events are written and before the transaction commits. The stream's row is locked, so a part
    /// does little, locks its own rows in one order, and doesn't call the store.
    /// </summary>
    /// <param name="commit">The commit.</param>
    /// <param name="transaction">The append's open transaction; the part neither commits nor rolls it back.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns><see langword="null"/>, or why the commit is refused: everything is rolled back.</returns>
    ValueTask<Violation?> Join(StoreCommit commit, NpgsqlTransaction transaction, CancellationToken cancellationToken);
}
