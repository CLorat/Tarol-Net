using System.Collections.Concurrent;

namespace Tarol.Files;

/// <summary>An <see cref="IBlobStore"/> in this process's memory (tests and samples; nothing survives a restart).</summary>
public sealed partial class InMemoryBlobStore : IBlobStore
{
    private readonly ConcurrentDictionary<(Guid Tenant, Guid Id), (BlobInfo Info, byte[] Ciphertext)> _blobs = new();

    /// <summary>How many blobs the store holds.</summary>
    public int Count => _blobs.Count;

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The tenant already holds a blob with this id.</exception>
    public async ValueTask Put(BlobInfo info, Stream ciphertext, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(ciphertext);
        if (!_blobs.TryAdd((info.Tenant, info.Id), (info, await Bytes(ciphertext, cancellationToken).ConfigureAwait(false))))
            throw new InvalidOperationException($"Tenant {info.Tenant} already holds the file {info.Id}.");
    }

    /// <inheritdoc />
    public ValueTask<StoredBlob?> Open(Guid tenant, Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_blobs.TryGetValue((tenant, id), out var blob)
            ? new StoredBlob(blob.Info, new MemoryStream(blob.Ciphertext, writable: false))
            : null);
    }

    /// <inheritdoc />
    public ValueTask<bool> Delete(Guid tenant, Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_blobs.TryRemove((tenant, id), out _));
    }

    private static async ValueTask<byte[]> Bytes(Stream ciphertext, CancellationToken cancellationToken)
    {
        if (ciphertext.CanSeek)                                                // what the file stores hand over: one array as long as it
        {
            var bytes = new byte[ciphertext.Length - ciphertext.Position];
            await ciphertext.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            return bytes;
        }

        using var copy = new MemoryStream();
        await ciphertext.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
        return copy.ToArray();
    }
}
