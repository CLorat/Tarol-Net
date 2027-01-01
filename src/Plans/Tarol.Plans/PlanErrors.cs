using System.Text.Json.Serialization;
using Tarol.Results;

namespace Tarol.Plans;

/// <summary>Something that isn't allowed in a plan, or of a place.</summary>
/// <param name="Path">Where in a plan: a sheet's id; empty for the plan as a whole and for a place.</param>
/// <param name="Code">What, one of <see cref="PlanErrors"/>. The page has a sentence for each.</param>
/// <param name="Detail">What the sentence needs, in a fixed form for each code.</param>
public sealed record PlanError(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("detail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null);

/// <summary>The codes of <see cref="PlanCheck"/> and <see cref="PlaceCheck"/>, and how they become a refusal.</summary>
public static class PlanErrors
{
    /// <summary>An input with a member this version doesn't know: it would be lost. Detail: where, <c>sheets.picture.lies</c>.</summary>
    public const string UnknownMemberCode = "Plan.UnknownMember";

    /// <summary>More sheets than the field's <see cref="PlanRules.Max"/> or <see cref="PlanLimits.MaxSheets"/>. Detail: <c>51/50</c>.</summary>
    public const string TooManySheetsCode = "Plan.TooManySheets";

    /// <summary>Two sheets with one id.</summary>
    public const string SheetTwiceCode = "Plan.SheetTwice";

    /// <summary>A sheet without a name.</summary>
    public const string NameEmptyCode = "Plan.NameEmpty";

    /// <summary>A name longer than <see cref="PlanLimits.MaxName"/>. Detail: <c>81/80</c>.</summary>
    public const string NameTooLongCode = "Plan.NameTooLong";

    /// <summary>Another sheet has this name, whatever its capital letters are.</summary>
    public const string NameTwiceCode = "Plan.NameTwice";

    /// <summary>A character in a name that nobody can see, as in a formatted text. Detail: <c>U+200B</c>, the first one.</summary>
    public const string CharacterCode = "Plan.Character";

    /// <summary>A new picture that isn't there, or not for this writer: the same answer for both. Detail: the file's id.</summary>
    public const string PictureUnknownCode = "Plan.PictureUnknown";

    /// <summary>A file that is no JPEG, PNG or WebP, or whose picture is broken. Detail: its type.</summary>
    public const string NoPictureCode = "Plan.NoPicture";

    /// <summary>A picture above the limits of <see cref="PlanLimits.Picture"/>. Detail: <c>bytes 11000000/10485760</c> or <c>pixels 26000000/25000000</c>.</summary>
    public const string PictureTooLargeCode = "Plan.PictureTooLarge";

    /// <summary>A small picture above its limits. Detail: <c>bytes 1100000/1048576</c> or <c>side 1700/1600</c>.</summary>
    public const string SmallTooLargeCode = "Plan.SmallTooLarge";

    /// <summary>
    /// A small picture that isn't this picture's: it has other proportions, or it is the small one of another picture of the stored plan, e.g. of the drawing that was
    /// replaced. Detail: both sizes, <c>1600x900/5826x4120</c>.
    /// </summary>
    public const string SmallOtherCode = "Plan.SmallOther";

    /// <summary>
    /// Another picture for a sheet, with other proportions than the one before: the places would stand at other spots. It can be added as a new
    /// sheet. Detail: both sizes, the new one first, <c>5826x3000/5826x4120</c>.
    /// </summary>
    public const string ProportionsCode = "Plan.Proportions";

    /// <summary>A place with a member this version doesn't know. Detail: the member.</summary>
    public const string PlaceUnknownMemberCode = "Place.UnknownMember";

    /// <summary>
    /// The thing isn't one this may be placed on, has no plan, or isn't for this writer: the same answer for all. Detail: <c>kind</c> when only
    /// <see cref="PlaceOnPlan.Kind"/> is wrong.
    /// </summary>
    public const string NotHereCode = "Place.NotHere";

    /// <summary>The thing's plan has no such sheet, or no longer.</summary>
    public const string SheetGoneCode = "Place.SheetGone";

    /// <summary>The point isn't on the picture. Detail: how far it goes, <c>10000x7072</c>.</summary>
    public const string OffSheetCode = "Place.OffSheet";

    /// <summary>The errors as a refusal, each at its sheet in the member: <c>plan.0198…</c>.</summary>
    /// <param name="errors">The errors of a check.</param>
    /// <param name="member">The input's member that holds the plan.</param>
    /// <returns><see langword="null"/> when there is none.</returns>
    public static Invalid? ToInvalid(this IReadOnlyList<PlanError> errors, string member)
    {
        ArgumentNullException.ThrowIfNull(errors);
        ArgumentException.ThrowIfNullOrEmpty(member);
        return errors.Count == 0 ? null : new Invalid([.. errors.Select(e => new FieldError(e.Path.Length == 0 ? member : $"{member}.{e.Path}", e.Code, e.Detail))]);
    }

    /// <summary>The error of a place as a refusal at its member.</summary>
    /// <param name="error">What <see cref="PlaceCheck.Check"/> says.</param>
    /// <param name="member">The input's member that holds the place.</param>
    /// <returns><see langword="null"/> when there is none.</returns>
    public static Invalid? ToInvalid(this PlanError? error, string member) => (error is null ? [] : new[] { error }).ToInvalid(member);
}
