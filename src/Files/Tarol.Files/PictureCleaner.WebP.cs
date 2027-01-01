using System.Buffers.Binary;

namespace Tarol.Files;

internal static partial class PictureCleaner
{
    private const byte Animated = 0x02, HasExif = 0x08, Transparent = 0x10, HasProfile = 0x20;

    // kept: the picture, its transparency, its colour profile and an animation's frames. Left out: EXIF but the turning, XMP, unknown
    // chunks, and what follows the end
    private static Outcome WebP(ReadOnlySpan<byte> file, long maxPixels, PictureBuffer output)
    {
        if (file.Length < 20 || !file.StartsWith("RIFF"u8) || !file[8..].StartsWith("WEBP"u8))
            return Outcome.Broken;
        var size = BinaryPrimitives.ReadUInt32LittleEndian(file[4..]);
        if (size > file.Length - 8 || size < 12)
            return Outcome.Broken;
        var rest = file[12..(int)(size + 8)];
        if (!Next(ref rest, out var type, out var body))
            return Outcome.Broken;
        if (!type.SequenceEqual("VP8X"u8))                                     // the simple form: one picture and nothing else
        {
            if (Dimensions(type, body) is not { } simple)
                return Outcome.Broken;
            if (simple.Width * simple.Height > maxPixels)
                return Outcome.TooManyPixels;
            Chunk(output, type, body);
            Riff(output);
            output.Size = new PictureSize((int)simple.Width, (int)simple.Height);
            return Outcome.Done;
        }

        if (body.Length != 10)
            return Outcome.Broken;
        var flags = body[0];
        var canvas = (Width: Triple(body[4..]) + 1L, Height: Triple(body[7..]) + 1L);
        if (canvas.Width * canvas.Height > maxPixels)
            return Outcome.TooManyPixels;
        var animated = (flags & Animated) != 0;
        var (profiled, hasAnim, hasAlpha, pictured, hasExif, turned, framed) = (false, false, false, false, false, (byte)0, 0L);
        while (!rest.IsEmpty)
        {
            if (!Next(ref rest, out type, out body))
                return Outcome.Broken;
            if (type.SequenceEqual("ICCP"u8))
            {
                if (profiled || hasAnim || hasAlpha || pictured)
                    return Outcome.Broken;
                profiled = true;
                Chunk(output, type, body);
            }
            else if (type.SequenceEqual("ANIM"u8))
            {
                if (!animated || hasAnim || body.Length != 6)
                    return Outcome.Broken;
                hasAnim = true;
                Chunk(output, type, body);
            }
            else if (type.SequenceEqual("ANMF"u8))
            {
                if (!hasAnim || body.Length < 16)
                    return Outcome.Broken;
                var frame = (Width: Triple(body[6..]) + 1L, Height: Triple(body[9..]) + 1L);
                if ((2L * Triple(body)) + frame.Width > canvas.Width || (2L * Triple(body[3..])) + frame.Height > canvas.Height)
                    return Outcome.Broken;
                framed += frame.Width * frame.Height;
                if (framed > maxPixels)
                    return Outcome.TooManyPixels;
                if (!Frame(output, body, frame))
                    return Outcome.Broken;
                pictured = true;
            }
            else if (type.SequenceEqual("ALPH"u8))
            {
                if (animated || hasAlpha || pictured)
                    return Outcome.Broken;
                hasAlpha = true;
                Chunk(output, type, body);
            }
            else if (Dimensions(type, body) is { } still)
            {
                if (animated || pictured || still != canvas)
                    return Outcome.Broken;
                pictured = true;
                Chunk(output, type, body);
            }
            else if (type.SequenceEqual("VP8 "u8) || type.SequenceEqual("VP8L"u8) || type.SequenceEqual("VP8X"u8))
            {
                return Outcome.Broken;
            }
            else if (type.SequenceEqual("EXIF"u8) && !hasExif)
            {
                hasExif = true;
                if ((flags & HasExif) != 0)                                    // without the flag no viewer looks at it
                    turned = Orientation(body.StartsWith("Exif\0\0"u8) ? body[6..] : body);
            }
        }

        if (!pictured)
            return Outcome.Broken;
        if (turned != 0)
        {
            Span<byte> exif = stackalloc byte[ExifLength];
            WriteExif(exif, turned);
            Chunk(output, "EXIF"u8, exif);
        }

        Span<byte> head = stackalloc byte[18];
        head.Clear();
        "VP8X"u8.CopyTo(head);
        head[4] = 10;
        head[8] = (byte)((flags & (Animated | Transparent)) | (profiled ? HasProfile : 0) | (turned != 0 ? HasExif : 0));
        file.Slice(24, 6).CopyTo(head[12..]);                                  // the canvas
        output.Prepend(head);
        Riff(output);
        output.Size = new PictureSize((int)canvas.Width, (int)canvas.Height);   // no browser turns a WebP; other programs do, so the turning stays
        return Outcome.Done;
    }

    /// <summary>A frame of an animation: its place, its time and its picture.</summary>
    private static bool Frame(PictureBuffer output, ReadOnlySpan<byte> frame, (long Width, long Height) size)
    {
        var start = output.Length;
        var head = output.Append(8 + 16);
        "ANMF"u8.CopyTo(head);
        frame[..16].CopyTo(head[8..]);
        var (hasAlpha, pictured) = (false, false);
        var rest = frame[16..];
        while (!rest.IsEmpty)
        {
            if (!Next(ref rest, out var type, out var body))
                return false;
            if (type.SequenceEqual("ALPH"u8) && !hasAlpha && !pictured)
            {
                hasAlpha = true;
                Chunk(output, type, body);
            }
            else if (Dimensions(type, body) is { } picture)
            {
                if (pictured || picture != size)
                    return false;
                pictured = true;
                Chunk(output, type, body);
            }
            else if (type.SequenceEqual("VP8 "u8) || type.SequenceEqual("VP8L"u8) || type.SequenceEqual("ALPH"u8))
            {
                return false;
            }
        }

        BinaryPrimitives.WriteUInt32LittleEndian(output.Written(start)[4..], (uint)(output.Length - start - 8));
        return pictured;
    }

    /// <summary>The size a picture's own first bytes name, or <see langword="null"/> when it is none.</summary>
    private static (long Width, long Height)? Dimensions(ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        if (type.SequenceEqual("VP8 "u8))
        {
            if (body.Length < 10 || (body[0] & 1) != 0 || body[3] != 0x9D || body[4] != 0x01 || body[5] != 0x2A)
                return null;
            var (width, height) = (BinaryPrimitives.ReadUInt16LittleEndian(body[6..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(body[8..]) & 0x3FFF);
            return width == 0 || height == 0 ? null : (width, height);
        }

        if (!type.SequenceEqual("VP8L"u8) || body.Length < 5 || body[0] != 0x2F)
            return null;
        var bits = BinaryPrimitives.ReadUInt32LittleEndian(body[1..]);
        return ((bits & 0x3FFF) + 1, ((bits >> 14) & 0x3FFF) + 1);
    }

    private static bool Next(ref ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> type, out ReadOnlySpan<byte> body)
    {
        type = body = default;
        if (rest.Length < 8)
            return false;
        var length = BinaryPrimitives.ReadUInt32LittleEndian(rest[4..]);
        if (length > rest.Length - 8)
            return false;
        type = rest[..4];
        body = rest.Slice(8, (int)length);
        rest = rest[Math.Min(rest.Length, 8 + (int)length + (int)(length & 1))..];   // some writers leave the last fill byte out
        return true;
    }

    private static void Chunk(PictureBuffer output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        var target = output.Append(8 + body.Length + (body.Length & 1));
        type.CopyTo(target);
        BinaryPrimitives.WriteUInt32LittleEndian(target[4..], (uint)body.Length);
        body.CopyTo(target[8..]);
        if ((body.Length & 1) != 0)
            target[^1] = 0;
    }

    private static void Riff(PictureBuffer output)
    {
        Span<byte> riff = stackalloc byte[12];
        "RIFF"u8.CopyTo(riff);
        BinaryPrimitives.WriteUInt32LittleEndian(riff[4..], (uint)(output.Length + 4));
        "WEBP"u8.CopyTo(riff[8..]);
        output.Prepend(riff);
    }

    private static int Triple(ReadOnlySpan<byte> bytes) => bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
}
