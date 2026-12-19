namespace Tarol.Files;

/// <summary>What a file member accepts: a maximum size and the allowed types (files.md FI-2).</summary>
/// <remarks>Every type must be one <see cref="FileTypes"/> can sniff, so a rule never accepts content it could not check.</remarks>
public sealed record FileRules
{
    /// <summary>The default maximum size: 10 MiB.</summary>
    public const long DefaultMaxBytes = 10 * 1024 * 1024;

    /// <summary>Photos: JPEG, PNG or WebP, at most 10 MiB.</summary>
    public static FileRules Photos { get; } = new() { Types = [FileTypes.Jpeg, FileTypes.Png, FileTypes.WebP] };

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
        }
    }
}
