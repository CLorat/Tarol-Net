namespace Tarol.Files;

/// <summary>
/// The media types whose content is recognised by its first bytes (files.md FI-2). A client's <c>Content-Type</c> is only a
/// hint: the stored type is the sniffed one.
/// </summary>
public static class FileTypes
{
    /// <summary>JPEG (<c>FF D8 FF</c>).</summary>
    public const string Jpeg = "image/jpeg";

    /// <summary>PNG (<c>89 50 4E 47 0D 0A 1A 0A</c>).</summary>
    public const string Png = "image/png";

    /// <summary>WebP (<c>RIFF</c>, four bytes of length, <c>WEBP</c>).</summary>
    public const string WebP = "image/webp";

    /// <summary>GIF (<c>GIF87a</c> or <c>GIF89a</c>).</summary>
    public const string Gif = "image/gif";

    /// <summary>PDF (<c>%PDF-</c>).</summary>
    public const string Pdf = "application/pdf";

    /// <summary>How many leading bytes <see cref="Sniff"/> needs at most.</summary>
    public const int SniffLength = 12;

    /// <summary>Every type the content is checked for.</summary>
    public static IReadOnlyList<string> Known { get; } = [Jpeg, Png, WebP, Gif, Pdf];

    /// <summary>Whether <paramref name="type"/> is one of <see cref="Known"/> (exactly, lowercase, no parameters).</summary>
    /// <param name="type">The media type.</param>
    /// <returns><see langword="true"/> for a known type.</returns>
    public static bool IsKnown(string? type) => type is not null && Known.Contains(type, StringComparer.Ordinal);

    /// <summary>The type of a content by its first bytes.</summary>
    /// <param name="head">The content's first bytes (up to <see cref="SniffLength"/>).</param>
    /// <returns>The type, or <see langword="null"/> when it is none of <see cref="Known"/>.</returns>
    public static string? Sniff(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
            return Jpeg;
        if (head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            return Png;
        if (head.Length >= 12 && head.StartsWith("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8))
            return WebP;
        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
            return Gif;
        if (head.StartsWith("%PDF-"u8))
            return Pdf;
        return null;
    }

    /// <summary>A declared media type in the form the rules compare: lowercase, without parameters (<c>image/JPEG; q=1</c> → <c>image/jpeg</c>).</summary>
    /// <param name="type">The declared type.</param>
    /// <returns>The normalised type.</returns>
    public static string Normalize(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var semicolon = type.IndexOf(';', StringComparison.Ordinal);
        return (semicolon < 0 ? type : type[..semicolon]).Trim().ToLowerInvariant();
    }
}
