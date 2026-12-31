using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Tarol.Primitives.Generators;

internal enum TypeKind
{
    Root,
    Entity,
    Event,
}

internal enum EventKind
{
    None,
    RootEvent,
    EntityEvent,
    Created,
    CreatedIn,
    Deleted,
}

/// <summary>A containing type to re-open around generated code (<c>partial class Outer { … }</c>).</summary>
internal sealed record ContainerModel(string Keyword, string Name);

/// <summary>An <c>EntitySet&lt;T&gt;</c> or <c>EntityRef&lt;T&gt;</c> member of a root or entity; <paramref name="StateName"/> is its JSON name.</summary>
internal sealed record ContainerMember(string Name, string Child, bool IsRef, bool IsField, string StateName, LocationInfo? Location);

/// <summary>How a stored field is written: directly with the writer/reader, or through the options' resolver chain.</summary>
internal enum StateKind
{
    Json,
    String,
    Bool,
    Number,
    Guid,
    DateTime,
    DateTimeOffset,
    Enum,
    Id,
}

/// <summary>A wrapper around a directly written value: <c>T?</c> (value types) or <c>Option&lt;T&gt;</c>.</summary>
internal enum StateWrap
{
    None,
    Nullable,
    Option,
}

/// <summary>
/// One captured field of a root or entity: the CLR field (a backing field or a plain field), its JSON name, its type, how it
/// is written, and its shape descriptor for the schema hash; <paramref name="Personal"/> when it is <c>[PersonalData]</c>,
/// with the C# name of its <paramref name="Subject"/> member (<see langword="null"/> = the stream id).
/// </summary>
internal sealed record StateField(
    string Field,
    string Member,
    string Name,
    string Type,
    StateKind Kind,
    StateWrap Wrap,
    string Value,
    string ReadMethod,
    string EnumUnderlying,
    EquatableArray<string> EnumMembers,
    string Shape,
    LocationInfo? Location,
    bool Personal = false,
    string? Subject = null);

/// <summary>
/// A <c>[PersonalData]</c> member of an event or a state object: its C# name, its pinned JSON name (or <see langword="null"/>
/// for the naming policy), and the member holding its subject (C# and pinned JSON name; <see langword="null"/> = the stream id).
/// </summary>
/// <summary>An event's audit marks (TN-64): excluded, removing, the members left out, the device-time member.</summary>
internal sealed record AuditModel(bool Excluded, bool Removed, EquatableArray<PersonalModel> NotAudited, PersonalModel? Time, PersonalModel? Item = null);

internal sealed record PersonalModel(string Name, string? JsonName, string? Subject, string? SubjectJsonName);

/// <summary>An <c>On(TEvent)</c> handler; <paramref name="Assigns"/> are the lifecycle members it assigns.</summary>
internal sealed record HandlerModel(string Event, LocationInfo? Location, EquatableArray<string> Assigns = default);

/// <summary>
/// A field of a root or entity whose type is a <c>[Lifecycle]</c> enum: the CLR field (for the accessor), the member name
/// (for messages), the enum, its generated class and its initial state (fully qualified).
/// </summary>
internal sealed record LifecycleField(string Field, string Member, string Enum, string Class);

/// <summary>
/// One root, entity or event, as strings and value types only (no symbols, no <see cref="Location"/>), so the per-type
/// transform is cached; grouped per aggregate by <see cref="RootKey"/>.
/// </summary>
internal sealed record TypeModel(
    TypeKind Kind,
    string RootKey,
    string FullName,
    string Name,
    string HintName,
    string? Namespace,
    EquatableArray<ContainerModel> Containers,
    bool CanEmit,
    // root and entity
    EquatableArray<ContainerMember> Members,
    EquatableArray<HandlerModel> Handlers,
    EquatableArray<string> Invariants,
    bool HasIdConstructor,
    EquatableArray<StateField> StateFields,
    bool LoadByReplay,
    EquatableArray<LifecycleField> LifecycleFields,
    // event
    EventKind EventKind,
    string? Target,
    string? Parent,
    bool IsAbstract,
    EquatableArray<string> Bases,
    string Alias,
    int AliasVersion,
    LocationInfo? Location,
    EquatableArray<DiagnosticInfo> Diagnostics,
    // event: its [PersonalData] members; root: its [Retention(Days)] (0 = none)
    EquatableArray<PersonalModel> Personal = default,
    int RetentionDays = 0,
    bool PerTenant = false,
    // event: its audit marks (TN-64); null = every member audited
    AuditModel? Audit = null,
    // root: its [Unique] keys (C-16)
    EquatableArray<UniqueModel> Uniques = default)
{
    public TypeModel WithoutLocations() => this with
    {
        Location = null,
        Diagnostics = default,
        Members = new EquatableArray<ContainerMember>(Members.Select(static m => m with { Location = null }).ToImmutableArray()),
        Handlers = new EquatableArray<HandlerModel>(Handlers.Select(static h => h with { Location = null }).ToImmutableArray()),
        StateFields = new EquatableArray<StateField>(StateFields.Select(static f => f with { Location = null }).ToImmutableArray()),
    };
}

/// <summary>Every type of one aggregate, sorted by full name (equatable, so the aggregate is regenerated only when it changes).</summary>
internal sealed record AggregateModel(TypeModel Root, EquatableArray<TypeModel> Entities, EquatableArray<TypeModel> Events)
{
    public AggregateModel WithoutLocations() => new(
        Root.WithoutLocations(),
        new EquatableArray<TypeModel>(Entities.Select(static e => e.WithoutLocations()).ToImmutableArray()),
        new EquatableArray<TypeModel>(Events.Select(static e => e.WithoutLocations()).ToImmutableArray()));
}

/// <summary>An equatable diagnostic for the pipeline.</summary>
internal sealed record DiagnosticInfo(string Id, LocationInfo? Location, EquatableArray<string> Arguments)
{
    public static DiagnosticInfo Create(DiagnosticDescriptor descriptor, LocationInfo? location, params string[] arguments)
        => new(descriptor.Id, location, new EquatableArray<string>(arguments.ToImmutableArray()));

    public Diagnostic ToDiagnostic()
    {
        var args = new object[Arguments.Count];
        var i = 0;
        foreach (var argument in Arguments)
            args[i++] = argument;
        return Diagnostic.Create(Diagnostics.ById(Id), Location?.ToLocation(), args);
    }
}
