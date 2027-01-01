using System.Buffers.Binary;

namespace Tarol.Files;

internal static partial class PictureCleaner
{
    private const int PngSignature = 8;

    // kept: the picture, its transparency, colours, density and an animation's frames. Left out: text, times, EXIF but the turning,
    // every other additional chunk, and what follows the end
    private static Outcome Png(ReadOnlySpan<byte> file, long maxPixels, PictureBuffer output)
    {
        const int header = 8 + 13 + 4;
        if (file.Length < PngSignature + header || !file[PngSignature..].StartsWith("\0\0\0\x0DIHDR"u8))
            return Outcome.Broken;
        Span<byte> exif = stackalloc byte[12 + ExifLength];
        var at = PngSignature;
        long width = 0, height = 0, framed = 0;
        var (pictured, hasExif, turned) = (false, false, (byte)0);
        while (true)
        {
            if (file.Length - at < 12)
                return Outcome.Broken;
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            if (length > file.Length - at - 12)
                return Outcome.Broken;
            var chunk = file.Slice(at, (int)length + 12);
            var body = chunk[8..^4];
            if (Crc(chunk[4..^4]) != BinaryPrimitives.ReadUInt32BigEndian(chunk[^4..]))
                return Outcome.Broken;
            var first = at == PngSignature;
            at += chunk.Length;
            switch (BinaryPrimitives.ReadUInt32BigEndian(chunk[4..]))
            {
                case 0x49484452 when first:                                    // IHDR, written at the end: the turning goes behind it
                    (width, height) = (BinaryPrimitives.ReadUInt32BigEndian(body), BinaryPrimitives.ReadUInt32BigEndian(body[4..]));
                    if (width is 0 or > int.MaxValue || height is 0 or > int.MaxValue || !ValidDepth(body[8], body[9]) || body[10] != 0 || body[11] != 0 || body[12] > 1)
                        return Outcome.Broken;
                    if (width * height > maxPixels)
                        return Outcome.TooManyPixels;
                    break;
                case 0x6663544C:                                               // fcTL: one frame of an animation
                    if (body.Length != 26)
                        return Outcome.Broken;
                    long w = BinaryPrimitives.ReadUInt32BigEndian(body[4..]), h = BinaryPrimitives.ReadUInt32BigEndian(body[8..]);
                    if (w == 0 || h == 0 || w + BinaryPrimitives.ReadUInt32BigEndian(body[12..]) > width || h + BinaryPrimitives.ReadUInt32BigEndian(body[16..]) > height)
                        return Outcome.Broken;
                    framed += w * h;
                    if (framed > maxPixels)
                        return Outcome.TooManyPixels;
                    output.Append(chunk);
                    break;
                case 0x49444154:                                               // IDAT
                    pictured = true;
                    output.Append(chunk);
                    break;
                case 0x504C5445 or 0x74524E53 or 0x6348524D or 0x67414D41      // PLTE tRNS cHRM gAMA
                    or 0x69434350 or 0x73424954 or 0x73524742 or 0x63494350    // iCCP sBIT sRGB cICP
                    or 0x6D444356 or 0x634C4C49 or 0x624B4744 or 0x70485973    // mDCV cLLI bKGD pHYs
                    or 0x6163544C or 0x66644154:                               // acTL fdAT
                    output.Append(chunk);
                    break;
                case 0x65584966:                                               // eXIf
                    if (!hasExif && !pictured)                                 // no browser looks behind the picture for it
                        turned = Orientation(body);
                    hasExif = true;
                    break;
                case 0x49454E44 when body.IsEmpty:                             // IEND
                    if (!pictured)
                        return Outcome.Broken;
                    output.Append(chunk);
                    if (turned != 0)
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(exif, ExifLength);
                        "eXIf"u8.CopyTo(exif[4..]);
                        WriteExif(exif[8..], turned);
                        BinaryPrimitives.WriteUInt32BigEndian(exif[^4..], Crc(exif[4..^4]));
                        output.Prepend(exif);
                    }

                    output.Prepend(file[..(PngSignature + header)]);
                    output.Size = Shown(width, height, turned);
                    return Outcome.Done;
                default:
                    if ((chunk[4] & 0x20) == 0)                                // a capital: the picture can't be drawn without it
                        return Outcome.Broken;
                    break;
            }
        }
    }

    private static bool ValidDepth(byte depth, byte colour) => colour switch
    {
        0 => depth is 1 or 2 or 4 or 8 or 16,
        3 => depth is 1 or 2 or 4 or 8,
        2 or 4 or 6 => depth is 8 or 16,
        _ => false,
    };

    private static readonly uint[] CrcTable = CreateCrcTable();

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
            table[i] = value;
        }

        return table;
    }

    private static uint Crc(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var b in bytes)
            crc = CrcTable[(byte)(crc ^ b)] ^ (crc >> 8);
        return ~crc;
    }
}
