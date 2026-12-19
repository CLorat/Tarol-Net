using System.Buffers;
using System.Security.Cryptography;
using System.Text;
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
/// <see cref="Put"/> holds the content and its ciphertext in memory (at most <see cref="FileRules.MaxBytes"/> each). Erasing the
/// tenant (<see cref="IKeyStore.EraseTenant"/>) makes every file of it unreadable at once.
/// </remarks>
public sealed class FileStore : IFileStore
{
    /// <summary>
    /// The reserved subject whose data key seals the file keys of a tenant's files that belong to no subject. A constant, so the
    /// same key opens a file in every process.
    /// </summary>
    public static readonly Guid TenantFilesSubject = new("5f11e5f1-7a2f-4c3e-9b1d-f11e5f11e5f1");

    private static readonly Guid[] Subjects = [TenantFilesSubject];
    private readonly IBlobStore _blobs;
    private readonly IKeyStore _keys;
    private readonly TimeProvider _time;

    /// <summary>Creates the store.</summary>
    /// <param name="blobs">The storage provider.</param>
    /// <param name="keys">The key store that holds the tenants' files keys.</param>
    /// <param name="time">The clock for file ids and <see cref="BlobInfo.CreatedAt"/>.</param>
    public FileStore(IBlobStore blobs, IKeyStore keys, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(time);
        _blobs = blobs;
        _keys = keys;
        _time = time;
    }

    /// <inheritdoc />
    public async ValueTask<Result<FileRef>> Put(OperationContext context, Stream content, string? declaredType, FileRules rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(rules);
        var plaintext = await ReadLimited(content, rules.MaxBytes, cancellationToken).ConfigureAwait(false);
        try
        {
            var length = plaintext.Length;
            if (length == 0)
                return FileErrors.Empty();
            if (length > rules.MaxBytes)
                return FileErrors.TooLarge(rules.MaxBytes);
            var sniffed = FileTypes.Sniff(plaintext.Span[..(int)Math.Min(length, FileTypes.SniffLength)]);
            if (sniffed is null || !rules.Types.Contains(sniffed, StringComparer.Ordinal))
                return FileErrors.TypeNotAllowed(sniffed, rules.Types);
            if (declaredType is { Length: > 0 } && FileTypes.Normalize(declaredType) is var declared && declared != "application/octet-stream" && declared != sniffed)
                return FileErrors.TypeMismatch(declared, sniffed);

            var tenant = TenantOf(context);
            var ring = await _keys.Keys(tenant, Subjects, create: true, cancellationToken).ConfigureAwait(false);
            if (!ring.TryGet(TenantFilesSubject, out var tenantKey) || tenantKey.IsErased)
                return FileErrors.TenantErased();

            var id = Id<IFile>.New(_time);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(plaintext.Span));
            var fileKey = new byte[SubjectKey.KeySize];
            byte[] ciphertext;
            string sealedKey;
            try
            {
                RandomNumberGenerator.Fill(fileKey);
                var envelope = new byte[Envelope.MaxLength(fileKey.Length)];
                sealedKey = Encoding.UTF8.GetString(envelope, 0, Envelope.Seal(tenantKey, fileKey, envelope));
                ciphertext = FileCipher.Encrypt(fileKey, tenant, id.Value, plaintext.Span);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(fileKey);
            }

            var info = new BlobInfo(tenant, id.Value, sniffed, length, sha256, sealedKey, _time.GetUtcNow());
            using (var stream = new MemoryStream(ciphertext, writable: false))
                await _blobs.Put(info, stream, cancellationToken).ConfigureAwait(false);
            return new FileRef(id, sniffed, length, sha256);
        }
        finally
        {
            plaintext.Dispose();
        }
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
        var fileKey = new byte[SubjectKey.KeySize];
        try
        {
            if (info.Tenant != tenant || info.Id != file.Id.Value || info.Length != file.Length
                || !string.Equals(info.ContentType, file.ContentType, StringComparison.Ordinal)
                || !string.Equals(info.Sha256, file.Sha256, StringComparison.Ordinal))
            {
                await blob.Ciphertext.DisposeAsync().ConfigureAwait(false);
                return Option.None;
            }

            var ring = await _keys.Keys(tenant, Subjects, create: false, cancellationToken).ConfigureAwait(false);
            var opened = new ArrayBufferWriter<byte>(SubjectKey.KeySize);
            if (!Envelope.TryOpen(ring, Encoding.UTF8.GetBytes(info.SealedKey), opened))
            {
                await blob.Ciphertext.DisposeAsync().ConfigureAwait(false);
                return Option.None;
            }

            if (opened.WrittenCount != SubjectKey.KeySize)
                throw new CryptographicException("The stored file key has the wrong size.");
            opened.WrittenSpan.CopyTo(fileKey);
            opened.Clear();
            return new DecryptingStream(blob.Ciphertext, fileKey, tenant, info.Id, info.Length);
        }
        catch
        {
            await blob.Ciphertext.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> Delete(OperationContext context, Id<IFile> id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return _blobs.Delete(TenantOf(context), id.Value, cancellationToken);
    }

    private static Guid TenantOf(OperationContext context) => context.Tenant.TryGetValue(out Id<Tarol.Kernel.ITenant> tenant) ? tenant.Value : Guid.Empty;

    /// <summary>Reads at most <paramref name="max"/> + 1 bytes: one more than allowed is enough to refuse.</summary>
    private static async ValueTask<Buffer> ReadLimited(Stream content, long max, CancellationToken cancellationToken)
    {
        var limit = max + 1;
        var buffer = new Buffer((int)Math.Min(limit, 81_920));
        while (buffer.Length < limit)
        {
            var span = buffer.Free((int)Math.Min(limit - buffer.Length, 81_920));
            var read = await content.ReadAsync(span, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            buffer.Advance(read);
        }

        return buffer;
    }

    /// <summary>A growing pooled buffer that is cleared when returned (it holds plaintext).</summary>
    private sealed class Buffer(int capacity) : IDisposable
    {
        private byte[] _array = ArrayPool<byte>.Shared.Rent(capacity);

        public int Length { get; private set; }

        public ReadOnlyMemory<byte> Memory => _array.AsMemory(0, Length);

        public ReadOnlySpan<byte> Span => _array.AsSpan(0, Length);

        public Memory<byte> Free(int size)
        {
            if (_array.Length - Length < size)
            {
                var larger = ArrayPool<byte>.Shared.Rent(Math.Max(_array.Length * 2, Length + size));
                _array.AsSpan(0, Length).CopyTo(larger);
                Return(_array, Length);
                _array = larger;
            }

            return _array.AsMemory(Length, size);
        }

        public void Advance(int count) => Length += count;

        public void Dispose() => Return(_array, Length);

        private static void Return(byte[] array, int used)
        {
            CryptographicOperations.ZeroMemory(array.AsSpan(0, used));
            ArrayPool<byte>.Shared.Return(array);
        }
    }
}
