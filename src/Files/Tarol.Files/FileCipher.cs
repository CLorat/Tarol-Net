using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Tarol.Files;

/// <summary>
/// The content format (files.md FI-3): <c>TFL1</c>, then the plaintext in <see cref="ChunkSize"/> chunks, each AES-256-GCM
/// ciphertext followed by its 16-byte tag. The nonce is the chunk's index; the associated data binds tenant, file id, index and
/// whether the chunk is the last, so a chunk can't be reordered, dropped, cut off or moved to another file or tenant. The key is
/// random per file, so a counter nonce never repeats under one key.
/// </summary>
internal static class FileCipher
{
    public const int ChunkSize = 64 * 1024;
    public const int TagSize = 16;
    private const int NonceSize = 12;
    private const int AdSize = 16 + 16 + 8 + 1;

    public static ReadOnlySpan<byte> Magic => "TFL1"u8;

    public static long Chunks(long length) => (length + ChunkSize - 1) / ChunkSize;

    public static long CiphertextLength(long length) => Magic.Length + length + (Chunks(length) * TagSize);

    public static byte[] Encrypt(ReadOnlySpan<byte> key, Guid tenant, Guid id, ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[CiphertextLength(plaintext.Length)];
        Magic.CopyTo(output);
        using var aes = new AesGcm(key, TagSize);
        Span<byte> nonce = stackalloc byte[NonceSize];
        Span<byte> ad = stackalloc byte[AdSize];
        var chunks = Chunks(plaintext.Length);
        var at = Magic.Length;
        for (long i = 0; i < chunks; i++)
        {
            var chunk = plaintext.Slice((int)(i * ChunkSize), (int)Math.Min(ChunkSize, plaintext.Length - (i * ChunkSize)));
            Bind(tenant, id, i, i == chunks - 1, nonce, ad);
            aes.Encrypt(nonce, chunk, output.AsSpan(at, chunk.Length), output.AsSpan(at + chunk.Length, TagSize), ad);
            at += chunk.Length + TagSize;
        }

        return output;
    }

    public static void Bind(Guid tenant, Guid id, long index, bool last, Span<byte> nonce, Span<byte> ad)
    {
        nonce.Clear();
        BinaryPrimitives.WriteInt64BigEndian(nonce[4..], index);
        tenant.TryWriteBytes(ad[..16]);
        id.TryWriteBytes(ad.Slice(16, 16));
        BinaryPrimitives.WriteInt64BigEndian(ad.Slice(32, 8), index);
        ad[40] = last ? (byte)1 : (byte)0;
    }
}

/// <summary>Reads a <see cref="FileCipher"/> content, decrypting and verifying one chunk at a time.</summary>
internal sealed class DecryptingStream : Stream
{
    private readonly Stream _inner;
    private readonly AesGcm _aes;
    private readonly Guid _tenant;
    private readonly Guid _id;
    private readonly long _length;
    private readonly long _chunks;
    private readonly byte[] _cipher = ArrayPool<byte>.Shared.Rent(FileCipher.ChunkSize + FileCipher.TagSize);
    private readonly byte[] _plain = ArrayPool<byte>.Shared.Rent(FileCipher.ChunkSize);
    private long _next;
    private int _offset;
    private int _available;
    private bool _started;
    private bool _disposed;

    public DecryptingStream(Stream inner, ReadOnlySpan<byte> key, Guid tenant, Guid id, long length)
    {
        _inner = inner;
        _aes = new AesGcm(key, FileCipher.TagSize);
        _tenant = tenant;
        _id = id;
        _length = length;
        _chunks = FileCipher.Chunks(length);
    }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_available == 0)
        {
            if (!_started)
                Start(ReadExactly(FileCipher.Magic.Length));
            if (_next == _chunks)
            {
                End(_inner.Read(_cipher, 0, 1));
                return 0;
            }

            Next(ReadExactly(ChunkLength() + FileCipher.TagSize));
        }

        return Take(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_available == 0)
        {
            if (!_started)
                Start(await ReadExactlyAsync(FileCipher.Magic.Length, cancellationToken).ConfigureAwait(false));
            if (_next == _chunks)
            {
                End(await _inner.ReadAsync(_cipher.AsMemory(0, 1), cancellationToken).ConfigureAwait(false));
                return 0;
            }

            Next(await ReadExactlyAsync(ChunkLength() + FileCipher.TagSize, cancellationToken).ConfigureAwait(false));
        }

        return Take(buffer.Span);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            _aes.Dispose();
            _inner.Dispose();
            CryptographicOperations.ZeroMemory(_plain);
            ArrayPool<byte>.Shared.Return(_cipher);
            ArrayPool<byte>.Shared.Return(_plain);
        }

        base.Dispose(disposing);
    }

    private int Take(Span<byte> buffer)
    {
        var n = Math.Min(buffer.Length, _available);
        _plain.AsSpan(_offset, n).CopyTo(buffer);
        _offset += n;
        _available -= n;
        return n;
    }

    private int ChunkLength() => (int)Math.Min(FileCipher.ChunkSize, _length - (_next * FileCipher.ChunkSize));

    private void Start(int read)
    {
        _started = true;
        if (!_cipher.AsSpan(0, read).SequenceEqual(FileCipher.Magic))
            throw new CryptographicException("The stored file is not in the expected format.");
    }

    private static void End(int extra)
    {
        if (extra != 0)
            throw new CryptographicException("The stored file is longer than its header says.");
    }

    private void Next(int read)
    {
        var size = read - FileCipher.TagSize;
        Decrypt(size);
        _next++;
        _offset = 0;
        _available = size;
    }

    private void Decrypt(int size)
    {
        Span<byte> nonce = stackalloc byte[12];
        Span<byte> ad = stackalloc byte[41];
        FileCipher.Bind(_tenant, _id, _next, _next == _chunks - 1, nonce, ad);
        _aes.Decrypt(nonce, _cipher.AsSpan(0, size), _cipher.AsSpan(size, FileCipher.TagSize), _plain.AsSpan(0, size), ad);
    }

    private int ReadExactly(int count)
    {
        try
        {
            _inner.ReadExactly(_cipher, 0, count);
            return count;
        }
        catch (EndOfStreamException e)
        {
            throw Truncated(e);
        }
    }

    private async ValueTask<int> ReadExactlyAsync(int count, CancellationToken cancellationToken)
    {
        try
        {
            await _inner.ReadExactlyAsync(_cipher.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            return count;
        }
        catch (EndOfStreamException e)
        {
            throw Truncated(e);
        }
    }

    private static CryptographicException Truncated(EndOfStreamException e) => new("The stored file is shorter than its header says.", e);
}
