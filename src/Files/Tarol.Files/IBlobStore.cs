namespace Tarol.Files;

/// <summary>
/// The storage provider behind <see cref="IFileStore"/> (files.md FI-1, two ports): it keeps a header and encrypted bytes and
/// gives them back. It never sees plaintext or a key and applies no rules, so a provider is small: in memory
/// (<see cref="InMemoryBlobStore"/>), PostgreSQL (<c>Tarol.Files.Npgsql</c>), or an object store such as S3. Swapping providers
/// copies nothing: a blob the provider does not hold reads as missing.
/// </summary>
public interface IBlobStore
{
    /// <summary>Stores a blob. A second blob with the same tenant and id is a bug of the caller (ids are new UUIDv7s).</summary>
    /// <param name="info">The header.</param>
    /// <param name="ciphertext">The encrypted content, read to its end.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes once the blob is durable.</returns>
    ValueTask Put(BlobInfo info, Stream ciphertext, CancellationToken cancellationToken);

    /// <summary>Opens a blob of a tenant.</summary>
    /// <param name="tenant">The tenant (<see cref="Guid.Empty"/> without one).</param>
    /// <param name="id">The file's id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The header and a stream of the encrypted content (the caller disposes it), or <see langword="null"/> when the tenant holds no such blob.</returns>
    ValueTask<StoredBlob?> Open(Guid tenant, Guid id, CancellationToken cancellationToken);

    /// <summary>Deletes a blob of a tenant.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="id">The file's id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns><see langword="false"/> when the tenant held no such blob.</returns>
    ValueTask<bool> Delete(Guid tenant, Guid id, CancellationToken cancellationToken);
}

/// <summary>The header a provider stores with a blob. Everything in it is safe to keep next to the ciphertext.</summary>
/// <param name="Tenant">The tenant (<see cref="Guid.Empty"/> without one).</param>
/// <param name="Id">The file's id.</param>
/// <param name="ContentType">The sniffed media type.</param>
/// <param name="Length">The plaintext's length in bytes.</param>
/// <param name="Sha256">The plaintext's SHA-256, lowercase hex.</param>
/// <param name="SealedKey">The file key, sealed with the tenant's files key (a <c>tdp1.</c> envelope).</param>
/// <param name="CreatedAt">When the file was stored.</param>
public sealed record BlobInfo(Guid Tenant, Guid Id, string ContentType, long Length, string Sha256, string SealedKey, DateTimeOffset CreatedAt);

/// <summary>A blob as a provider returns it.</summary>
/// <param name="Info">The header.</param>
/// <param name="Ciphertext">The encrypted content; the caller disposes it.</param>
public sealed record StoredBlob(BlobInfo Info, Stream Ciphertext);
