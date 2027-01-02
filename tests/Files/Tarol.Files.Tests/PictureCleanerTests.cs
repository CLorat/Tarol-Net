using System.Buffers.Binary;
using System.Text;
using Tarol.Results;

namespace Tarol.Files.Tests;

/// <summary>Pictures are limited and cleaned by reading their files, never by unpacking them (<see cref="FileRules.Picture"/>).</summary>
public sealed class PictureCleanerTests
{
    private const int Pixels = 24 * 16;

    private static readonly Dictionary<string, byte[]> Samples = new(StringComparer.Ordinal)
    {
        [nameof(Pictures.Jpeg)] = Pictures.Jpeg,
        [nameof(Pictures.ProgressiveJpeg)] = Pictures.ProgressiveJpeg,
        [nameof(Pictures.Png)] = Pictures.Png,
        [nameof(Pictures.AnimatedPng)] = Pictures.AnimatedPng,
        [nameof(Pictures.WebP)] = Pictures.WebP,
        [nameof(Pictures.LosslessWebP)] = Pictures.LosslessWebP,
        [nameof(Pictures.AnimatedWebP)] = Pictures.AnimatedWebP,
        [nameof(Pictures.SimpleWebP)] = Pictures.SimpleWebP,
    };

    public static TheoryData<string> Names => [.. Samples.Keys];

    /// <summary>The cleaned picture, or the code of the refusal.</summary>
    private static (byte[]? Picture, string? Refused) Clean(ReadOnlySpan<byte> file, long maxPixels = PictureRules.DefaultMaxPixels)
    {
        using var output = new PictureBuffer(file.Length);
        var refused = PictureCleaner.Clean(FileTypes.Sniff(file[..Math.Min(file.Length, FileTypes.SniffLength)])!, file, new PictureRules { MaxPixels = maxPixels }, output);
        return refused is null ? (output.Memory.ToArray(), null) : (null, refused.ShouldBeOfType<Invalid>().Errors.ShouldHaveSingleItem().Code);
    }

    /// <summary>The size a cleaned picture is stored with: the same before it is cleaned, and of what was cleaned.</summary>
    private static PictureSize Sizes(ReadOnlySpan<byte> file)
    {
        using var output = new PictureBuffer(file.Length);
        var type = FileTypes.Sniff(file[..Math.Min(file.Length, FileTypes.SniffLength)])!;
        PictureCleaner.Clean(type, file, new PictureRules(), output).ShouldBeNull();
        Measure(type, file).ShouldBe(output.Size);
        Measure(type, output.Memory.Span).ShouldBe(output.Size);
        return output.Size.ShouldNotBeNull();
    }

    /// <summary>What a picture is made of: marker, chunk or frame names, in order.</summary>
    private static List<string> Pieces(ReadOnlySpan<byte> file)
    {
        var pieces = new List<string>();
        if (file[0] == 0xFF)
        {
            for (var at = 2; file[at + 1] != 0xD9;)
            {
                var marker = file[at + 1];
                pieces.Add(marker.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
                at += 2 + BinaryPrimitives.ReadUInt16BigEndian(file[(at + 2)..]);
                while (marker == 0xDA && (file[at] != 0xFF || file[at + 1] is 0 or (>= 0xD0 and <= 0xD7)))
                    at++;
            }
        }
        else if (file[0] == 0x89)
        {
            for (var at = 8; at < file.Length; at += 12 + (int)BinaryPrimitives.ReadUInt32BigEndian(file[at..]))
                pieces.Add(Encoding.ASCII.GetString(file.Slice(at + 4, 4)));
        }
        else
        {
            BinaryPrimitives.ReadUInt32LittleEndian(file[4..]).ShouldBe((uint)file.Length - 8);
            for (var at = 12; at < file.Length;)
            {
                var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(file[(at + 4)..]);
                pieces.Add(Encoding.ASCII.GetString(file.Slice(at, 4)));
                at += 8 + length + (length & 1);
            }
        }

        return pieces;
    }

    [Theory]
    [InlineData(nameof(Pictures.Jpeg), "E0 E1 DB DB C0 C4 C4 C4 C4 DA")]
    [InlineData(nameof(Pictures.Png), "IHDR eXIf pHYs IDAT IEND")]
    [InlineData(nameof(Pictures.WebP), "VP8X ALPH VP8  EXIF")]
    [InlineData(nameof(Pictures.LosslessWebP), "VP8X VP8L EXIF")]
    [InlineData(nameof(Pictures.AnimatedWebP), "VP8X ANIM ANMF ANMF EXIF")]
    [InlineData(nameof(Pictures.SimpleWebP), "VP8 ")]
    public void Only_the_pieces_that_draw_the_picture_and_its_turning_Should_be_left(string name, string pieces)
    {
        var (picture, refused) = Clean(Samples[name]);
        refused.ShouldBeNull();
        string.Join(' ', Pieces(picture)).ShouldBe(pieces);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void The_camera_s_data_and_what_follows_the_end_Should_be_gone(string name)
    {
        var (picture, _) = Clean(Samples[name]);
        picture.ShouldNotBeNull();
        foreach (var secret in (string[])["Secret", "secret", "2026:12:31", "Exif\0\0MM"])
            picture.AsSpan().IndexOf(Encoding.ASCII.GetBytes(secret)).ShouldBe(-1);
        picture.Length.ShouldBeLessThanOrEqualTo(Samples[name].Length);
        FileTypes.Sniff(picture).ShouldBe(FileTypes.Sniff(Samples[name]));
    }

    [Fact]
    public void The_samples_Should_hold_what_has_to_go()                       // else the test above proves nothing
    {
        foreach (var name in (string[])[nameof(Pictures.Jpeg), nameof(Pictures.ProgressiveJpeg), nameof(Pictures.Png), nameof(Pictures.WebP), nameof(Pictures.LosslessWebP), nameof(Pictures.AnimatedWebP)])
            Samples[name].AsSpan().IndexOf("SecretMaker"u8).ShouldBePositive();
        Pieces(Pictures.Png.AsSpan(0, Pictures.Png.Length - "SecretTrailer".Length)).ShouldBeSubsetOf(["IHDR", "tEXt", "zTXt", "iTXt", "tIME", "eXIf", "pHYs", "IDAT", "IEND"]);
    }

    [Fact]
    public void The_compressed_picture_Should_be_the_same_bytes()
    {
        static byte[] Jpeg(byte[] file) => file[file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xDA])..(file.AsSpan().LastIndexOf((ReadOnlySpan<byte>)[0xFF, 0xD9]) + 2)];
        static byte[] After(byte[] file, string chunk) => file[file.AsSpan().IndexOf(Encoding.ASCII.GetBytes(chunk))..];

        foreach (var file in (byte[][])[Pictures.Jpeg, Pictures.ProgressiveJpeg])
            Jpeg(Clean(file).Picture!).ShouldBe(Jpeg(file));
        After(Clean(Pictures.Png).Picture!, "IDAT").ShouldBe(After(Pictures.Png, "IDAT")[..^"SecretTrailer".Length]);
        Clean(Pictures.SimpleWebP).Picture.ShouldBe(Pictures.SimpleWebP);
        var alpha = After(Pictures.WebP, "ALPH");
        After(Clean(Pictures.WebP).Picture!, "ALPH").AsSpan().StartsWith(alpha.AsSpan(0, alpha.AsSpan().IndexOf("EXIF"u8))).ShouldBeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public void The_turning_Should_stay_and_nothing_else_of_the_EXIF(int turned)
    {
        foreach (var little in (bool[])[false, true])
        {
            var exif = Exif(little, turned);
            byte[] jpeg = [.. Pictures.Jpeg[..2], 0xFF, 0xE1, 0, (byte)(exif.Length + 8), .. "Exif\0\0"u8, .. exif, .. Clean(Pictures.Jpeg).Picture![(2 + 18 + 36)..]];
            var clean = Clean(jpeg).Picture!;
            var at = clean.AsSpan().IndexOf("Exif\0\0"u8);
            Sizes(jpeg).ShouldBe(turned is >= 5 and <= 8 ? new PictureSize(16, 24) : new PictureSize(24, 16));   // 5 to 8 lie on their side
            if (turned is 1 or 9)
                at.ShouldBe(-1);                                               // upright, or no turning at all: nothing to say
            else
                clean[(at + 6)..(at + 32)].ShouldBe(Exif(true, turned));
        }

        // a list of one entry, the orientation, as every reader of EXIF expects it
        static byte[] Exif(bool little, int turned) => little
            ? [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, (byte)turned, 0, 0, 0, 0, 0, 0, 0]
            : [(byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 1, 1, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)turned, 0, 0, 0, 0, 0, 0];
    }

    // as Chromium, Firefox and WebKit show them; WebKit on Linux doesn't turn the PNG, and none of the three turns a WebP
    [Theory]
    [InlineData(nameof(Pictures.Jpeg), 16, 24)]
    [InlineData(nameof(Pictures.ProgressiveJpeg), 16, 24)]
    [InlineData(nameof(Pictures.Png), 16, 24)]
    [InlineData(nameof(Pictures.AnimatedPng), 24, 16)]
    [InlineData(nameof(Pictures.WebP), 24, 16)]
    [InlineData(nameof(Pictures.LosslessWebP), 24, 16)]
    [InlineData(nameof(Pictures.AnimatedWebP), 24, 16)]
    [InlineData(nameof(Pictures.SimpleWebP), 24, 16)]
    public void The_size_Should_be_the_one_a_browser_shows(string name, int width, int height)
        => Sizes(Samples[name]).ShouldBe(new PictureSize(width, height));

    [Fact]
    public void A_turning_behind_a_PNG_s_picture_Should_not_count()            // no browser turns it, so the cleaned one mustn't turn either
    {
        var png = Clean(Pictures.Png).Picture!;
        var exif = png.AsSpan(png.AsSpan().IndexOf("eXIf"u8) - 4, 12 + 26).ToArray();
        byte[] late = [.. png[..33], .. png[(33 + exif.Length)..^12], .. exif, .. png[^12..]];
        Pieces(late).ShouldBe(["IHDR", "pHYs", "IDAT", "eXIf", "IEND"]);
        Sizes(png).ShouldBe(new PictureSize(16, 24));
        Sizes(late).ShouldBe(new PictureSize(24, 16));
        Pieces(Clean(late).Picture!).ShouldBe(["IHDR", "pHYs", "IDAT", "IEND"]);
    }

    [Fact]
    public void A_picture_too_large_to_be_cleaned_Should_still_be_measured()
    {
        var jpeg = Pictures.Jpeg.ToArray();
        var frame = jpeg.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        ((ReadOnlySpan<byte>)[0xFF, 0xFF, 0xFF, 0xFE]).CopyTo(jpeg.AsSpan(frame + 5));
        Measure(FileTypes.Jpeg, jpeg).ShouldBe(new PictureSize(65_535, 65_534));
        Measure(FileTypes.Jpeg, jpeg.AsSpan(0, 500)).ShouldBeNull();
        Measure(FileTypes.Pdf, Tests.Samples.Pdf()).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void More_pixels_than_allowed_Should_be_refused_by_the_file_s_own_words(string name)
    {
        var drawn = name switch { nameof(Pictures.AnimatedPng) => 3 * Pixels, nameof(Pictures.AnimatedWebP) => 2 * Pixels, _ => Pixels };
        // later frames may be smaller than the picture: the limit counts what the file says
        Clean(Samples[name], drawn).Refused.ShouldBeNull();
        Clean(Samples[name], Pixels - 1).Refused.ShouldBe(FileErrors.TooManyPixelsCode);
        if (drawn > Pixels)
            Clean(Samples[name], Pixels).Refused.ShouldBe(FileErrors.TooManyPixelsCode);
    }

    [Fact]
    public void A_small_file_that_names_billions_of_pixels_Should_be_refused()
    {
        var jpeg = Pictures.Jpeg.ToArray();
        var frame = jpeg.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        jpeg.AsSpan(frame + 5, 4).Fill(0xFF);                                  // 65,535 × 65,535
        Clean(jpeg).Refused.ShouldBe(FileErrors.TooManyPixelsCode);

        var webp = Pictures.WebP.ToArray();
        webp.AsSpan(24, 6).Fill(0xFF);                                         // 16,777,216 × 16,777,216
        Clean(webp).Refused.ShouldBe(FileErrors.TooManyPixelsCode);

        var simple = Pictures.SimpleWebP.ToArray();
        simple.AsSpan(26, 4).Fill(0xFF);                                       // 16,383 × 16,383
        Clean(simple).Refused.ShouldBe(FileErrors.TooManyPixelsCode);

        ReadOnlySpan<byte> wide = [0x89, .. "PNG\r\n\x1A\n\0\0\0\x0DIHDR"u8, 0x7F, 0xFF, 0xFF, 0xFF, 0x7F, 0xFF, 0xFF, 0xFF, 8, 2, 0, 0, 0];
        Clean([.. wide, .. Crc(wide[12..]), .. new byte[12]]).Refused.ShouldBe(FileErrors.TooManyPixelsCode);
    }

    private static byte[] Crc(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }

        var result = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(result, ~crc);
        return result;
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_picture_cut_anywhere_Should_be_refused(string name)
    {
        var file = Samples[name].AsSpan();
        if (file.EndsWith("SecretTrailer"u8))
            file = file[..^"SecretTrailer".Length];
        Clean(file).Refused.ShouldBeNull();
        for (var length = FileTypes.SniffLength; length < file.Length; length++)
            Clean(file[..length]).Refused.ShouldBe(FileErrors.PictureBrokenCode, $"{name} cut after {length} bytes");
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Damaged_pictures_Should_be_refused_or_come_out_clean_and_never_throw(string name)
    {
        var random = new Random(17);
        var (accepted, refused) = (0, 0);
        for (var run = 0; run < 20_000; run++)
        {
            var file = Samples[name].ToArray();
            for (var hit = random.Next(1, 6); hit > 0; hit--)
                file[random.Next(FileTypes.SniffLength, file.Length)] = (byte)(random.Next(4) switch { 0 => 0xFF, 1 => 0, 2 => random.Next(0xC0, 0x100), _ => random.Next(256) });
            if (random.Next(8) == 0)                                           // and pieces out of place
                random.NextBytes(file.AsSpan(random.Next(FileTypes.SniffLength, file.Length)));
            if (file[0] == 0x89 && run % 4 != 0)
                Resum(file);                                                   // a PNG's checksums would find nearly every damage first
            var (picture, code) = Clean(file);
            if (picture is null)
            {
                refused++;
                code.ShouldBeOneOf(FileErrors.PictureBrokenCode, FileErrors.TooManyPixelsCode);
                continue;
            }

            accepted++;
            picture.Length.ShouldBeLessThanOrEqualTo(file.Length + 64);
            picture.AsSpan().SequenceEqual(Clean(picture).Picture).ShouldBeTrue();   // it reads again, and there is nothing more to remove
        }

        refused.ShouldBePositive();
        accepted.ShouldBePositive();

        static void Resum(Span<byte> png)
        {
            for (var at = 8; at + 12 <= png.Length;)
            {
                var length = BinaryPrimitives.ReadUInt32BigEndian(png[at..]);
                if (length > png.Length - at - 12)
                    return;
                Crc(png.Slice(at + 4, (int)length + 4)).CopyTo(png[(at + 8 + (int)length)..]);
                at += 12 + (int)length;
            }
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Cleaning_twice_Should_change_nothing_more(string name)
    {
        var once = Clean(Samples[name]).Picture!;
        Clean(once).Picture.ShouldBe(once);
    }

    private static byte[] Hostile(string what)
    {
        const int size = 10 * 1024 * 1024;
        static byte[] Filled(ReadOnlySpan<byte> head, ReadOnlySpan<byte> piece, int from = -1)
        {
            var file = new byte[size];
            head.CopyTo(file);
            for (var at = head.Length; at + piece.Length <= size; at += piece.Length)
                piece.CopyTo(file.AsSpan(at));
            if (from >= 0)
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(from), size - 8);
            return file;
        }

        var jpeg = Clean(Pictures.Jpeg).Picture!.AsSpan()[..^2];
        ReadOnlySpan<byte> png = Pictures.Png.AsSpan(0, 33);
        ReadOnlySpan<byte> empty = [0, 0, 0, 0, .. "teSt"u8];
        return what switch
        {
            "a JPEG of fill bytes" => Filled([0xFF, 0xD8], [0xFF]),
            "a JPEG of empty comments" => Filled([0xFF, 0xD8], [0xFF, 0xFE, 0, 2]),
            "a JPEG of empty tables" => Filled([0xFF, 0xD8], [0xFF, 0xC4, 0, 2]),
            "a JPEG of restart marks" => Filled(jpeg, [0xFF, 0xD0]),
            "a JPEG of empty scans" => Filled(jpeg, [0xFF, 0xDA, 0, 2]),
            "a PNG of empty chunks" => Filled(png, [.. empty, .. Crc(empty[4..])]),
            _ => Filled(Pictures.WebP.AsSpan(0, 30), "teSt\0\0\0\0"u8, 4),
        };
    }

    [Theory]
    [InlineData("a JPEG of fill bytes")]
    [InlineData("a JPEG of empty comments")]
    [InlineData("a JPEG of empty tables")]
    [InlineData("a JPEG of restart marks")]
    [InlineData("a JPEG of empty scans")]
    [InlineData("a PNG of empty chunks")]
    [InlineData("a WebP of empty chunks")]
    public void A_large_file_of_nothing_Should_cost_one_pass_and_no_memory(string what)
    {
        var file = Hostile(what);
        using var output = new PictureBuffer(file.Length);
        var type = FileTypes.Sniff(file.AsSpan(0, FileTypes.SniffLength))!;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        PictureCleaner.Clean(type, file, new PictureRules(), output).ShouldNotBeNull(what);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), what);         // far less; quadratic work would take hours
        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBeLessThan(64 * 1024, what);
    }

    [Fact]
    public void A_changed_byte_in_a_PNG_Should_be_found_by_its_checksum()
    {
        foreach (var chunk in (string[])["IHDR", "pHYs", "IDAT", "tEXt"])
        {
            var png = Pictures.Png.ToArray();
            png[png.AsSpan().IndexOf(Encoding.ASCII.GetBytes(chunk)) + 7] ^= 1;
            Clean(png).Refused.ShouldBe(FileErrors.PictureBrokenCode, chunk);
        }
    }

    [Fact]
    public void Two_frames_or_a_picture_outside_its_canvas_Should_be_refused()
    {
        var jpeg = Clean(Pictures.Jpeg).Picture!;
        var frame = jpeg.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        var length = 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(frame + 2));
        Clean([.. jpeg[..frame], .. jpeg[frame..(frame + length)], .. jpeg[frame..]]).Refused.ShouldBe(FileErrors.PictureBrokenCode);

        var webp = Pictures.LosslessWebP.ToArray();
        webp[24]++;                                                            // the canvas says 25 pixels, the picture in it 24
        Clean(webp).Refused.ShouldBe(FileErrors.PictureBrokenCode);

        var moved = Pictures.AnimatedWebP.ToArray();
        moved[moved.AsSpan().IndexOf("ANMF"u8) + 8]++;                         // a frame two pixels to the right
        Clean(moved).Refused.ShouldBe(FileErrors.PictureBrokenCode);
    }

    [Fact]
    public void An_animation_s_frame_with_a_larger_picture_in_it_Should_be_refused()
    {
        // both kinds of picture, of the frame's 24 × 16 pixels and of 16,383 × 16,383, which the pixel limit would not see
        Clean(Framing("VP8 "u8, [0x9D, 0x01, 0x2A, 24, 0, 16, 0], 3)).Refused.ShouldBeNull();
        Clean(Framing("VP8 "u8, [0x9D, 0x01, 0x2A, 0xFF, 0x3F, 0xFF, 0x3F], 3)).Refused.ShouldBe(FileErrors.PictureBrokenCode);
        Clean(Framing("VP8L"u8, [0x2F, 23, 0xC0, 3, 0], 0)).Refused.ShouldBeNull();
        Clean(Framing("VP8L"u8, [0x2F, 0xFE, 0xBF, 0xFF, 0x0F], 0)).Refused.ShouldBe(FileErrors.PictureBrokenCode);

        static byte[] Framing(ReadOnlySpan<byte> type, ReadOnlySpan<byte> size, int at)
        {
            var file = Pictures.AnimatedWebP.ToArray();
            var picture = file.AsSpan(file.AsSpan().IndexOf("VP8 "u8));
            type.CopyTo(picture);
            size.CopyTo(picture[(8 + at)..]);
            return file;
        }
    }

    [Fact]
    public void The_colour_profile_Should_stay()
    {
        var jpeg = Clean(Pictures.Jpeg).Picture!;
        byte[] profile = [0xFF, 0xE2, 0, 18, .. "ICC_PROFILE\0"u8, 1, 1, 7, 7];
        byte[] several = [0xFF, 0xE2, 0, 8, .. "MPF\0"u8, 7, 7];                 // further pictures: gone
        Clean([.. jpeg[..2], .. profile, .. several, .. jpeg[2..]]).Picture!.AsSpan().IndexOf(profile).ShouldBePositive();
        Clean([.. jpeg[..2], .. profile, .. several, .. jpeg[2..]]).Picture!.AsSpan().IndexOf("MPF"u8).ShouldBe(-1);
    }

    [Fact]
    public async Task Put_Should_store_the_cleaned_picture_with_its_own_length_and_hash()
    {
        using var lab = new Lab();
        var ct = TestContext.Current.CancellationToken;
        var stored = (await lab.Files.Put(lab.TenantA, new MemoryStream(Pictures.Jpeg), "image/jpeg", FileRules.Pictures, ct)).GetValueOrThrow();
        var expected = Clean(Pictures.Jpeg).Picture!;
        stored.Length.ShouldBe(expected.Length);
        stored.Sha256.ShouldBe(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(expected)));
        (await Tests.Samples.ReadAll((await lab.Files.Open(lab.TenantA, stored, ct)).GetValueOrThrow())).ShouldBe(expected);

        var refused = await lab.Files.Put(lab.TenantA, new MemoryStream(Pictures.Jpeg[..500]), "image/jpeg", FileRules.Pictures, ct);
        refused.TryGetValue(out Violation? broken).ShouldBeTrue();
        broken.ShouldBeOfType<Invalid>().Errors.ShouldHaveSingleItem().Code.ShouldBe(FileErrors.PictureBrokenCode);
        lab.Blobs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Without_Picture_a_file_Should_be_stored_as_it_came()
    {
        using var lab = new Lab();
        var ct = TestContext.Current.CancellationToken;
        (await lab.Files.Put(lab.TenantA, new MemoryStream(Pictures.Jpeg), null, FileRules.Photos, ct)).GetValueOrThrow().Length.ShouldBe(Pictures.Jpeg.Length);
        var pdf = Tests.Samples.Pdf();
        (await lab.Files.Put(lab.TenantA, new MemoryStream(pdf), null, new FileRules { Types = [FileTypes.Pdf], Picture = new() }, ct)).GetValueOrThrow().Length.ShouldBe(pdf.Length);
    }

    [Fact]
    public void Rules_Should_refuse_a_GIF_with_Picture_and_a_limit_below_one()
    {
        Should.Throw<ArgumentException>(() => new FileRules { Types = [FileTypes.Gif], Picture = new() }).Message.ShouldContain("image/gif");
        Should.Throw<ArgumentException>(() => FileRules.Pictures with { Types = [FileTypes.Gif] });
        Should.Throw<ArgumentOutOfRangeException>(() => new PictureRules { MaxPixels = 0 });
        FileRules.Photos.Picture.ShouldBeNull();
        FileRules.Pictures.Picture!.MaxPixels.ShouldBe(25_000_000);
    }

    private static PictureSize? Measure(string type, ReadOnlySpan<byte> file)
    {
        using var unused = new PictureBuffer(file.Length);
        return PictureCleaner.Measure(type, file, unused);
    }
}
