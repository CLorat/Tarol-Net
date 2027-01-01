using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Files;

/// <summary>
/// The <see cref="IFileStore"/>: checks a content against its rules, sniffs its type, hashes it and encrypts it under a random
/// file key, seals that key with the tenant's files key (<see cref="TenantFilesSubject"/>, a <c>tdp1.</c> envelope) and writes
/// header and ciphertext through the <see cref="IBlobStore"/> (files.md FI-1 … FI-3, migration note §4).
/// </summary>
/// <remarks>
/// <see cref="Put"/> receives the content into an encrypted temporary file, so a slow sender costs no memory; only a picture that is cleaned (<see cref="FileRules.Picture"/>)
/// is in memory whole, twice, one at a time (<see cref="UploadOptions"/>). Stores an application makes itself have the default options each for itself; the container's share
/// theirs. Erasing the tenant (<see cref="IKeyStore.EraseTenant"/>) makes every file of it unreadable at once.
/// </remarks>
public sealed class FileStore : IFileStore
{
    /// <summary>
    /// The reserved subject whose data key seals the file keys of a tenant's files that belong to no subject. A constant, so the
    /// same key opens a file in every process.
    /// </summary>
    public static readonly Guid TenantFilesSubject = new("5f11e5f1-7a2f-4c3e-9b1d-f11e5f11e5f1");

    private readonly IBlobStore _blobs;
    private readonly FileSealer _sealer;

    /// <summary>Creates the store.</summary>
    /// <param name="blobs">The storage provider.</param>
    /// <param name="keys">The key store that holds the tenants' files keys.</param>
    /// <param name="time">The clock for file ids and <see cref="BlobInfo.CreatedAt"/>.</param>
    public FileStore(IBlobStore blobs, IKeyStore keys, TimeProvider time)
        : this(blobs, keys, time, new UploadGate(new UploadOptions(), null))
    {
    }

    internal FileStore(IBlobStore blobs, IKeyStore keys, TimeProvider time, UploadGate gate)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(time);
        _blobs = blobs;
        _sealer = new FileSealer(keys, time, gate);
    }

    /// <inheritdoc />
    public async ValueTask<Result<FileRef>> Put(OperationContext context, Stream content, string? declaredType, FileRules rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(rules);
        var sealing = await _sealer.Seal(TenantOf(context), content, declaredType, rules, measured: false,
            (info, _, ciphertext, ct) => _blobs.Put(info, ciphertext, ct), cancellationToken).ConfigureAwait(false);
        return sealing.TryGetValue(out Violation? refused) ? refused : sealing.GetValueOrThrow().File;
    }

    /// <inheritdoc />
    public async ValueTask<Option<Stream>> Open(OperationContext context, FileRef file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(file);
        var tenant = TenantOf(context);
        var blob = await _blobs.Open(tenant, file.Id.Value, cancellationToken).ConfigureAwait(false);
        if (blob is null)
            return Option.None;
        var info = blob.Info;
        if (info.Tenant != tenant || info.Id != file.Id.Value || info.Length != file.Length
            || !string.Equals(info.ContentType, file.ContentType, StringComparison.Ordinal)
            || !string.Equals(info.Sha256, file.Sha256, StringComparison.Ordinal))
        {
            await blob.Ciphertext.DisposeAsync().ConfigureAwait(false);
            return Option.None;
        }

        return await _sealer.Open(info, blob.Ciphertext, cancellationToken).ConfigureAwait(false) is { } opened ? opened : Option.None;
    }

    /// <inheritdoc />
    public ValueTask<bool> Delete(OperationContext context, Id<IFile> id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return _blobs.Delete(TenantOf(context), id.Value, cancellationToken);
    }

    internal static Guid TenantOf(OperationContext context) => context.Tenant.TryGetValue(out Id<ITenant> tenant) ? tenant.Value : Guid.Empty;
}
