using System.Text.Json.Serialization;
using Tarol.Kernel;

namespace Tarol.Audit;

/// <summary>What a row of the change log records (TN-64); written as its name in JSON.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AuditKind>))]
public enum AuditKind
{
    /// <summary>The first value of a field of a new object (the first event of a stream or entity that names it), or a new object's first event without an audited member (no field). With an <c>[AuditItem]</c>: of a new item.</summary>
    Created,

    /// <summary>A field took another value, or an event that changed no audited field happened (no field).</summary>
    Changed,

    /// <summary>An <c>[AuditRemoved]</c> event removed the object, or the item it names.</summary>
    Removed,

    /// <summary>A granted read of a <c>Sensitive</c> view, list or row query (from Tarol.Security's access observer, AU-5).</summary>
    Read,

    /// <summary>A refused change or read of an authenticated caller (AU-5: anonymous refusals are only counted).</summary>
    Denied,
}

/// <summary>
/// One row of the change log: who changed which field of which object when, from what to what (TN-64). <see cref="Before"/> and
/// <see cref="After"/> are JSON values; a <c>[PersonalData]</c> value reads as <c>null</c> once its subject is erased.
/// </summary>
/// <param name="Id">The row's id: derived from the event and the field, so a rebuild writes the same rows; among rows of one time a later event's is greater.</param>
/// <param name="Tenant">The tenant (<see cref="Guid.Empty"/> for none).</param>
/// <param name="At">When the store recorded it.</param>
/// <param name="Kind">What it records.</param>
/// <param name="Actor">Who.</param>
/// <param name="StreamType">The aggregate's stream type.</param>
/// <param name="Target">The object: the entity of an entity event, else the stream.</param>
/// <param name="Field">The field (the member's JSON name); <see langword="null"/> for <see cref="AuditKind.Removed"/>, reads, denials and an event that changed no audited field (it has none, or repeats their values).</param>
/// <param name="Before">The field's value before (JSON), or <see langword="null"/>.</param>
/// <param name="After">The field's value after (JSON), or <see langword="null"/>.</param>
public sealed record AuditEntry(Guid Id, Guid Tenant, DateTimeOffset At, AuditKind Kind, Actor Actor, string StreamType, Guid Target, string? Field,
    string? Before, string? After)
{
    /// <summary>The stream of the object (the object itself for a stream event).</summary>
    public Guid Stream { get; init; }

    /// <summary>
    /// The item of a list inside the object the row is about, for an event with an <c>[AuditItem]</c> member: a text or an id as it is,
    /// any other key as its JSON; <see langword="null"/> for a row about the object itself.
    /// </summary>
    public string? Item { get; init; }

    /// <summary>The stored event type alias (<c>child.registered</c>), or the intent of a read or denial (<c>Read&lt;Child&gt;</c>).</summary>
    public string? Event { get; init; }

    /// <summary>When the fact happened on the device (AU-3 (b)): an <c>[AuditTime]</c> member, else <c>Tarol-Captured-At</c>.</summary>
    public DateTimeOffset? CapturedAt { get; init; }

    /// <summary>The device that captured it (<c>Tarol-Device</c>), if any.</summary>
    public string? Device { get; init; }

    /// <summary>The application the change came through (<c>OperationContext.Client</c>: the client id of the caller's token), if known;
    /// not recorded for a read or denial.</summary>
    public string? Client { get; init; }

    /// <summary>The view, list or row query of a read or denial.</summary>
    public string? View { get; init; }

    /// <summary>The refusal's code of a denial.</summary>
    public string? Code { get; init; }
}

/// <summary>
/// A query of the change log, newest first (TN-64, AU-4). The tenant is the caller's, never the request's; every filter is optional
/// and all must hold.
/// </summary>
public sealed record AuditQuery
{
    /// <summary>The largest page (200).</summary>
    public const int MaxLimit = 200;

    /// <summary>The most objects of <see cref="Targets"/> (100).</summary>
    public const int MaxTargets = 100;

    /// <summary>One object's history.</summary>
    public Guid? Target { get; init; }

    /// <summary>
    /// Several objects' history in one list (a system, its components and their links): rows whose target is any of them, newest first,
    /// one cursor over all (1 … <see cref="MaxTargets"/>; empty = no filter). With <see cref="Target"/> as well, both must hold.
    /// </summary>
    public IReadOnlyList<Guid>? Targets { get; init; }

    /// <summary>One actor's rows (<see cref="Actor.Id"/>).</summary>
    public string? Actor { get; init; }

    /// <summary>One aggregate type's rows.</summary>
    public string? StreamType { get; init; }

    /// <summary>One field's rows.</summary>
    public string? Field { get; init; }

    /// <summary>The rows of one item of a list inside the objects, as <see cref="AuditEntry.Item"/> names it; name the object too, a key is unique in its list only.</summary>
    public string? Item { get; init; }

    /// <summary>One kind of row.</summary>
    public AuditKind? Kind { get; init; }

    /// <summary>
    /// Several kinds in one list, e.g. <see cref="AuditKind.Created"/>, <see cref="AuditKind.Changed"/> and <see cref="AuditKind.Removed"/>
    /// for the changes without reads and refusals (empty = no filter). With <see cref="Kind"/> as well, both must hold.
    /// </summary>
    public IReadOnlyList<AuditKind>? Kinds { get; init; }

    /// <summary>Rows recorded at or after this time.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Rows recorded at or before this time.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>The cursor of the previous page (<see cref="AuditPage.Next"/>).</summary>
    public string? After { get; init; }

    /// <summary>The page size (1 … <see cref="MaxLimit"/>, default 50).</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>A page of the change log.</summary>
/// <param name="Items">The rows, newest first, personal values opened (erased: <c>null</c>).</param>
/// <param name="Next">The cursor of the next page, or <see langword="null"/>.</param>
public sealed record AuditPage(IReadOnlyList<AuditEntry> Items, string? Next);
