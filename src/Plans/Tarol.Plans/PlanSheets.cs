using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Files;
using Tarol.Kernel;
using Tarol.StronglyTypedId;
using Tarol.Validations;

namespace Tarol.Plans;

/// <summary>
/// The drawings of a thing, e.g. the floors of a building: a list of sheets, each with an id that stays. A member of an event, a command, a state or
/// a view of the thing that has the plan. What stands on a sheet isn't in here: it names the sheet (<see cref="PlaceOnPlan"/>).
/// </summary>
/// <remarks>
/// <para>
/// It is always in normal form, so one plan has one JSON whatever the application's settings are, and two plans are equal when it is. It has no version
/// number: a later version of this package adds optional members whose absence says something. Reading leaves out what this version doesn't know, so an older
/// program reads what a newer one stored; an input with such a member is refused (<see cref="PlanErrors.UnknownMemberCode"/>).
/// </para>
/// <para>
/// Whether a plan may be stored depends on its field's rules, on the stored plan and on the files: <see cref="PlanCheck.Check"/>.
/// </para>
/// </remarks>
[JsonConverter(typeof(PlanSheetsJsonConverter))]
[ClientType("PlanSheets", "@clorat/tarol-components/plans")]
public sealed class PlanSheets : IEquatable<PlanSheets>, IValidatable
{
    private byte[]? _json;

    private PlanSheets(IReadOnlyList<PlanSheet> sheets, string? unknown = null) => (Sheets, Unknown) = (sheets, unknown);

    /// <summary>A plan without a sheet.</summary>
    public static PlanSheets Empty { get; } = new([]);

    /// <summary>The sheets, in their order.</summary>
    public IReadOnlyList<PlanSheet> Sheets { get; }

    /// <summary>The first member of the JSON it was read from that this version doesn't know, e.g. <c>sheets.picture.lies</c>. Not a part of the plan: never written.</summary>
    internal string? Unknown { get; }

    /// <summary>
    /// The files of all pictures, each once: what an event that holds this plan keeps
    /// (<c>services.KeepFiles&lt;Building, Building.PlanDrawn&gt;((building, e) => [new KeptFiles($"building/{building}/plan", e.Plan.Files)])</c>).
    /// </summary>
    public IReadOnlyList<Id<IFile>> Files
        => [.. Sheets.SelectMany(static s => s.Picture.Small is { } small ? new[] { s.Picture.Id, small } : [s.Picture.Id]).Distinct()];

    /// <summary>The sheet with this id.</summary>
    /// <param name="id">What a place names.</param>
    /// <returns><see langword="null"/> when there is none.</returns>
    public PlanSheet? Find(Id<PlanSheet> id) => Sheets.FirstOrDefault(s => s.Id == id);

    /// <summary>Makes a plan. Names are trimmed, and the caller's list is copied.</summary>
    /// <param name="sheets">The sheets.</param>
    /// <returns>The plan.</returns>
    /// <exception cref="ArgumentException">A sheet, its name or its picture is <see langword="null"/>, an id is empty, or a name holds half a character.</exception>
    public static PlanSheets Create(IEnumerable<PlanSheet> sheets)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        PlanSheet[] all = [.. sheets];
        foreach (var sheet in all)
            if (sheet is not { Name: not null, Picture: not null } || sheet.Id.IsEmpty || sheet.Picture.Id.IsEmpty || sheet.Picture.Small is { IsEmpty: true } || PlanLetters.IsBroken(sheet.Name))
                throw new ArgumentException("A sheet has an id, a name in whole characters and a picture.", nameof(sheets));
        return Of(all);
    }

    internal static PlanSheets Of(IEnumerable<PlanSheet> sheets, string? unknown = null) => new([.. sheets.Select(Normal)], unknown);

    private static PlanSheet Normal(PlanSheet sheet)
    {
        var (name, picture) = (sheet.Name.Trim(), sheet.Picture);
        // a size is both numbers or none
        if (picture is not ({ Width: > 0, Height: > 0 } or { Width: 0, Height: 0 }))
            picture = picture with { Width = 0, Height = 0 };
        return name == sheet.Name && ReferenceEquals(picture, sheet.Picture) ? sheet : sheet with { Name = name, Picture = picture };
    }

    /// <summary>Reads a plan.</summary>
    /// <param name="json">Its JSON.</param>
    /// <returns>The plan, in normal form.</returns>
    /// <exception cref="JsonException">It isn't a plan at all: no sheets, a sheet without an id, a name or a picture, a member of another type or twice.</exception>
    public static PlanSheets Parse(string json) => PlanJson.Parse(json, PlanJson.Plan);

    /// <summary>Reads a plan.</summary>
    /// <param name="json">Its JSON.</param>
    /// <param name="plan">The plan, or <see langword="null"/>.</param>
    /// <returns><see langword="false"/> where <see cref="Parse"/> throws.</returns>
    public static bool TryParse([NotNullWhen(true)] string? json, [NotNullWhen(true)] out PlanSheets? plan)
    {
        plan = null;
        if (json is null)
            return false;
        try
        {
            plan = Parse(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The normal form in UTF-8, written once: the plan can't change.</summary>
    internal byte[] Json => _json ??= PlanJson.Of(this);

    /// <summary>The normal form: compact, members in a fixed order, what has nothing to say left out.</summary>
    /// <returns>The JSON.</returns>
    public string ToJson() => Encoding.UTF8.GetString(Json);

    /// <summary>
    /// What holds whatever the field's rules and the stored plan are: an input has no member this version would lose. Everything else is <see cref="PlanCheck.Check"/>.
    /// </summary>
    /// <param name="errors">The collector.</param>
    public void Validate(ref ValidationErrors errors)
    {
        if (Unknown is not null)
            errors.Add(PlanErrors.UnknownMemberCode, Unknown);
    }

    /// <summary>Whether both have the same normal form.</summary>
    /// <param name="other">The other plan.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public bool Equals(PlanSheets? other) => ReferenceEquals(this, other) || (other is not null && Json.AsSpan().SequenceEqual(other.Json));

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as PlanSheets);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(Json);
        return hash.ToHashCode();
    }

    /// <summary>Whether both have the same normal form, or both are <see langword="null"/>.</summary>
    /// <param name="left">A plan.</param>
    /// <param name="right">Another one.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public static bool operator ==(PlanSheets? left, PlanSheets? right) => left is null ? right is null : left.Equals(right);

    /// <summary>Whether their normal forms differ.</summary>
    /// <param name="left">A plan.</param>
    /// <param name="right">Another one.</param>
    /// <returns><see langword="true"/> when they do.</returns>
    public static bool operator !=(PlanSheets? left, PlanSheets? right) => !(left == right);

    /// <summary>How many sheets it has, not what they are called.</summary>
    /// <returns>For example <c>PlanSheets { 3 }</c>.</returns>
    public override string ToString() => $"PlanSheets {{ {Sheets.Count} }}";
}

/// <summary>One sheet of a plan.</summary>
/// <remarks>
/// It has a measure of its own: 10,000 (<see cref="PlanLimits.Unit"/>) is the width of its <b>first</b> picture, and the same unit counts down. So a place stays
/// where it is when the same drawing comes in more pixels.
/// </remarks>
public sealed record PlanSheet
{
    /// <summary>What a place names. It stays when the sheet gets another name, another place in the order or another picture of the same drawing.</summary>
    public required Id<PlanSheet> Id { get; init; }

    /// <summary>What a list and a screen reader say, e.g. "Ground floor".</summary>
    public required string Name { get; init; }

    /// <summary>The drawing.</summary>
    public required PlanPicture Picture { get; init; }
}

/// <summary>The picture of a sheet.</summary>
public sealed record PlanPicture
{
    /// <summary>The file, in the plan's scope (<see cref="IScopedFileStore"/>).</summary>
    public required Id<IFile> Id { get; init; }

    /// <summary>How wide it is shown, in pixels. 0: nobody has measured it yet, as in what a page sends; <see cref="PlanCheck.Check"/> takes it from the stored file.</summary>
    public int Width { get; init; }

    /// <summary>How high it is shown, in pixels; 0 like <see cref="Width"/>.</summary>
    public int Height { get; init; }

    /// <summary>The same picture with at most <see cref="PlanLimits.MaxSmallSide"/> pixels on its longer side, for a list and a phone. <see langword="null"/>: there is none, load the picture.</summary>
    public Id<IFile>? Small { get; init; }

    /// <summary>How far down a place can be, in the sheet's measure: 10,000 × height ÷ width, rounded up as on the page. A picture nobody measured counts as a square.</summary>
    public int Depth => Width > 0 && Height > 0 ? (int)Math.Min(int.MaxValue, (((long)PlanLimits.Unit * Height) + Width - 1) / Width) : PlanLimits.Unit;
}
