using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Tarol.Queries.Generators;

/// <summary>One When: the event (fully qualified), whether it takes the RecordedEvent too, and its inheritance depth.</summary>
internal sealed record WhenModel(string Event, bool WithRecorded, int Depth);

/// <summary>One typed column: member, column name, ColumnType member, stored CLR type (the element type of an array column), getter expression over 'r'.</summary>
internal sealed record ColumnModel(string Member, string Column, string Type, string ValueType, string Getter, bool Nullable, bool Sortable, bool Array = false);

/// <summary>One copied member (<c>[From&lt;TFrom&gt;(reference, member)]</c>): the member, the reference member, the referenced row (fully qualified), its member, the value type and the empty value.</summary>
internal sealed record CopyModel(string Member, string Reference, string From, string FromMember, string ValueType, string Empty);

/// <summary>
/// One rollup member (<c>[Count&lt;TFrom&gt;(reference)]</c>, <c>[Collect&lt;TFrom&gt;(reference, member)]</c>, Tarol Atlas 07;
/// <c>[Max&lt;TFrom&gt;]</c>, <c>[Min&lt;TFrom&gt;]</c>, Tarol Atlas D-21): the member, its kind (Count, Collect, Max, Min), the referencing
/// row (fully qualified), its reference member, the collected member (null for a count), the filter member, and the element type of a
/// collection.
/// </summary>
internal sealed record RollupModel(string Member, string Kind, string From, string Reference, string? Of, string? Where, string? Element)
{
    /// <summary>A max or min: the member's type (nullable, fully qualified) and the conversion of a stored value over <c>v</c>.</summary>
    public string? ValueType { get; init; }

    /// <summary>A max or min: the stored value (<c>object v</c>) converted to the member's type.</summary>
    public string? FromStored { get; init; }

    /// <summary>A max or min within a hierarchy (§27): the row's parent member, and the bool member a row below must hold.</summary>
    public string? Within { get; init; }

    /// <summary>See <see cref="Within"/>.</summary>
    public string? WithinWhere { get; init; }

    /// <summary>§29: the column of this row the reference is matched to instead of its id.</summary>
    public string? On { get; init; }

    /// <summary>§29: the second reference of the referencing row.</summary>
    public string? AndReference { get; init; }

    /// <summary>§29: the column of this row the second reference is matched to.</summary>
    public string? AndOn { get; init; }

    /// <summary>§29: the reference is the referencing row's own Id (read by a generated <c>ReferenceKey</c>).</summary>
    public bool ReferenceKey { get; init; }
}

/// <summary>What the source is emitted from: no locations, no symbols, no bodies.</summary>
internal sealed record ProjectionModel(
    string? Namespace,
    EquatableArray<string> ContainingTypes,
    string Name,
    string FullName,
    string ProjectionName,
    int Version,
    string Aggregate,
    EquatableArray<WhenModel> Creators,
    EquatableArray<WhenModel> Updaters,
    EquatableArray<ColumnModel> Columns)
{
    /// <summary>The row has <c>static TRow Empty(RecordedEvent r)</c>: the start of an instance <c>When</c> on a new stream (TN-54).</summary>
    public bool HasEmpty { get; init; }

    /// <summary><c>[Projection(…, PerEntity = true)]</c>: one row per entity (TN-54, P-1).</summary>
    public bool PerEntity { get; init; }

    /// <summary><c>[Projection(…, Sql = true)]</c>: an <c>ISqlProjection&lt;TRow&gt;</c> writes the rows (TN-54, P-2).</summary>
    public bool Sql { get; init; }

    /// <summary>The copied members (<c>[From&lt;TFrom&gt;]</c>, Tarol Atlas 03).</summary>
    public EquatableArray<CopyModel> Copies { get; init; } = new(ImmutableArray<CopyModel>.Empty);

    /// <summary>The rollup members (<c>[Count&lt;TFrom&gt;]</c>, <c>[Collect&lt;TFrom&gt;]</c>, Tarol Atlas 07).</summary>
    public EquatableArray<RollupModel> Rollups { get; init; } = new(ImmutableArray<RollupModel>.Empty);

    public string HintName => (Namespace is null ? "" : Namespace + ".") + string.Join(".", ContainingTypes.Select(static c => c.Substring(c.LastIndexOf(' ') + 1))) + (ContainingTypes.IsEmpty ? "" : ".") + Name + ".Projection.g.cs";
}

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

/// <summary>The transform's result: the model to emit from (if any) and the diagnostics.</summary>
internal sealed record Discovered(ProjectionModel? Model, EquatableArray<DiagnosticInfo> Diagnostics);
