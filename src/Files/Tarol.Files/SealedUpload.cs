using System.Buffers;
using System.Security.Cryptography;
using Tarol.Persistence;
using Tarol.StronglyTypedId;

namespace Tarol.Files;

/// <summary>
/// An upload in its temporary file, encrypted from the first byte on in the format it is stored in (<see cref="FileCipher"/>), under a key that is only in this
/// process's memory. So no content reaches the disk, and one that needs no cleaning is ready for the provider once it is received.
/// </summary>
internal sealed class SealedUpload(UploadFile file, Guid tenant, TimeProvider time) : IDisposable
{
    private readonly byte[] _key = new byte[SubjectKey.KeySize];
    private readonly byte[] _head = new byte[FileTypes.SniffLength];
    private int _headLength;

    /// <summary>The file's id.</summary>
    public Guid Id { get; private set; }

    /// <summary>The content's length.</summary>
    public long Length { get; private set; }

    /// <summary>The content's hash, lowercase hex.</summary>
    public string Sha256 { get; private set; } = "";

    public ReadOnlySpan<byte> Key => _key;

    /// <summary>The first bytes, which tell the type.</summary>
    public ReadOnlySpan<byte> Head => _head.AsSpan(0, _headLength);

    /// <summary>Receives at most <paramref name="max"/> + 1 bytes: one more than allowed is enough to refuse.</summary>
    public async ValueTask Receive(Stream content, long max, CancellationToken cancellationToken)
    {
        const int most = FileCipher.ChunkSize + 1;                              // a byte of the next chunk says that this one isn't the last
        var plain = ArrayPool<byte>.Shared.Rent(most);
        var cipher = ArrayPool<byte>.Shared.Rent(FileCipher.ChunkSize + FileCipher.TagSize);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var aes = Begin();
            var held = 0;
            long index = 0;
            while (true)
            {
                var read = await content.ReadAsync(plain.AsMemory(held, (int)Math.Min(most - held, max + 1 - Length)), cancellationToken).ConfigureAwait(false);
                hash.AppendData(plain, held, read);
                held += read;
                Length += read;
                if (_headLength < _head.Length)
                {
                    _headLength = (int)Math.Min(_head.Length, Length);          // the first chunk is still held
                    plain.AsSpan(0, _headLength).CopyTo(_head);
                }

                var ended = read == 0 || Length > max;
                if (held == most)
                {
                    Append(aes, index++, last: false, plain.AsSpan(0, FileCipher.ChunkSize), cipher);
                    plain[0] = plain[FileCipher.ChunkSize];
                    held = 1;
                }

                if (!ended)
                    continue;
                if (held > 0)
                    Append(aes, index, last: true, plain.AsSpan(0, held), cipher);
                Sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
                return;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain.AsSpan(0, most));
            ArrayPool<byte>.Shared.Return(plain);
            ArrayPool<byte>.Shared.Return(cipher);
        }
    }

    /// <summary>Decrypts the whole content into <paramref name="target"/>.</summary>
    public void Open(Span<byte> target)
    {
        var cipher = ArrayPool<byte>.Shared.Rent(FileCipher.ChunkSize + FileCipher.TagSize);
        try
        {
            using var aes = new AesGcm(_key, FileCipher.TagSize);
            using var stream = Stored();
            stream.Position = FileCipher.Magic.Length;
            var chunks = FileCipher.Chunks(Length);
            for (long i = 0; i < chunks; i++)
            {
                var size = Math.Min(FileCipher.ChunkSize, target.Length);
                stream.ReadExactly(cipher.AsSpan(0, size + FileCipher.TagSize));
                FileCipher.Decrypt(aes, tenant, Id, i, i == chunks - 1, cipher.AsSpan(0, size + FileCipher.TagSize), target[..size]);
                target = target[size..];
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(cipher);
        }
    }

    /// <summary>Puts <paramref name="content"/> in place of what was received, as another file with another key: one key never encrypts two contents.</summary>
    public void Replace(ReadOnlySpan<byte> content)
    {
        var cipher = ArrayPool<byte>.Shared.Rent(FileCipher.ChunkSize + FileCipher.TagSize);
        try
        {
            using var aes = Begin();
            Length = content.Length;
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
            for (long index = 0; !content.IsEmpty; index++)
            {
                var chunk = content[..Math.Min(FileCipher.ChunkSize, content.Length)];
                content = content[chunk.Length..];
                Append(aes, index, last: content.IsEmpty, chunk, cipher);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(cipher);
        }
    }

    /// <summary>The stored format, for the provider.</summary>
    public Stream Stored() => new UploadFileStream(file);

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_key);
        CryptographicOperations.ZeroMemory(_head);
        file.Dispose();
    }

    private AesGcm Begin()
    {
        Id = Id<IFile>.New(time).Value;
        RandomNumberGenerator.Fill(_key);
        file.Clear();
        file.Append(FileCipher.Magic);
        return new AesGcm(_key, FileCipher.TagSize);
    }

    private void Append(AesGcm aes, long index, bool last, ReadOnlySpan<byte> chunk, byte[] cipher)
        => file.Append(cipher.AsSpan(0, FileCipher.Encrypt(aes, tenant, Id, index, last, chunk, cipher)));
}
