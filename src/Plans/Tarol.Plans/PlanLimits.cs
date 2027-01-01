using System.Text.Json.Serialization;
using Tarol.Files;

namespace Tarol.Plans;

/// <summary>What a field allows in its plan. The names in JSON are fixed, so an application can keep them in an event or send them in a view.</summary>
[JsonNumberHandling(JsonNumberHandling.Strict)]
public sealed record PlanRules
{
    /// <summary>The most sheets; <see langword="null"/> or more than <see cref="PlanLimits.MaxSheets"/>: that many.</summary>
    [JsonPropertyName("max"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Max { get; init; }
}

/// <summary>What a plan may hold at most, whatever its field's rules say. The page has the same numbers.</summary>
public static class PlanLimits
{
    /// <summary>The width of a sheet's first picture in the measure of its places.</summary>
    public const int Unit = 10_000;

    /// <summary>Sheets of a plan.</summary>
    public const int MaxSheets = 50;

    /// <summary>UTF-16 units of a sheet's name.</summary>
    public const int MaxName = 80;

    /// <summary>Pixels on the longer side of a small picture.</summary>
    public const int MaxSmallSide = 1_600;

    /// <summary>Errors one check names.</summary>
    public const int MaxErrors = 20;

    /// <summary>The upload of a picture: JPEG, PNG or WebP, at most 10 MiB and 25 million pixels, stored without the camera's data.</summary>
    public static FileRules Picture => FileRules.Pictures;

    /// <summary>The upload of a small picture (<see cref="PlanPicture.Small"/>): as <see cref="Picture"/>, at most 1 MiB.</summary>
    public static FileRules Small { get; } = FileRules.Pictures with { MaxBytes = 1024 * 1024 };
}
