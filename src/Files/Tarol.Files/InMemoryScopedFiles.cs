using Microsoft.Extensions.DependencyInjection;
using Tarol.Persistence;
using Tarol.Results;

namespace Tarol.Files;

public sealed partial class InMemoryBlobStore : IScopedBlobStore
{
    private readonly Dictionary<(Guid Tenant, Guid Id), Scoped> _scoped = [];
    private readonly Lock _gate = new();

    /// <summary>How many files with a scope the store holds; <see cref="Count"/> leaves them out.</summary>
    public int ScopedCount
    {
        get
        {
            lock (_gate)
                return _scoped.Count;
        }
    }

    async ValueTask IScopedBlobStore.Put(BlobInfo info, PictureSize? size, string scope, string uploader, Stream ciphertext, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(ciphertext);
        using var copy = new MemoryStream();
        await ciphertext.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
        lock (_gate)
            if (!_scoped.TryAdd((info.Tenant, info.Id), new Scoped(info, size, scope, uploader, copy.ToArray())))
                throw new InvalidOperationException($"Tenant {info.Tenant} already holds the file {info.Id}.");
    }

    ValueTask<(StoredBlob Blob, PictureSize? Size, bool Kept)?> IScopedBlobStore.Open(Guid tenant, string scope, string uploader, Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            return ValueTask.FromResult<(StoredBlob, PictureSize?, bool)?>(Usable(tenant, scope, uploader, id) is { } file
                ? (new StoredBlob(file.Info, new MemoryStream(file.Ciphertext, writable: false)), file.Size, file.Kept)
                : null);
    }

    ValueTask<IReadOnlyList<(BlobInfo Info, PictureSize? Size)>> IScopedBlobStore.Find(Guid tenant, string scope, string uploader, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            return ValueTask.FromResult<IReadOnlyList<(BlobInfo, PictureSize?)>>([.. ids.Select(id => Usable(tenant, scope, uploader, id)).OfType<Scoped>().Select(static file => (file.Info, file.Size))]);
    }

    ValueTask<bool> IScopedBlobStore.Delete(Guid tenant, string scope, string uploader, Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            return ValueTask.FromResult(Usable(tenant, scope, uploader, id) is not null && _scoped.Remove((tenant, id)));
    }

    ValueTask<int> IScopedBlobStore.DeleteUnkept(DateTimeOffset olderThan, int batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            (Guid, Guid)[] expired = [.. _scoped.Where(file => !file.Value.Kept && file.Value.Info.CreatedAt < olderThan).Take(batch).Select(static file => file.Key)];
            foreach (var key in expired)
                _scoped.Remove(key);
            return ValueTask.FromResult(expired.Length);
        }
    }

    string? IScopedBlobStore.CannotKeep(IServiceProvider services)
        => services.GetService<InMemoryAggregateStore>() is not null ? null
            : "Files with a scope are kept in the event store's commit: UseInMemoryBlobStore() needs UseInMemoryStore(), and with UseNpgsqlStore(…) call UseNpgsqlBlobStore() of Tarol.Files.Npgsql.";

    /// <summary>Marks every file, or none when one may not be used.</summary>
    internal bool Keep(Guid tenant, string uploader, IReadOnlyList<(string Scope, IReadOnlyList<Guid> Ids)> files)
    {
        lock (_gate)
        {
            var found = new List<Scoped>();
            foreach (var (scope, ids) in files)
            {
                foreach (var id in ids)
                {
                    if (Usable(tenant, scope, uploader, id) is not { } file)
                        return false;
                    found.Add(file);
                }
            }

            foreach (var file in found)
                file.Kept = true;
            return true;
        }
    }

    private Scoped? Usable(Guid tenant, string scope, string uploader, Guid id)
        => _scoped.TryGetValue((tenant, id), out var file) && file.Scope == scope && (file.Kept || file.Uploader == uploader) ? file : null;

    private sealed class Scoped(BlobInfo info, PictureSize? size, string scope, string uploader, byte[] ciphertext)
    {
        public BlobInfo Info { get; } = info;

        public PictureSize? Size { get; } = size;

        public string Scope { get; } = scope;

        public string Uploader { get; } = uploader;

        public byte[] Ciphertext { get; } = ciphertext;

        public bool Kept { get; set; }
    }
}

/// <summary>Keeps the files a commit of the in-memory store names. The services are asked at the commit: the blob store is registered in any order.</summary>
internal sealed class InMemoryKeptFiles(IServiceProvider services) : IInMemoryCommitPart
{
    public Violation? Join(StoreCommit commit)
    {
        if (services.GetService<FileKeepers>()?.Kept(commit) is not { Count: > 0 } files)
            return null;
        return services.GetRequiredService<InMemoryBlobStore>().Keep(commit.Stream.Tenant, ScopedFileStore.UploaderOf(commit.Context) ?? "", files) ? null : FileErrors.NotUsable();
    }
}
