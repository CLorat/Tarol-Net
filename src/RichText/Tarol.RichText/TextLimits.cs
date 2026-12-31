namespace Tarol.RichText;

/// <summary>What a text may hold at most, whatever its field's rules say. The page has the same numbers.</summary>
public static class TextLimits
{
    /// <summary>Bytes of the normal form: about 50 printed pages.</summary>
    public const int MaxBytes = 200_000;

    /// <summary>
    /// Bytes above which a command refuses a text before anybody looks at the stored one (<see cref="FormattedText.Validate"/>). Twice
    /// <see cref="MaxBytes"/>, because a text that was longer once may still become shorter.
    /// </summary>
    public const int MaxReadBytes = 400_000;

    /// <summary>Parts of a text.</summary>
    public const int MaxParts = 1_500;

    /// <summary>Pictures of a text.</summary>
    public const int MaxImages = 20;

    /// <summary>Targets and pictures that are new in one save: each has to be looked up.</summary>
    public const int MaxNewTargets = 200;

    /// <summary>Columns of a table.</summary>
    public const int MaxColumns = 12;

    /// <summary>Rows of a table.</summary>
    public const int MaxRows = 200;

    /// <summary>The deepest item of a list.</summary>
    public const int MaxLevel = TextForm.MaxLevel;

    /// <summary>The highest number a list begins with.</summary>
    public const int MaxStart = 9_999;

    /// <summary>UTF-16 units of a description.</summary>
    public const int MaxAlt = 300;

    /// <summary>UTF-16 units of a web address.</summary>
    public const int MaxAddress = 500;

    /// <summary>Bytes of one own kind's data.</summary>
    public const int MaxData = 20_000;

    /// <summary>How deep an own kind's data may be nested.</summary>
    public const int MaxDataDepth = 8;

    /// <summary>Errors one check names.</summary>
    public const int MaxErrors = 20;
}
