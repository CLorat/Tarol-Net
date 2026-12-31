using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Tarol.Audit;

/// <summary>Who wrote a row, as <c>MapAudit</c> answers it.</summary>
/// <param name="Kind"><c>User</c>, <c>Service</c>, <c>System</c> or <c>Anonymous</c>.</param>
/// <param name="Id">The actor's id.</param>
public sealed record AuditActorView(string Kind, string Id)
{
    /// <summary>The user a service acted for, if any.</summary>
    public string? OnBehalfOf { get; init; }
}

/// <summary>
/// A row of <c>MapAudit</c>'s answer (<c>{ "items": [AuditRow…], "next": … }</c>): the shape its OpenAPI document declares, so a
/// generated client types it. <see cref="Before"/> and <see cref="After"/> are the member's JSON values; absent members are
/// <see langword="null"/>.
/// </summary>
/// <param name="Id">The row's id.</param>
/// <param name="At">When the store recorded it.</param>
/// <param name="Kind">What it records.</param>
/// <param name="Actor">Who.</param>
/// <param name="StreamType">The aggregate's stream type (a read's or denial's: the aggregate's name).</param>
/// <param name="Target">The object: the entity of an entity event, else the stream.</param>
/// <param name="Stream">The stream of the object.</param>
/// <param name="Before">The field's value before, or <see langword="null"/>.</param>
/// <param name="After">The field's value after, or <see langword="null"/>.</param>
public sealed record AuditRow(Guid Id, DateTimeOffset At, AuditKind Kind, AuditActorView Actor, string StreamType, Guid Target, Guid Stream,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonNode? Before, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonNode? After)
{
    /// <summary>The event type alias, or the intent of a read or denial.</summary>
    public string? Event { get; init; }

    /// <summary>The field; absent for a removal, a read, a denial and an event that changed no audited field.</summary>
    public string? Field { get; init; }

    /// <summary>The item of a list inside the object the row is about (a text or an id as it is, any other key as its JSON); absent for a row about the object itself.</summary>
    public string? Item { get; init; }

    /// <summary>When the fact happened on the device, if known.</summary>
    public DateTimeOffset? CapturedAt { get; init; }

    /// <summary>The device that captured it, if any.</summary>
    public string? Device { get; init; }

    /// <summary>The application the change came through (<c>OperationContext.Client</c>: the client id of the caller's token), if known;
    /// not recorded for a read or denial.</summary>
    public string? Client { get; init; }

    /// <summary>The view, list or row query of a read or denial.</summary>
    public string? View { get; init; }

    /// <summary>The refusal's code of a denial.</summary>
    public string? Code { get; init; }
}

/// <summary>The source-generated JSON of <c>MapAudit</c>'s declared answer (no reflection; the OpenAPI document reads it).</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AuditRow))]
public sealed partial class AuditJsonContext : JsonSerializerContext;
