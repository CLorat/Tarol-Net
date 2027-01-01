using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Tarol.Persistence;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Files;

/// <summary>What both file stores do with a content: check it against its rules, clean a picture, hash and encrypt it, and open it again.</summary>
internal sealed class FileSealer(IKeyStore keys, TimeProvider time)
{
    private static readonly Guid[] Subjects = [FileStore.TenantFilesSubject];

    public static FileRef Ref(BlobInfo info) => new((Id<IFile>)info.Id, info.ContentType, info.Length, info.Sha256);

    /// <summary>Checks, cleans, hashes and encrypts. With <paramref name="measured"/> a picture the rules don't read gets its size too, for one more pass over the file.</summary>
    public async ValueTask<Result<(BlobInfo Info, byte[] Ciphertext, PictureSize? Size)>> Seal(Guid tenant, Stream content, string? declaredType, FileRules rules, bool measured, CancellationToken cancellationToken)
    {
        using var uploaded = await ReadLimited(content, rules.MaxBytes, cancellationToken).ConfigureAwait(false);
        if (uploaded.Length == 0)
            return FileErrors.Empty();
        if (uploaded.Length > rules.MaxBytes)
            return FileErrors.TooLarge(rules.MaxBytes);
        var sniffed = FileTypes.Sniff(uploaded.Span[..Math.Min(uploaded.Length, FileTypes.SniffLength)]);
        if (sniffed is null || !rules.Types.Contains(sniffed, StringComparer.Ordinal))
            return FileErrors.TypeNotAllowed(sniffed, rules.Types);
        if (declaredType is { Length: > 0 } && FileTypes.Normalize(declaredType) is var declared && declared != "application/octet-stream" && declared != sniffed)
            return FileErrors.TypeMismatch(declared, sniffed);

        using var picture = rules.Picture is null || !PictureCleaner.Reads(sniffed) ? null : new PictureBuffer(uploaded.Length);
        if (picture is not null && PictureCleaner.Clean(sniffed, uploaded.Span, rules.Picture!, picture) is { } refused)
            return refused;
        var plaintext = picture?.Memory ?? uploaded.Memory;
        var size = picture is not null ? picture.Size : measured ? PictureCleaner.Measure(sniffed, uploaded.Span) : null;

        var ring = await keys.Keys(tenant, Subjects, create: true, cancellationToken).ConfigureAwait(false);
        if (!ring.TryGet(FileStore.TenantFilesSubject, out var tenantKey) || tenantKey.IsErased)
            return FileErrors.TenantErased();

        var id = Id<IFile>.New(time);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(plaintext.Span));
        var fileKey = new byte[SubjectKey.KeySize];
        try
        {
            RandomNumberGenerator.Fill(fileKey);
            var envelope = new byte[Envelope.MaxLength(fileKey.Length)];
            var sealedKey = Encoding.UTF8.GetString(envelope, 0, Envelope.Seal(tenantKey, fileKey, envelope));
            var ciphertext = FileCipher.Encrypt(fileKey, tenant, id.Value, plaintext.Span);
            return (new BlobInfo(tenant, id.Value, sniffed, plaintext.Length, sha256, sealedKey, time.GetUtcNow()), ciphertext, size);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    /// <summary>The content, decrypted while it is read; <see langword="null"/> (and the ciphertext disposed) when the tenant's keys are erased.</summary>
    public async ValueTask<Stream?> Open(BlobInfo info, Stream ciphertext, CancellationToken cancellationToken)
    {
        var fileKey = new byte[SubjectKey.KeySize];
        try
        {
            var ring = await keys.Keys(info.Tenant, Subjects, create: false, cancellationToken).ConfigureAwait(false);
            var opened = new ArrayBufferWriter<byte>(SubjectKey.KeySize);
            if (!Envelope.TryOpen(ring, Encoding.UTF8.GetBytes(info.SealedKey), opened))
            {
                await ciphertext.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            if (opened.WrittenCount != SubjectKey.KeySize)
                throw new CryptographicException("The stored file key has the wrong size.");
            opened.WrittenSpan.CopyTo(fileKey);
            opened.Clear();
            return new DecryptingStream(ciphertext, fileKey, info.Tenant, info.Id, info.Length);
        }
        catch
        {
            await ciphertext.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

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
