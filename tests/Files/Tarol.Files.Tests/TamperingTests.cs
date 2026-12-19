using System.Security.Cryptography;

namespace Tarol.Files.Tests;

/// <summary>A blob changed in storage never opens as other content: every chunk is authenticated and bound to its place.</summary>
public sealed class TamperingTests : IDisposable
{
    private readonly Lab _lab = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _lab.Dispose();

    /// <summary>Stores a two-chunk file, rewrites its ciphertext with <paramref name="change"/> in a new provider, and opens it there.</summary>
    private async Task<Stream> OpenChanged(Func<byte[], byte[]> change, Func<BlobInfo, BlobInfo>? header = null)
    {
        var put = await _lab.Files.Put(_lab.TenantA, new MemoryStream(Samples.Jpeg(FileCipher.ChunkSize + 100)), null, FileRules.Photos, Ct);
        var file = put.GetValueOrThrow();
        var blob = (await _lab.Blobs.Open(Lab.TenantOf(_lab.TenantA), file.Id.Value, Ct)).ShouldNotBeNull();
        var changed = new InMemoryBlobStore();
        await changed.Put((header ?? (static i => i))(blob.Info), new MemoryStream(change(await Samples.ReadAll(blob.Ciphertext))), Ct);
        return (await new FileStore(changed, _lab.Keys, _lab.Time).Open(_lab.TenantA, file, Ct)).GetValueOrThrow();
    }

    [Fact]
    public async Task A_flipped_bit_Should_throw()
        => await Should.ThrowAsync<CryptographicException>(async () => await Samples.ReadAll(await OpenChanged(static c => { c[100] ^= 1; return c; })));

    [Fact]
    public async Task A_cut_off_last_chunk_Should_throw()
        => await Should.ThrowAsync<CryptographicException>(async () => await Samples.ReadAll(await OpenChanged(static c => c[..^50])));

    [Fact]
    public async Task Bytes_after_the_last_chunk_Should_throw()
        => await Should.ThrowAsync<CryptographicException>(async () => await Samples.ReadAll(await OpenChanged(static c => [.. c, 0])));

    [Fact]
    public async Task A_wrong_format_marker_Should_throw()
        => await Should.ThrowAsync<CryptographicException>(async () => await Samples.ReadAll(await OpenChanged(static c => { c[0] = (byte)'X'; return c; })));

    [Fact]
    public async Task A_sealed_key_of_another_file_Should_not_open_this_one()
    {
        var other = (await _lab.Files.Put(_lab.TenantA, new MemoryStream(Samples.Jpeg()), null, FileRules.Photos, Ct)).GetValueOrThrow();
        var otherKey = (await _lab.Blobs.Open(Lab.TenantOf(_lab.TenantA), other.Id.Value, Ct)).ShouldNotBeNull().Info.SealedKey;
        await Should.ThrowAsync<CryptographicException>(async () => await Samples.ReadAll(await OpenChanged(static c => c, i => i with { SealedKey = otherKey })));
    }

    [Fact]
    public async Task Dropping_the_last_chunk_and_shortening_the_header_Should_throw()
    {
        // a provider (or whoever writes its storage) cuts the file at a chunk boundary and makes header and FileRef agree:
        // the first chunk was sealed as "not the last", so it does not open as a whole file
        var put = await _lab.Files.Put(_lab.TenantA, new MemoryStream(Samples.Jpeg(FileCipher.ChunkSize + 100)), null, FileRules.Photos, Ct);
        var file = put.GetValueOrThrow();
        var blob = (await _lab.Blobs.Open(Lab.TenantOf(_lab.TenantA), file.Id.Value, Ct)).ShouldNotBeNull();
        var cut = (await Samples.ReadAll(blob.Ciphertext))[..(4 + FileCipher.ChunkSize + FileCipher.TagSize)];
        var changed = new InMemoryBlobStore();
        await changed.Put(blob.Info with { Length = FileCipher.ChunkSize }, new MemoryStream(cut), Ct);
        var shortened = file with { Length = FileCipher.ChunkSize };
        var opened = (await new FileStore(changed, _lab.Keys, _lab.Time).Open(_lab.TenantA, shortened, Ct)).GetValueOrThrow();
        await Should.ThrowAsync<CryptographicException>(async () => await Samples.ReadAll(opened));
    }
}
