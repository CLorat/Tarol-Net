using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Kernel;
using Tarol.Validations;

namespace Tarol.RichText;

/// <summary>
/// A formatted text: a flat list of parts, each with an id that stays. A member of an event, a command, a state or a view like any
/// other: its JSON is the same whatever the application's settings are, and it never changes once made.
/// </summary>
/// <remarks>
/// <para>
/// It is always in normal form, so one text has one JSON, and two texts are equal when it is. What a newer version of this package wrote
/// is kept on every level. A text of another <see cref="Version"/> is kept whole and never interpreted.
/// </para>
/// <para>
/// Reading refuses only what isn't a text at all. Whether a text is allowed depends on its field's rules and on the text stored before:
/// <see cref="TextCheck.Check"/>.
/// </para>
/// </remarks>
[JsonConverter(typeof(FormattedTextJsonConverter))]
[ClientType("FormattedText", "@clorat/tarol-richtext")]
public sealed class FormattedText : IEquatable<FormattedText>, IValidatable
{
    /// <summary>The version of the form this package reads and writes.</summary>
    public const int CurrentVersion = 1;

    // half a surrogate pair is no character: never written as U+FFFD, which would be another text
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private byte[]? _json;
    private string? _mark;

    private FormattedText(int version, IReadOnlyList<TextPart> parts, IReadOnlyDictionary<string, JsonElement>? unknown)
        => (Version, Parts, Unknown) = (version, parts, unknown);

    /// <summary>A text without parts.</summary>
    public static FormattedText Empty { get; } = new(CurrentVersion, [], null);

    /// <summary>The version of its form. Another one than <see cref="CurrentVersion"/>: <see cref="Parts"/> is empty, and the text is kept whole.</summary>
    public int Version { get; }

    /// <summary>The parts, in normal form.</summary>
    public IReadOnlyList<TextPart> Parts { get; }

    /// <summary>What stands beside the parts: members this version doesn't know.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Unknown { get; }

    /// <summary>
    /// Whether something can be seen: a visible character, a target, an own inline, a picture, an own object, or a kind this version
    /// doesn't know. Blanks and empty tables are no text. A text of another version counts as filled.
    /// </summary>
    public bool IsFilled
        => Version != CurrentVersion
        || Parts.Any(p => (p.Rows is null && p.Runs is null) || TextForm.RunsOf(p).Any(r => r.Text is null || r.Text.EnumerateRunes().Any(c => !Rune.IsWhiteSpace(c))));

    /// <summary>Makes a text. A part, a row or a column without an id gets one.</summary>
    /// <param name="parts">The parts, in any form: they become normal, and the caller's lists are copied.</param>
    /// <returns>The text.</returns>
    /// <exception cref="ArgumentException">Something in it is <see langword="null"/> or half a surrogate pair, data is no JSON object or nested too deep, or a known member's name stands among the unknown ones.</exception>
    public static FormattedText Create(IEnumerable<TextPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        return Made(parts, null);
    }

    /// <summary>The same text with other parts: what stands beside them stays. A part, a row or a column without an id gets one.</summary>
    /// <param name="parts">The parts, in any form.</param>
    /// <returns>The new text.</returns>
    /// <exception cref="ArgumentException">As for <see cref="Create"/>.</exception>
    /// <exception cref="InvalidOperationException">The text is of another version: its parts are not known.</exception>
    public FormattedText With(IEnumerable<TextPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (Version != CurrentVersion)
            throw new InvalidOperationException($"A text of version {Version} can't be changed by this version ({CurrentVersion}).");
        return Made(parts, Unknown);
    }

    private static FormattedText Made(IEnumerable<TextPart> parts, IReadOnlyDictionary<string, JsonElement>? unknown)
    {
        try
        {
            var made = new FormattedText(CurrentVersion, TextIds.Fill(TextForm.Normal(parts)), unknown);
            _ = made.Json;
            return made;
        }
        catch (EncoderFallbackException e)
        {
            throw new ArgumentException("A text of the parts holds half a character.", nameof(parts), e);
        }
        catch (JsonException e)
        {
            throw new ArgumentException(e.Message, nameof(parts), e);
        }
    }

    internal static FormattedText Of(IEnumerable<TextPart> parts, IReadOnlyDictionary<string, JsonElement>? unknown)
        => new(CurrentVersion, TextForm.Normal(parts), TextForm.Beside(unknown));

    internal static FormattedText OfOtherVersion(int version, IReadOnlyDictionary<string, JsonElement>? unknown) => new(version, [], TextForm.Whole(unknown));

    /// <summary>Reads a text.</summary>
    /// <param name="json">Its JSON.</param>
    /// <returns>The text, in normal form.</returns>
    /// <exception cref="JsonException">It isn't a text at all: no version, no parts, a level that is a text, a name twice, nested too deep, …</exception>
    public static FormattedText Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        byte[] bytes;
        try
        {
            bytes = Utf8.GetBytes(json);
        }
        catch (EncoderFallbackException e)
        {
            throw new JsonException("The JSON holds half a character.", e);
        }

        var reader = new Utf8JsonReader(bytes);
        reader.Read();
        var text = TextJsonReader.Text(ref reader);
        if (reader.Read())
            throw new JsonException("Something follows the text.");
        return text;
    }

    /// <summary>Reads a text.</summary>
    /// <param name="json">Its JSON.</param>
    /// <param name="text">The text, or <see langword="null"/>.</param>
    /// <returns><see langword="false"/> where <see cref="Parse"/> throws.</returns>
    public static bool TryParse([NotNullWhen(true)] string? json, [NotNullWhen(true)] out FormattedText? text)
    {
        text = null;
        if (json is null)
            return false;
        try
        {
            text = Parse(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The normal form in UTF-8, written once: the text can't change.</summary>
    internal byte[] Json => _json ??= Utf8.GetBytes(TextJsonWriter.Of(Version, Parts, Unknown));

    /// <summary>The normal form: compact, members in a fixed order, what is empty left out. Page and server write the same bytes.</summary>
    /// <returns>The JSON.</returns>
    public string ToJson() => Encoding.UTF8.GetString(Json);

    /// <summary>
    /// 16 hex digits of the SHA-256 of the normal form. A save sends the mark of the text it started from; another one than the stored
    /// text's says that somebody else saved meanwhile.
    /// </summary>
    /// <returns>The mark.</returns>
    public string Mark() => _mark ??= Convert.ToHexStringLower(SHA256.HashData(Json).AsSpan(0, 8));

    /// <summary>
    /// What holds whatever the field's rules and the stored text are: this version's form, and at most <see cref="TextLimits.MaxReadBytes"/>.
    /// Everything else is <see cref="TextCheck.Check"/>, which needs both.
    /// </summary>
    /// <param name="errors">The collector.</param>
    public void Validate(ref ValidationErrors errors)
    {
        if (Version != CurrentVersion)
            errors.Add(TextErrors.VersionCode, $"{Version}");
        else if (Json.Length > TextLimits.MaxReadBytes)
            errors.Add(TextErrors.TooLargeCode, $"{Json.Length}/{TextLimits.MaxReadBytes}");
    }

    /// <summary>Whether both have the same normal form.</summary>
    /// <param name="other">The other text.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public bool Equals(FormattedText? other) => ReferenceEquals(this, other) || (other is not null && Json.AsSpan().SequenceEqual(other.Json));

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as FormattedText);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(Json);
        return hash.ToHashCode();
    }

    /// <summary>Whether both have the same normal form, or both are <see langword="null"/>.</summary>
    /// <param name="left">A text.</param>
    /// <param name="right">Another one.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public static bool operator ==(FormattedText? left, FormattedText? right) => left is null ? right is null : left.Equals(right);

    /// <summary>Whether their normal forms differ.</summary>
    /// <param name="left">A text.</param>
    /// <param name="right">Another one.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public static bool operator !=(FormattedText? left, FormattedText? right) => !(left == right);

    /// <summary>How long it is, not what it says: a text doesn't belong into a log.</summary>
    /// <returns>For example <c>FormattedText { 12 parts, 81643a8cb1b8d458 }</c>.</returns>
    public override string ToString() => Version == CurrentVersion ? $"FormattedText {{ {Parts.Count} parts, {Mark()} }}" : $"FormattedText {{ version {Version}, {Mark()} }}";
}
