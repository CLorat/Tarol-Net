using System.Buffers.Binary;
using Tarol.Results;

namespace Tarol.Files;

/// <summary>
/// Reads a JPEG, PNG or WebP piece by piece and writes it again with only the pieces that draw it. The compressed picture itself is copied
/// byte for byte, never unpacked, so it costs one pass over the file. Everything else is left out, known or not: a list of what
/// to remove would miss the next maker's piece. Only the picture's turning is written anew, as the one entry of an EXIF block.
/// </summary>
internal static partial class PictureCleaner
{
    public static bool Reads(string type) => type is FileTypes.Jpeg or FileTypes.Png or FileTypes.WebP;

    public static Violation? Clean(string type, ReadOnlySpan<byte> file, PictureRules rules, PictureBuffer output)
    {
        var outcome = type switch
        {
            FileTypes.Jpeg => Jpeg(file, rules.MaxPixels, output),
            FileTypes.Png => Png(file, rules.MaxPixels, output),
            _ => WebP(file, rules.MaxPixels, output),
        };
        return outcome switch
        {
            Outcome.Done => null,
            Outcome.TooManyPixels => FileErrors.TooManyPixels(rules.MaxPixels),
            _ => FileErrors.PictureBroken(),
        };
    }

    /// <summary>The size of a picture that is stored as it came; <see langword="null"/> when its file is broken. Of a GIF its first bytes are enough.</summary>
    /// <param name="type">Its type, one that <see cref="Reads"/> or a GIF; others have no size.</param>
    /// <param name="file">The file.</param>
    /// <param name="unused">Room for the cleaned picture, which nobody asks for here.</param>
    public static PictureSize? Measure(string type, ReadOnlySpan<byte> file, PictureBuffer? unused)
    {
        if (type == FileTypes.Gif)                                             // the size its first bytes name; a frame outside it browsers show each in their own way
            return file.Length >= 10 && BinaryPrimitives.ReadUInt16LittleEndian(file[6..]) is > 0 and var width
                && BinaryPrimitives.ReadUInt16LittleEndian(file[8..]) is > 0 and var height ? new PictureSize(width, height) : null;
        return Reads(type) && unused is not null && Clean(type, file, Unlimited, unused) is null ? unused.Size : null;
    }

    // nobody unpacks it here; a sum of frames stays far below what a long holds
    private static readonly PictureRules Unlimited = new() { MaxPixels = 1L << 40 };

    private enum Outcome
    {
        Broken,
        TooManyPixels,
        Done,
    }

    private const int ExifLength = 26;

    /// <summary>The size a browser shows a JPEG or PNG in: the turnings 5 to 8 lay the picture on its side.</summary>
    private static PictureSize Shown(long width, long height, byte turned)
        => turned >= 5 ? new PictureSize((int)height, (int)width) : new PictureSize((int)width, (int)height);

    /// <summary>An EXIF block (a TIFF file) whose one entry is the picture's turning.</summary>
    private static void WriteExif(Span<byte> target, byte orientation)
    {
        ((ReadOnlySpan<byte>)[
            (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0,      // little endian, the first list at 8
            1, 0,                                         // one entry
            0x12, 0x01, 3, 0, 1, 0, 0, 0, 0, 0, 0, 0,     // orientation, one short
            0, 0, 0, 0]).CopyTo(target);                  // no further list
        target[18] = orientation;
    }

    /// <summary>The turning an EXIF block names, 2 to 8; 0 when it names none or can't be read (then no viewer turns the picture either).</summary>
    private static byte Orientation(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8)
            return 0;
        var little = tiff[0] == 'I' && tiff[1] == 'I';
        if (!little && !(tiff[0] == 'M' && tiff[1] == 'M'))
            return 0;
        if (Short(tiff[2..], little) != 42)
            return 0;
        var list = little ? BinaryPrimitives.ReadUInt32LittleEndian(tiff[4..]) : BinaryPrimitives.ReadUInt32BigEndian(tiff[4..]);
        if (list > tiff.Length - 2)
            return 0;
        var entries = tiff[(int)list..];
        var count = Short(entries, little);
        entries = entries[2..];
        for (; count > 0 && entries.Length >= 12; count--, entries = entries[12..])
        {
            if (Short(entries, little) != 0x0112)
                continue;
            if (Short(entries[2..], little) != 3)
                return 0;
            return Short(entries[8..], little) is >= 2 and <= 8 and var turned ? (byte)turned : (byte)0;
        }

        return 0;
    }

    private static ushort Short(ReadOnlySpan<byte> bytes, bool little)
        => little ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);
}
