using System.Text.Json.Serialization;

namespace Tarol.RichText;

/// <summary>
/// What a field allows in its text. What isn't named isn't allowed, except a paragraph. The names in JSON are fixed (the page reads the
/// same rules), so an application can keep them in an event or send them in a view.
/// </summary>
[JsonNumberHandling(JsonNumberHandling.Strict)]
public sealed record TextRules
{
    /// <summary>The ranks of headings, 1 to 3.</summary>
    [JsonPropertyName("headings")]
    public IReadOnlyList<int> Headings { get; init => field = value ?? []; } = [];

    /// <summary>Items with a dot or a number, in cells too.</summary>
    [JsonPropertyName("lists")]
    public bool Lists { get; init; }

    /// <summary>Tables.</summary>
    [JsonPropertyName("tables")]
    public bool Tables { get; init; }

    /// <summary>Pictures.</summary>
    [JsonPropertyName("images")]
    public bool Images { get; init; }

    /// <summary>Bold text.</summary>
    [JsonPropertyName("bold")]
    public bool Bold { get; init; }

    /// <summary>Italic text.</summary>
    [JsonPropertyName("italic")]
    public bool Italic { get; init; }

    /// <summary>Links to a web address.</summary>
    [JsonPropertyName("webLinks")]
    public bool WebLinks { get; init; }

    /// <summary>The kinds of targets, for example <c>asset</c>.</summary>
    [JsonPropertyName("targets")]
    public IReadOnlyList<string> Targets { get; init => field = value ?? []; } = [];

    /// <summary>The keys of paragraph styles.</summary>
    [JsonPropertyName("paragraphStyles")]
    public IReadOnlyList<string> ParagraphStyles { get; init => field = value ?? []; } = [];

    /// <summary>The keys of text styles.</summary>
    [JsonPropertyName("textStyles")]
    public IReadOnlyList<string> TextStyles { get; init => field = value ?? []; } = [];

    /// <summary>The application's blocks (<see cref="TextKindPlace.Line"/>, <see cref="TextKindPlace.Object"/>).</summary>
    [JsonPropertyName("blocks")]
    public IReadOnlyList<string> Blocks { get; init => field = value ?? []; } = [];

    /// <summary>The application's kinds inside a line (<see cref="TextKindPlace.Inline"/>).</summary>
    [JsonPropertyName("inlines")]
    public IReadOnlyList<string> Inlines { get; init => field = value ?? []; } = [];

    /// <summary>The most characters (<see cref="TextWords.Length"/>); <see langword="null"/>: no limit of its own.</summary>
    [JsonPropertyName("max")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Max { get; init; }

    /// <summary>Whether both allow the same, list by list.</summary>
    /// <param name="other">The other rules.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public bool Equals(TextRules? other)
        => other is not null
        && (Lists, Tables, Images, Bold, Italic, WebLinks, Max) == (other.Lists, other.Tables, other.Images, other.Bold, other.Italic, other.WebLinks, other.Max)
        && Headings.SequenceEqual(other.Headings) && Targets.SequenceEqual(other.Targets) && ParagraphStyles.SequenceEqual(other.ParagraphStyles)
        && TextStyles.SequenceEqual(other.TextStyles) && Blocks.SequenceEqual(other.Blocks) && Inlines.SequenceEqual(other.Inlines);

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(Lists, Tables, Images, Bold, Italic, WebLinks, Max, HashCode.Combine(Headings.Count, Targets.Count, ParagraphStyles.Count, TextStyles.Count, Blocks.Count, Inlines.Count));
}

/// <summary>
/// A style of the organisation, as the page draws it. A text names only its <paramref name="Key"/>; the package neither stores styles nor
/// checks their looks.
/// </summary>
/// <param name="Key">Its key, <c>[a-z][a-z0-9-]{0,39}</c>. It never changes: stored texts name it.</param>
/// <param name="Label">Its name for people.</param>
/// <param name="For"><c>paragraph</c> or <c>text</c>; <c>body</c>, <c>heading1</c>, <c>heading2</c>, <c>heading3</c> for the fixed ones.</param>
/// <param name="Font">A font the application ships.</param>
/// <param name="Size">The size in percent of the surrounding text's.</param>
/// <param name="Color">The text's colour, <c>#rrggbb</c>.</param>
/// <param name="Background">The colour behind it, <c>#rrggbb</c>.</param>
/// <param name="Bar">The colour of a bar at the side, <c>#rrggbb</c>.</param>
/// <param name="Bold">Whether it is bold.</param>
/// <param name="Italic">Whether it is italic.</param>
[JsonNumberHandling(JsonNumberHandling.Strict)]
public sealed record TextStyle(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("for")] string For,
    [property: JsonPropertyName("font"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Font = null,
    [property: JsonPropertyName("size"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Size = null,
    [property: JsonPropertyName("color"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Color = null,
    [property: JsonPropertyName("background"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Background = null,
    [property: JsonPropertyName("bar"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Bar = null,
    [property: JsonPropertyName("bold"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Bold = false,
    [property: JsonPropertyName("italic"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Italic = false);
