namespace Tarol.Files;

/// <summary>What a file member accepts: a maximum size and the allowed types (files.md FI-2).</summary>
/// <remarks>Every type must be one <see cref="FileTypes"/> can sniff, so a rule never accepts content it could not check.</remarks>
public sealed record FileRules
{
    /// <summary>The default maximum size: 10 MiB.</summary>
    public const long DefaultMaxBytes = 10 * 1024 * 1024;

    /// <summary>Photos: JPEG, PNG or WebP, at most 10 MiB.</summary>
    public static FileRules Photos { get; } = new() { Types = [FileTypes.Jpeg, FileTypes.Png, FileTypes.WebP] };

    /// <summary>
    /// Pictures of a text: JPEG, PNG or WebP, at most 10 MiB and <see cref="PictureRules.DefaultMaxPixels"/> pixels, stored without the
    /// camera's data (<see cref="Picture"/>).
    /// </summary>
    public static FileRules Pictures { get; } = new() { Types = [FileTypes.Jpeg, FileTypes.Png, FileTypes.WebP], Picture = new() };

    /// <summary>The largest content accepted, in bytes; at least 1.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public long MaxBytes
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = DefaultMaxBytes;

    /// <summary>The accepted media types; at least one, each known to <see cref="FileTypes"/>.</summary>
    /// <exception cref="ArgumentException">The list is empty or names a type <see cref="FileTypes"/> cannot sniff.</exception>
    public required IReadOnlyList<string> Types
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Count == 0)
                throw new ArgumentException("A file rule accepts at least one type.", nameof(value));
            foreach (var type in value)
                if (!FileTypes.IsKnown(type))
                    throw new ArgumentException($"'{type}' is no type the content is checked for; one of {string.Join(", ", FileTypes.Known)}.", nameof(value));
            field = [.. value];
            NoGifWithPicture(field, Picture);
        }
    }

    /// <summary>
    /// How a JPEG, PNG or WebP is read before it is stored: its pixels are limited and the camera's data (place, time, maker, comments)
    /// is removed without drawing it anew, so the stored file, its length and its hash differ from the upload. <see langword="null"/>
    /// (default): pictures are stored as they came. A PDF is not touched; a GIF can't be read this way and is refused with it.
    /// </summary>
    /// <exception cref="ArgumentException"><see cref="Types"/> names the GIF.</exception>
    public PictureRules? Picture
    {
        get;
        init
        {
            NoGifWithPicture(Types, value);
            field = value;
        }
    }

    // whichever of the two is set last finds the other
    private static void NoGifWithPicture(IReadOnlyList<string>? types, PictureRules? picture)
    {
        if (picture is not null && types is not null && types.Contains(FileTypes.Gif, StringComparer.Ordinal))
            throw new ArgumentException($"{FileTypes.Gif} can't be read without unpacking it: leave it out of {nameof(Types)}, or set no {nameof(Picture)}.");
    }
}

/// <summary>What is checked of a picture, by reading its file without unpacking it (<see cref="FileRules.Picture"/>).</summary>
public sealed record PictureRules
{
    /// <summary>The default limit: 25 million pixels.</summary>
    public const long DefaultMaxPixels = 25_000_000;

    /// <summary>
    /// The most pixels (width × height) the file may name; at least 1. In an animated picture the frames' pixels together count
    /// too. A small file can name billions, and whoever shows it unpacks them all.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public long MaxPixels
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = DefaultMaxPixels;
}
