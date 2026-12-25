using Tarol.Persistence;

namespace Tarol.Queries;

/// <summary>
/// The stored versions of a projection that this process does not run: superseded ones nobody dropped yet, and one that another
/// process builds or still serves. Their rows hold personal data too, so an erasure and a retention remove what was derived from
/// their streams there (<see cref="ProjectionEraser{TRow}"/>). <c>UseNpgsqlReadModels</c> registers it; the in-memory store keeps one version.
/// </summary>
/// <remarks>
/// Rows are deleted, not re-folded: the code of the other version is not here. Its runner, if there is one, is asked through the
/// quarantine (<see cref="IProjectionQuarantine"/>) to build them again, which it does within a minute.
/// </remarks>
public interface IReadModelVersions
{
    /// <summary>Removes the rows of <paramref name="streams"/>, and the rows that name one of them in any id column, from the other versions.</summary>
    /// <param name="projection">The projection's name.</param>
    /// <param name="hosted">The versions this process hosts; they are left alone.</param>
    /// <param name="streamType">The stream type of the projection's rows.</param>
    /// <param name="streams">The streams (of any type).</param>
    /// <param name="gathered">
    /// Columns that hold values of rows the row does not name: a <c>[Collect]</c>, <c>[Max]</c> or <c>[Min]</c>, of any type, a copy of a copy,
    /// after a retention also a <c>[Count]</c>. Nothing says whose, so every row of the tenant that has a value in one of them is removed too.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The other stored versions and how many rows each lost.</returns>
    /// <exception cref="InvalidOperationException">A stored version cannot be cleared; the message says what to do.</exception>
    ValueTask<IReadOnlyList<(int Version, int Rows)>> RemoveStreams(string projection, IReadOnlyCollection<int> hosted, string streamType, IReadOnlyCollection<StreamRef> streams,
        IReadOnlyCollection<string> gathered, CancellationToken cancellationToken);

    /// <summary>Removes a tenant's rows from the other versions.</summary>
    /// <param name="projection">The projection's name.</param>
    /// <param name="hosted">The versions this process hosts; they are left alone.</param>
    /// <param name="streamType">The stream type of the projection's rows.</param>
    /// <param name="tenant">The tenant.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The other stored versions and how many rows each lost.</returns>
    /// <exception cref="InvalidOperationException">A stored version cannot be cleared; the message says what to do.</exception>
    ValueTask<IReadOnlyList<(int Version, int Rows)>> RemoveTenant(string projection, IReadOnlyCollection<int> hosted, string streamType, Guid tenant, CancellationToken cancellationToken);
}
