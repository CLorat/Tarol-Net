using Microsoft.CodeAnalysis;

namespace Tarol.Queries.Generators;

internal static class Diagnostics
{
    private const string Category = "Tarol.Queries";

    /// <summary>TQRY001: [Projection] on a type the generator cannot implement IProjection on.</summary>
    public static readonly DiagnosticDescriptor Declaration = new(
        "TQRY001", "Unsupported projection declaration",
        "[Projection] on '{0}': {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: "A projection is a non-generic partial record class (every containing type partial too) with a name of lowercase letters, digits and hyphens (at most 40, starting with a letter) and a Version of 1 or more.");

    /// <summary>TQRY002: no static When creating the row, or two When for one event.</summary>
    public static readonly DiagnosticDescriptor Creation = new(
        "TQRY002", "Projection has no creating When, or two When for one event",
        "'{0}': {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: "A static When(TEvent) or When(TEvent, RecordedEvent) returning the row creates a stream's row from its first relevant event; instance When methods return the next row. One static and one instance When at most per event type.");

    /// <summary>TQRY003: a When the switch cannot call.</summary>
    public static readonly DiagnosticDescriptor When = new(
        "TQRY003", "When is not an event handler of the projection",
        "'{0}.When({1})': {2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: "A When takes a concrete event of the projection's one aggregate (an AggregateRoot<T> or Entity<T, _> event), optionally followed by RecordedEvent, and returns the row record. All Whens of a projection read the same aggregate.");

    /// <summary>TQRY004: [Sort] on a member that is no sortable column.</summary>
    public static readonly DiagnosticDescriptor Sort = new(
        "TQRY004", "Sort member has no sortable column",
        "[Sort] on '{0}.{1}': {2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: "A sort is a non-nullable scalar member (Guid, string, bool, short, int, long, decimal, double, DateTimeOffset or an enum) whose column name is not tenant, id, version or doc.");

    /// <summary>TQRY007: [From&lt;TFrom&gt;] that cannot be kept as a copy of a referenced row.</summary>
    public static readonly DiagnosticDescriptor Copy = new(
        "TQRY007", "Copied member is not a copy of a referenced row",
        "[From] on '{0}.{1}': {2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: "[From<TFrom>(reference, member)] copies a member of another row projection's row (per stream, not SQL, not the row itself): reference names a Guid or Guid? column of this row holding the referenced row's id, member a scalar column of TFrom of exactly this member's type (not a rollup), and this member is a scalar column with an init or set accessor.");

    /// <summary>TQRY008: [Count&lt;TFrom&gt;], [Collect&lt;TFrom&gt;], [Max&lt;TFrom&gt;] or [Min&lt;TFrom&gt;] that cannot be kept as a rollup over a referencing projection.</summary>
    public static readonly DiagnosticDescriptor Rollup = new(
        "TQRY008", "Rollup member is not a rollup over a referencing projection",
        "[{0}] on '{1}.{2}': {3}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: "[Count<TFrom>(reference)] counts and [Collect<TFrom>(reference, member)] collects the rows of another row projection (not SQL, not the row itself) whose reference column (Guid, Guid? or a list of Guid) holds this row's id; Where names a bool column of TFrom. A count is an int member, a collection an IReadOnlyList<T> or T[] of Guid, string, short, int or long whose source member is a column of T, T? or a list of T (or Id). [Max<TFrom>(reference, member)] and [Min<TFrom>(reference, member)] keep the highest or lowest value of a scalar column of TFrom of type T or T?, where T is an enum whose values rise in declaration order, short, int, long, decimal, DateOnly, DateTimeOffset or string, and the member is T?. Reference, Where and member are no rollups themselves, and the member has a public init or set accessor. A max or min may name Within, a Guid or Guid? column of the row itself holding its parent (not a rollup, not a copy), and WithinWhere, a bool column of the row itself a row below must hold.");

    public static DiagnosticDescriptor ById(string id) => id switch
    {
        "TQRY008" => Rollup,
        "TQRY001" => Declaration,
        "TQRY002" => Creation,
        "TQRY003" => When,
        "TQRY007" => Copy,
        _ => Sort,
    };
}
