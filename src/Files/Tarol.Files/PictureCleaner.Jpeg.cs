using System.Buffers.Binary;

namespace Tarol.Files;

internal static partial class PictureCleaner
{
    // kept: the tables, the frame, the scans, JFIF (its density, without the small picture in it), Adobe (how colours are stored), the colour
    // profile. Left out: EXIF, XMP, IPTC, comments, further pictures after the end, and every other application's segment
    private static Outcome Jpeg(ReadOnlySpan<byte> file, long maxPixels, PictureBuffer output)
    {
        if (file.Length < 4 || file[0] != 0xFF || file[1] != 0xD8)
            return Outcome.Broken;
        Span<byte> jfif = stackalloc byte[18];
        var (hasJfif, hasExif, framed, scanned, turned) = (false, false, false, false, (byte)0);
        long width = 0, height = 0;
        var at = 2;
        while (true)
        {
            if (at >= file.Length || file[at] != 0xFF)
                return Outcome.Broken;
            while (at < file.Length && file[at] == 0xFF)                       // a marker may be filled up with FF
                at++;
            if (at >= file.Length)
                return Outcome.Broken;
            var marker = file[at++];
            if (marker == 0xD9)
                break;
            if (marker is 0x00 or 0x01 or (>= 0xD0 and <= 0xD8) || file.Length - at < 2)
                return Outcome.Broken;
            var length = BinaryPrimitives.ReadUInt16BigEndian(file[at..]);
            if (length < 2 || length > file.Length - at)
                return Outcome.Broken;
            var body = file.Slice(at + 2, length - 2);
            at += length;
            switch (marker)
            {
                case 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC9 or 0xCA or 0xCB:     // the frame; hierarchical ones no browser shows
                    if (framed || body.Length < 6 || body[5] is 0 or > 4 || body.Length != 6 + (3 * body[5]))
                        return Outcome.Broken;
                    framed = true;
                    (height, width) = (BinaryPrimitives.ReadUInt16BigEndian(body[1..]), BinaryPrimitives.ReadUInt16BigEndian(body[3..]));
                    if (width == 0 || height == 0)
                        return Outcome.Broken;
                    if (width * height > maxPixels)
                        return Outcome.TooManyPixels;
                    Segment(output, marker, body);
                    break;
                case 0xC4 or 0xCC or 0xDB or 0xDD:
                    Segment(output, marker, body);
                    break;
                case 0xDA:
                    if (!framed)
                        return Outcome.Broken;
                    scanned = true;
                    Segment(output, marker, body);
                    var end = at + Scan(file[at..]);
                    output.Append(file[at..end]);
                    at = end;
                    break;
                case 0xE0 when !hasJfif && body.Length >= 14 && body.StartsWith("JFIF\0"u8):
                    hasJfif = true;
                    ((ReadOnlySpan<byte>)[0xFF, 0xE0, 0, 16]).CopyTo(jfif);
                    body[..12].CopyTo(jfif[4..]);
                    jfif[16..].Clear();
                    break;
                case 0xE1 when !hasExif && body.StartsWith("Exif\0\0"u8):
                    hasExif = true;
                    turned = Orientation(body[6..]);
                    break;
                case 0xE2 when body.StartsWith("ICC_PROFILE\0"u8):
                    Segment(output, marker, body);
                    break;
                case 0xEE when body.Length >= 12 && body.StartsWith("Adobe"u8):
                    Segment(output, marker, body[..12]);
                    break;
                case >= 0xE0 and <= 0xEF or 0xFE:
                    break;
                default:
                    return Outcome.Broken;
            }
        }

        if (!scanned)
            return Outcome.Broken;
        output.Append([0xFF, 0xD9]);
        if (turned != 0)
        {
            Span<byte> exif = stackalloc byte[10 + ExifLength];
            ((ReadOnlySpan<byte>)[0xFF, 0xE1, 0, 8 + ExifLength]).CopyTo(exif);
            "Exif\0\0"u8.CopyTo(exif[4..]);
            WriteExif(exif[10..], turned);
            output.Prepend(exif);
        }

        if (hasJfif)
            output.Prepend(jfif);
        output.Prepend([0xFF, 0xD8]);
        output.Size = Shown(width, height, turned);
        return Outcome.Done;
    }

    private static void Segment(PictureBuffer output, byte marker, ReadOnlySpan<byte> body)
    {
        var target = output.Append(4 + body.Length);
        target[0] = 0xFF;
        target[1] = marker;
        BinaryPrimitives.WriteUInt16BigEndian(target[2..], (ushort)(body.Length + 2));
        body.CopyTo(target[4..]);
    }

    /// <summary>How long a scan's compressed bytes are: up to the next marker that is no restart (FF 00 is a byte FF of the picture).</summary>
    private static int Scan(ReadOnlySpan<byte> bytes)
    {
        var at = 0;
        while (true)
        {
            var next = bytes[at..].IndexOf((byte)0xFF);
            if (next < 0 || at + next + 1 >= bytes.Length)
                return bytes.Length;
            at += next;
            if (bytes[at + 1] is not (0x00 or (>= 0xD0 and <= 0xD7)))
                return at;
            at += 2;
        }
    }
}
