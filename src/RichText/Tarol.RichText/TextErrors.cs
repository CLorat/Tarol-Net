using System.Text.Json.Serialization;
using Tarol.Results;

namespace Tarol.RichText;

/// <summary>Something that isn't allowed in a text.</summary>
/// <param name="Path">Where: a part's id, a cell (<c>part/row/column</c>), <c>parts[3]</c> for a part without a usable id; empty for the text as a whole.</param>
/// <param name="Code">What, one of <see cref="TextErrors"/>. The page has a sentence for each.</param>
/// <param name="Detail">What the sentence needs, in a fixed form for each code.</param>
public sealed record TextError(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("detail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null);

/// <summary>The codes of <see cref="TextCheck"/>, and how they become a refusal.</summary>
public static class TextErrors
{
    /// <summary>The text or the stored one is of another version. Detail: the version.</summary>
    public const string VersionCode = "Text.Version";

    /// <summary>Something beside the parts isn't what was stored. Detail: the member.</summary>
    public const string BesideCode = "Text.Beside";

    /// <summary>More bytes than <see cref="TextLimits.MaxBytes"/>. Detail: <c>203041/200000</c>.</summary>
    public const string TooLargeCode = "Text.TooLarge";

    /// <summary>More parts than <see cref="TextLimits.MaxParts"/>. Detail: <c>1501/1500</c>.</summary>
    public const string TooManyPartsCode = "Text.TooManyParts";

    /// <summary>More new targets and pictures than <see cref="TextLimits.MaxNewTargets"/> in one save. Detail: <c>201/200</c>.</summary>
    public const string TooManyTargetsCode = "Text.TooManyTargets";

    /// <summary>More pictures than <see cref="TextLimits.MaxImages"/>. Detail: <c>21/20</c>.</summary>
    public const string TooManyImagesCode = "Text.TooManyImages";

    /// <summary>More characters than the field's <see cref="TextRules.Max"/>. Detail: <c>5012/5000</c>.</summary>
    public const string TooLongCode = "Text.TooLong";

    /// <summary>A part without an id, or with one of another form.</summary>
    public const string PartIdCode = "Text.PartId";

    /// <summary>Two parts with one id.</summary>
    public const string PartTwiceCode = "Text.PartTwice";

    /// <summary>A level that doesn't fit what stands above. Detail: the levels that would, <c>1..2</c>.</summary>
    public const string LevelCode = "Text.Level";

    /// <summary>A member is missing, too many, or out of its range. Detail: the part's kind, <c>line</c> or <c>run</c>.</summary>
    public const string ShapeCode = "Text.Shape";

    /// <summary>A new block or inline that is neither built in nor registered. Detail: its kind.</summary>
    public const string UnknownKindCode = "Text.UnknownKind";

    /// <summary>A member this version doesn't know, in a new or changed part. Detail: the member.</summary>
    public const string UnknownMemberCode = "Text.UnknownMember";

    /// <summary>A part a newer version wrote was changed; it can only stay, move or go.</summary>
    public const string NewerPartCode = "Text.NewerPart";

    /// <summary>The field doesn't allow it. Detail: <c>heading 3</c>, <c>bullet</c>, <c>bold</c>, <c>link</c>, a target's or own kind, …</summary>
    public const string NotAllowedCode = "Text.NotAllowed";

    /// <summary>The field doesn't allow this style. Detail: its key.</summary>
    public const string StyleNotAllowedCode = "Text.StyleNotAllowed";

    /// <summary>No web address that may stand there. Detail: the address.</summary>
    public const string AddressCode = "Text.Address";

    /// <summary>A character nobody can see. Detail: <c>U+200B</c>, the first one of its place.</summary>
    public const string CharacterCode = "Text.Character";

    /// <summary>A description longer than <see cref="TextLimits.MaxAlt"/>. Detail: <c>301/300</c>.</summary>
    public const string AltTooLongCode = "Text.AltTooLong";

    /// <summary>An own kind's words aren't the ones its data gives.</summary>
    public const string AltCode = "Text.Alt";

    /// <summary>An own kind's data. Detail: <c>size</c>, <c>depth</c>, <c>number</c>, <c>text</c>, or a word of the kind (<see cref="TextKind.Check"/>).</summary>
    public const string DataCode = "Text.Data";

    /// <summary>A table without columns or rows, with an id bad or twice, or with not one cell for each column. Detail: <c>columns</c>, <c>rows</c>, <c>cells</c>.</summary>
    public const string TableCode = "Text.Table";

    /// <summary>More columns than <see cref="TextLimits.MaxColumns"/>. Detail: <c>13/12</c>.</summary>
    public const string TooManyColumnsCode = "Text.TooManyColumns";

    /// <summary>More rows than <see cref="TextLimits.MaxRows"/>. Detail: <c>201/200</c>.</summary>
    public const string TooManyRowsCode = "Text.TooManyRows";

    /// <summary>A new target that isn't there, or not for this writer: the same answer for both. Detail: <c>asset:id</c>.</summary>
    public const string TargetUnknownCode = "Text.TargetUnknown";

    /// <summary>A new picture that isn't there, or not for this writer: the same answer for both. Detail: the file's id.</summary>
    public const string ImageUnknownCode = "Text.ImageUnknown";

    /// <summary>The errors as a refusal, each at its place in the member: <c>text.wep004</c>, <c>text.wep005/ra0001/ca0001</c>.</summary>
    /// <param name="errors">The errors of a check.</param>
    /// <param name="member">The input's member that holds the text.</param>
    /// <returns><see langword="null"/> when there is none.</returns>
    public static Invalid? ToInvalid(this IReadOnlyList<TextError> errors, string member)
    {
        ArgumentNullException.ThrowIfNull(errors);
        ArgumentException.ThrowIfNullOrEmpty(member);
        return errors.Count == 0 ? null : new Invalid([.. errors.Select(e => new FieldError(e.Path.Length == 0 ? member : $"{member}.{e.Path}", e.Code, e.Detail))]);
    }
}
