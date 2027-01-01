using Tarol.Persistence;
using Tarol.Primitives;

namespace Tarol.Files;

/// <summary>What one <see cref="FilesServiceCollectionExtensions.KeepFiles"/> says.</summary>
internal sealed record FileKeeper(Func<StoreCommit, StreamEvent, IEnumerable<KeptFiles>> Files);

/// <summary>
/// Everything the application's modules say their events keep (<see cref="FilesServiceCollectionExtensions.KeepFiles"/>), for a storage
/// provider: it asks at every commit. In the container once one of them says so.
/// </summary>
public sealed class FileKeepers
{
    private readonly FileKeeper[] _keepers;

    internal FileKeepers(IEnumerable<FileKeeper> keepers) => _keepers = [.. keepers];

    /// <summary>The files a commit keeps: one entry per scope, each id once.</summary>
    /// <param name="commit">The commit.</param>
    /// <returns>The files by scope; empty for a commit that keeps none.</returns>
    /// <exception cref="ArgumentException">A scope the application named is empty, too long or holds a NUL.</exception>
    public IReadOnlyList<(string Scope, IReadOnlyList<Guid> Ids)> Kept(StoreCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        SortedDictionary<string, SortedSet<Guid>>? scopes = null;
        foreach (var change in commit.Events)
        {
            foreach (var keeper in _keepers)
            {
                foreach (var kept in keeper.Files(commit, change))
                {
                    foreach (var id in kept.Files)
                    {
                        ScopedFileStore.CheckScope(kept.Scope);
                        scopes ??= new SortedDictionary<string, SortedSet<Guid>>(StringComparer.Ordinal);
                        if (!scopes.TryGetValue(kept.Scope, out var ids))
                            scopes[kept.Scope] = ids = [];
                        ids.Add(id.Value);
                    }
                }
            }
        }

        return scopes is null ? [] : [.. scopes.Select(static s => (s.Key, (IReadOnlyList<Guid>)[.. s.Value]))];
    }
}
