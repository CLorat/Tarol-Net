using System.Security.Cryptography;
using Tarol.Options;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Files.Tests;

public sealed class FileStoreTests : IDisposable
{
    private readonly Lab _lab = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _lab.Dispose();

    private async Task<FileRef> Put(byte[] content, string? declared = null, FileRules? rules = null)
    {
        var put = await _lab.Files.Put(_lab.TenantA, new MemoryStream(content), declared, rules ?? FileRules.Photos, Ct);
        return put.GetValueOrThrow();
    }

    private async Task<FieldError> Refused(Stream content, string? declared = null, FileRules? rules = null)
    {
        var put = await _lab.Files.Put(_lab.TenantA, content, declared, rules ?? FileRules.Photos, Ct);
        put.TryGetValue(out Violation? violation).ShouldBeTrue();
        _lab.Blobs.Count.ShouldBe(0);
        return violation.ShouldBeOfType<Invalid>().Errors.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(FileCipher.ChunkSize)]          // exactly one chunk
    [InlineData(FileCipher.ChunkSize + 1)]      // the byte that says there is a second one
    [InlineData((3 * FileCipher.ChunkSize) + 7)] // several chunks and a short last one
    public async Task Put_and_Open_Should_round_trip_the_content(int length)
    {
        var content = Samples.Jpeg(length);
        var file = await Put(content, "image/jpeg");

        file.ContentType.ShouldBe(FileTypes.Jpeg);
        file.Length.ShouldBe(length);
        file.Sha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(content)));
        file.Id.Value.Version.ShouldBe(7);
        var opened = (await _lab.Files.Open(_lab.TenantA, file, Ct)).GetValueOrThrow();
        (await Samples.ReadAll(opened)).ShouldBe(content);
    }

    [Fact]
    public async Task Open_Should_decrypt_through_the_synchronous_read_too()
    {
        var content = Samples.Png((2 * FileCipher.ChunkSize) + 1);
        var file = await Put(content);
        using var opened = (await _lab.Files.Open(_lab.TenantA, file, Ct)).GetValueOrThrow();
        using var copy = new MemoryStream();
#pragma warning disable CA1849 // the synchronous Stream.CopyTo path is what this test checks
        opened.CopyTo(copy);
#pragma warning restore CA1849
        copy.ToArray().ShouldBe(content);
    }

    [Fact]
    public async Task Put_Should_store_ciphertext_and_a_sealed_key_only()
    {
        var content = Samples.Pdf(5_000);
        var file = await Put(content, rules: new FileRules { Types = [FileTypes.Pdf] });
        var blob = (await _lab.Blobs.Open(Lab.TenantOf(_lab.TenantA), file.Id.Value, Ct)).ShouldNotBeNull();
        var stored = await Samples.ReadAll(blob.Ciphertext);

        stored.Length.ShouldBe(4 + 5_000 + 16);
        stored.AsSpan().IndexOf(content.AsSpan(0, 32)).ShouldBe(-1);
        blob.Info.SealedKey.ShouldStartWith("tdp1.");
        blob.Info.ShouldBe(blob.Info with { Tenant = Lab.TenantOf(_lab.TenantA), Id = file.Id.Value, ContentType = FileTypes.Pdf, Length = 5_000, Sha256 = file.Sha256, CreatedAt = Lab.Now });
    }

    [Fact]
    public async Task Put_Should_refuse_an_empty_content()
        => (await Refused(new MemoryStream())).Code.ShouldBe(FileErrors.EmptyCode);

    [Fact]
    public async Task Put_Should_accept_exactly_MaxBytes_and_refuse_one_more()
    {
        var rules = FileRules.Photos with { MaxBytes = 2_000 };
        (await Put(Samples.Jpeg(2_000), rules: rules)).Length.ShouldBe(2_000);
        _lab.Blobs.Count.ShouldBe(1);
        var refused = await _lab.Files.Put(_lab.TenantA, new MemoryStream(Samples.Jpeg(2_001)), null, rules, Ct);
        refused.TryGetValue(out Violation? violation).ShouldBeTrue();
        violation.ShouldBeOfType<Invalid>().Errors.ShouldHaveSingleItem().Code.ShouldBe(FileErrors.TooLargeCode);
        _lab.Blobs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Put_Should_stop_reading_one_byte_past_the_limit()
    {
        var endless = new EndlessStream();
        (await Refused(endless, rules: FileRules.Photos with { MaxBytes = 300_000 })).Code.ShouldBe(FileErrors.TooLargeCode);
        endless.BytesRead.ShouldBe(300_001);
    }

    [Fact]
    public async Task Put_Should_refuse_a_type_the_rules_do_not_accept_or_an_unknown_content()
    {
        (await Refused(new MemoryStream(Samples.Pdf()))).Code.ShouldBe(FileErrors.TypeNotAllowedCode);
        var unknown = await Refused(new MemoryStream("<svg onload=alert(1)>"u8.ToArray()));
        unknown.Code.ShouldBe(FileErrors.TypeNotAllowedCode);
        unknown.Field.ShouldBe("");
    }

    [Fact]
    public async Task Put_Should_refuse_a_declared_type_that_disagrees_with_the_content()
        => (await Refused(new MemoryStream(Samples.Png()), "image/jpeg")).Code.ShouldBe(FileErrors.TypeMismatchCode);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("application/octet-stream")]
    [InlineData("image/WEBP; charset=binary")]
    public async Task Put_Should_take_a_missing_generic_or_differently_written_declared_type(string? declared)
        => (await Put(Samples.WebP(), declared)).ContentType.ShouldBe(FileTypes.WebP);

    [Fact]
    public async Task Open_Should_not_find_a_file_of_another_tenant()
    {
        var file = await Put(Samples.Jpeg());
        (await _lab.Files.Open(_lab.TenantB, file, Ct)).IsNone.ShouldBeTrue();
        (await _lab.Files.Delete(_lab.TenantB, file.Id, Ct)).ShouldBeFalse();
        (await _lab.Files.Open(_lab.TenantA, file, Ct)).IsSome.ShouldBeTrue();
    }

    [Fact]
    public async Task Open_Should_answer_None_When_the_header_disagrees_with_the_FileRef()
    {
        var file = await Put(Samples.Jpeg());
        (await _lab.Files.Open(_lab.TenantA, file with { Sha256 = new string('0', 64) }, Ct)).IsNone.ShouldBeTrue();
        (await _lab.Files.Open(_lab.TenantA, file with { Length = file.Length + 1 }, Ct)).IsNone.ShouldBeTrue();
        (await _lab.Files.Open(_lab.TenantA, file with { ContentType = FileTypes.Png }, Ct)).IsNone.ShouldBeTrue();
        (await _lab.Files.Open(_lab.TenantA, file with { Id = Id<IFile>.New() }, Ct)).IsNone.ShouldBeTrue();
    }

    [Fact]
    public async Task Delete_Should_remove_the_file()
    {
        var file = await Put(Samples.Jpeg());
        (await _lab.Files.Delete(_lab.TenantA, file.Id, Ct)).ShouldBeTrue();
        (await _lab.Files.Delete(_lab.TenantA, file.Id, Ct)).ShouldBeFalse();
        (await _lab.Files.Open(_lab.TenantA, file, Ct)).IsNone.ShouldBeTrue();
    }

    [Fact]
    public async Task Erasing_the_tenant_Should_make_its_files_unreadable_and_refuse_new_ones()
    {
        var file = await Put(Samples.Jpeg());
        (await _lab.Keys.EraseTenant(Lab.TenantOf(_lab.TenantA), Ct)).ShouldBeTrue();

        (await _lab.Files.Open(_lab.TenantA, file, Ct)).IsNone.ShouldBeTrue();
        var put = await _lab.Files.Put(_lab.TenantA, new MemoryStream(Samples.Jpeg()), null, FileRules.Photos, Ct);
        put.TryGetValue(out Violation? violation).ShouldBeTrue();
        var error = violation.ShouldBeOfType<Error>();
        error.Code.ShouldBe(FileErrors.TenantErasedCode);
        error.ToHttpStatusCode().ShouldBe(409);
    }

    [Fact]
    public async Task A_swapped_provider_Should_not_find_the_files_of_the_old_one()
    {
        var file = await Put(Samples.Jpeg());
        var swapped = new FileStore(new InMemoryBlobStore(), _lab.Keys, _lab.Time);
        (await swapped.Open(_lab.TenantA, file, Ct)).IsNone.ShouldBeTrue();
    }

    [Fact]
    public async Task A_file_Should_open_through_another_FileStore_over_the_same_stores()
    {
        var content = Samples.Jpeg(100_000);
        var file = await Put(content);
        var other = new FileStore(_lab.Blobs, _lab.Keys, TimeProvider.System);   // another process sharing provider and keys
        (await Samples.ReadAll((await other.Open(_lab.TenantA, file, Ct)).GetValueOrThrow())).ShouldBe(content);
    }

    [Fact]
    public async Task Put_without_a_tenant_Should_store_under_the_empty_tenant()
    {
        var hostLevel = _lab.TenantA with { Tenant = Option.None };
        var put = await _lab.Files.Put(hostLevel, new MemoryStream(Samples.Gif()), null, new FileRules { Types = [FileTypes.Gif] }, Ct);
        var file = put.GetValueOrThrow();
        (await _lab.Blobs.Open(Guid.Empty, file.Id.Value, Ct)).ShouldNotBeNull();
        (await _lab.Files.Open(hostLevel, file, Ct)).IsSome.ShouldBeTrue();
    }
}
