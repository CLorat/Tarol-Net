using System.Text.Json.Serialization;

namespace Tarol.Plans;

/// <summary>What happened to a plan.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlanChangeKind>))]
public enum PlanChangeKind
{
    /// <summary>A sheet is new.</summary>
    [JsonStringEnumMemberName("added")]
    Added,

    /// <summary>A sheet is gone.</summary>
    [JsonStringEnumMemberName("removed")]
    Removed,

    /// <summary>A sheet has another name.</summary>
    [JsonStringEnumMemberName("renamed")]
    Renamed,

    /// <summary>A sheet has a new drawing.</summary>
    [JsonStringEnumMemberName("drawing")]
    Drawing,

    /// <summary>A sheet has another small picture of the same drawing.</summary>
    [JsonStringEnumMemberName("small")]
    Small,

    /// <summary>The sheets stand in another order.</summary>
    [JsonStringEnumMemberName("order")]
    Order,
}

/// <summary>One line of a plan's history, e.g. "Ground floor: new drawing". The names in JSON are fixed, so a view can hold it whatever the application's settings are.</summary>
/// <remarks>It is for a page, so its ids are plain ones.</remarks>
public sealed record PlanChange
{
    /// <summary>What happened. A sheet two things happened to has two lines.</summary>
    [JsonPropertyName("what")]
    public required PlanChangeKind What { get; init; }

    /// <summary>The sheet; none for <see cref="PlanChangeKind.Order"/>.</summary>
    [JsonPropertyName("sheet"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Sheet { get; init; }

    /// <summary>What it is called now; a removed one, what it was called.</summary>
    [JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    /// <summary>What a renamed sheet was called.</summary>
    [JsonPropertyName("was"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Was { get; init; }

    /// <summary>The new drawing, of an added sheet too. Show it alone, without today's entries.</summary>
    [JsonPropertyName("picture"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Picture { get; init; }

    /// <summary>The old drawing, of a removed sheet too. Its file is still there.</summary>
    [JsonPropertyName("pictureWas"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PictureWas { get; init; }
}

/// <summary>Says what changed between two versions of a plan, for its history.</summary>
public static class PlanChanges
{
    /// <summary>Compares two versions.</summary>
    /// <param name="before">The older one; <see langword="null"/>: none yet.</param>
    /// <param name="after">The newer one; <see langword="null"/>: the plan was taken away.</param>
    /// <returns>The changes in the order of the new sheets, then what is gone, then the order. Empty when both say the same.</returns>
    public static IReadOnlyList<PlanChange> Between(PlanSheets? before, PlanSheets? after)
    {
        before ??= PlanSheets.Empty;
        after ??= PlanSheets.Empty;
        var changes = new List<PlanChange>();
        foreach (var now in after.Sheets)
        {
            if (before.Find(now.Id) is not { } old)
            {
                changes.Add(new() { What = PlanChangeKind.Added, Sheet = now.Id.Value, Name = now.Name, Picture = now.Picture.Id.Value });
                continue;
            }

            if (old.Name != now.Name)
                changes.Add(new() { What = PlanChangeKind.Renamed, Sheet = now.Id.Value, Name = now.Name, Was = old.Name });
            if (old.Picture.Id != now.Picture.Id)
                changes.Add(new() { What = PlanChangeKind.Drawing, Sheet = now.Id.Value, Name = now.Name, Picture = now.Picture.Id.Value, PictureWas = old.Picture.Id.Value });
            else if (old.Picture.Small != now.Picture.Small)
                changes.Add(new() { What = PlanChangeKind.Small, Sheet = now.Id.Value, Name = now.Name });
        }

        changes.AddRange(before.Sheets.Where(s => after.Find(s.Id) is null).Select(static s => new PlanChange { What = PlanChangeKind.Removed, Sheet = s.Id.Value, Name = s.Name, PictureWas = s.Picture.Id.Value }));
        if (!before.Sheets.Where(s => after.Find(s.Id) is not null).Select(static s => s.Id).SequenceEqual(after.Sheets.Where(s => before.Find(s.Id) is not null).Select(static s => s.Id)))
            changes.Add(new() { What = PlanChangeKind.Order });
        return changes;
    }
}
