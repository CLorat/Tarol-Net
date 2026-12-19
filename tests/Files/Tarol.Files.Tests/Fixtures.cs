using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.StronglyTypedId;

namespace Tarol.Files.Tests;

/// <summary>A file store over an in-memory key store and blob store, two tenants, and sample contents of each known type.</summary>
internal sealed class Lab : IDisposable
{
    public static readonly DateTimeOffset Now = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);

    private readonly ConfiguredKeyEncryptionKey _master = new("k1", RandomNumberGenerator.GetBytes(32));

    public Lab()
    {
        Keys = new InMemoryKeyStore(_master, Time);
        Files = new FileStore(Blobs, Keys, Time);
    }

    public FakeTimeProvider Time { get; } = new(Now);

    public InMemoryBlobStore Blobs { get; } = new();

    public InMemoryKeyStore Keys { get; }

    public FileStore Files { get; }

    public OperationContext TenantA { get; } = OperationContext.Start(Actor.User("ada"), Id<ITenant>.New(), TimeProvider.System);

    public OperationContext TenantB { get; } = OperationContext.Start(Actor.User("bob"), Id<ITenant>.New(), TimeProvider.System);

    public static Guid TenantOf(OperationContext context) => context.Tenant.GetValueOrThrow().Value;

    public void Dispose() => _master.Dispose();
}

internal static class Samples
{
    public static byte[] Jpeg(int length = 1000) => With([0xFF, 0xD8, 0xFF, 0xE0], length);

    public static byte[] Png(int length = 1000) => With([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], length);

    public static byte[] WebP(int length = 1000) => With("RIFF\0\0\0\0WEBPVP8 "u8.ToArray(), length);

    public static byte[] Gif(int length = 1000) => With("GIF89a"u8.ToArray(), length);

    public static byte[] Pdf(int length = 1000) => With("%PDF-1.7\n"u8.ToArray(), length);

    public static byte[] With(byte[] head, int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        head.CopyTo(bytes, 0);
        return bytes;
    }

    public static async Task<byte[]> ReadAll(Stream stream)
    {
        await using (stream)
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, TestContext.Current.CancellationToken);
            return copy.ToArray();
        }
    }
}

/// <summary>A stream of endless JPEG-looking bytes that counts how much was read.</summary>
internal sealed class EndlessStream : Stream
{
    public long BytesRead { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        buffer.Fill(0x42);
        if (BytesRead == 0 && buffer.Length >= 3)
            ((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]).CopyTo(buffer);
        BytesRead += buffer.Length;
        return buffer.Length;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
