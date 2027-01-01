using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.StronglyTypedId;

namespace Tarol.Files;

/// <summary>Which events keep files with a scope, and when the others are deleted (<see cref="FilesTarolBuilderExtensions.AddScopedFiles"/>).</summary>
public sealed class ScopedFileOptions
{
    private readonly List<Func<StoreCommit, StreamEvent, IEnumerable<KeptFiles>>> _keepers = [];

    /// <summary>After which time an upload no event has kept is deleted (default 7 days), on the application's clock. Longer than a draft lives.</summary>
    public TimeSpan Expiry { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How often expired uploads are looked for (default every hour; the first time when the host starts).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The most files one statement deletes (default 1000); a run repeats until fewer are deleted.</summary>
    public int Batch { get; set; } = 1000;

    /// <summary>
    /// Files <typeparamref name="TEvent"/> names are kept from its commit on, in the same transaction: afterwards everybody the application
    /// lets into the scope reads and uses them, and time never deletes them. The commit is refused
    /// (<see cref="FileErrors.NotUsable"/>, 409) when one of them isn't there, is of another scope, or is somebody else's upload that was never kept.
    /// </summary>
    /// <typeparam name="TAggregate">The aggregate that raises the event.</typeparam>
    /// <typeparam name="TEvent">The event, of the aggregate or of an entity in it.</typeparam>
    /// <param name="files">The files of an event, by scope; every one it names, also those kept before. It runs inside the commit: no I/O.</param>
    /// <returns>These options.</returns>
    public ScopedFileOptions KeepOn<TAggregate, TEvent>(Func<Id<TAggregate>, TEvent, IEnumerable<KeptFiles>> files)
        where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
        where TEvent : DomainEvent
    {
        ArgumentNullException.ThrowIfNull(files);
        _keepers.Add((commit, change) => commit.Aggregate == typeof(TAggregate) && change.Event is TEvent found
            ? files((Id<TAggregate>)commit.Stream.Id, found)
            : []);
        return this;
    }

    /// <summary>The files a commit keeps, for a storage provider: one entry per scope, each id once.</summary>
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
                foreach (var kept in keeper(commit, change))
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

    internal void Check()
    {
        if (_keepers.Count == 0)
            throw new InvalidOperationException("ScopedFileOptions: name at least one event that keeps files (KeepOn); without one every file is deleted after its time.");
        if (Expiry <= TimeSpan.Zero || Interval <= TimeSpan.Zero || Batch < 1)
            throw new InvalidOperationException("ScopedFileOptions: Expiry and Interval must be positive and Batch at least 1.");
    }
}
