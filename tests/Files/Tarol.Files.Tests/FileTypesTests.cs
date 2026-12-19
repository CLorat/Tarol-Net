namespace Tarol.Files.Tests;

public sealed class FileTypesTests
{
    [Fact]
    public void Sniff_Should_recognise_every_known_type_by_its_first_bytes()
    {
        FileTypes.Sniff(Samples.Jpeg(20)).ShouldBe(FileTypes.Jpeg);
        FileTypes.Sniff(Samples.Png(20)).ShouldBe(FileTypes.Png);
        FileTypes.Sniff(Samples.WebP(20)).ShouldBe(FileTypes.WebP);
        FileTypes.Sniff(Samples.Gif(20)).ShouldBe(FileTypes.Gif);
        FileTypes.Sniff(Samples.Pdf(20)).ShouldBe(FileTypes.Pdf);
    }

    [Fact]
    public void Sniff_Should_return_null_When_the_content_is_none_of_them()
    {
        FileTypes.Sniff("<svg xmlns="u8).ShouldBeNull();
        FileTypes.Sniff("RIFF\0\0\0\0WAVE"u8).ShouldBeNull();   // a RIFF that is no WebP
        FileTypes.Sniff([0xFF, 0xD8]).ShouldBeNull();
        FileTypes.Sniff([]).ShouldBeNull();
    }

    [Fact]
    public void Normalize_Should_lowercase_and_drop_parameters()
    {
        FileTypes.Normalize(" image/JPEG; q=1").ShouldBe("image/jpeg");
        FileTypes.Normalize("application/pdf").ShouldBe("application/pdf");
    }

    [Fact]
    public void Rules_Should_refuse_types_the_content_is_not_checked_for()
    {
        Should.Throw<ArgumentException>(() => new FileRules { Types = ["image/heic"] }).Message.ShouldContain("image/heic");
        Should.Throw<ArgumentException>(() => new FileRules { Types = [] });
        Should.Throw<ArgumentOutOfRangeException>(() => new FileRules { Types = [FileTypes.Pdf], MaxBytes = 0 });
        FileRules.Photos.Types.ShouldBe([FileTypes.Jpeg, FileTypes.Png, FileTypes.WebP]);
        FileRules.Photos.MaxBytes.ShouldBe(FileRules.DefaultMaxBytes);
    }
}
