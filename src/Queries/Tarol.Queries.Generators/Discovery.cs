using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tarol.Queries.Generators;

/// <summary>
///     Turns a <c>[Projection]</c> record into a <see cref="ProjectionModel"/> of names and types only: its When methods
///     (signatures, never bodies) and its scalar members as typed columns.
/// </summary>
internal static class Discovery
{
    public const string AttributeName = "Tarol.Queries.ProjectionAttribute";
    private const string SortName = "Tarol.Queries.SortAttribute";
    private const string FromName = "Tarol.Queries.FromAttribute<TFrom>";
    private const string CountName = "Tarol.Queries.CountAttribute<TFrom>";
    private const string CollectName = "Tarol.Queries.CollectAttribute<TFrom>";
    private const string MaxName = "Tarol.Queries.MaxAttribute<TFrom>";
    private const string MinName = "Tarol.Queries.MinAttribute<TFrom>";
    private const string RecordedName = "Tarol.Primitives.RecordedEvent";
    private const string DomainEventName = "Tarol.Primitives.DomainEvent";

    private static readonly SymbolDisplayFormat Qualified = SymbolDisplayFormat.FullyQualifiedFormat;
    private static readonly Regex ValidName = new("^[a-z][a-z0-9-]{0,39}$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Reserved = new(System.StringComparer.Ordinal) { "tenant", "id", "version", "doc" };

    public static Discovered Transform(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        if (context.TargetSymbol is not INamedTypeSymbol type)
            return None;
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var attribute = context.Attributes[0];
        var location = LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation()
                                         ?? type.Locations.FirstOrDefault() ?? Location.None);

        var declaration = Declaration(type, cancellationToken);
        if (declaration is not null)
            return Fail(DiagnosticInfo.Create(Diagnostics.Declaration, location, type.Name, declaration));

        var name = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;
        var version = 1;
        var perEntity = false;
        var sql = false;
        var guarded = false;
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == "Version" && argument.Value.Value is int v)
                version = v;
            if (argument.Key == "PerEntity" && argument.Value.Value is bool e)
                perEntity = e;
            if (argument.Key == "Sql" && argument.Value.Value is bool q)
                sql = q;
            if (argument.Key == "Aggregate" && argument.Value.Value is not null)
                guarded = true;
        }
        if (name is null || !ValidName.IsMatch(name))
            return Fail(DiagnosticInfo.Create(Diagnostics.Declaration, location, type.Name,
                $"the name '{name}' must be lowercase letters, digits and hyphens, at most 40, starting with a letter"));
        if (version < 1)
            return Fail(DiagnosticInfo.Create(Diagnostics.Declaration, location, type.Name, $"the Version {version} must be 1 or more"));
        if (guarded && !sql)
            return Fail(DiagnosticInfo.Create(Diagnostics.Declaration, location, type.Name, "Aggregate names the read grant of an SQL projection's rows (Sql = true); a row projection's aggregate is its events'"));
        if (sql && perEntity)
            return Fail(DiagnosticInfo.Create(Diagnostics.Declaration, location, type.Name, "an SQL projection (Sql = true) keys its rows itself; it cannot be PerEntity"));

        // the When methods
        var creators = new List<(WhenModel Model, LocationInfo? Location)>();
        var updaters = new List<(WhenModel Model, LocationInfo? Location)>();
        string? aggregate = null;
        foreach (var method in type.GetMembers("When").OfType<IMethodSymbol>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (method.MethodKind != MethodKind.Ordinary)
                continue;
            var at = LocationInfo.From(method.Locations.FirstOrDefault() ?? Location.None);
            var shown = string.Join(", ", method.Parameters.Select(p => p.Type.Name));
            if (sql)
            {
                // TN-54 (P-2): its ISqlProjection<TRow> writes the rows; a When would never run
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.When, at, type.Name, shown,
                    $"an SQL projection (Sql = true) has no When methods: its ISqlProjection<{type.Name}> writes the rows"));
                continue;
            }
            var (why, eventAggregate, when) = When(method, type);
            if (why is null && aggregate is not null && eventAggregate != aggregate)
                why = $"all events of a projection come from one aggregate; this one is of {Simple(eventAggregate!)}, the first of {Simple(aggregate)}";
            if (why is not null)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.When, at, type.Name, shown, why));
                continue;
            }
            aggregate ??= eventAggregate;
            (method.IsStatic ? creators : updaters).Add((when!, at));
        }
        foreach (var list in new[] { creators, updaters })
            foreach (var group in list.GroupBy(w => w.Model.Event).Where(g => g.Count() > 1))
                foreach (var duplicate in group.Skip(1))
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.Creation, duplicate.Location, type.Name,
                        $"two {(list == creators ? "static" : "instance")} When methods for {Simple(group.Key)}; keep one"));
        // TN-54 (Tatalu FB-F01.2-2): a start row for a stream whose first event varies
        var hasEmpty = false;
        foreach (var empty in type.GetMembers("Empty").OfType<IMethodSymbol>().Where(static m => m.MethodKind == MethodKind.Ordinary))
        {
            if (empty.IsStatic && !empty.IsGenericMethod && SymbolEqualityComparer.Default.Equals(empty.ReturnType, type)
                && empty.Parameters.Length == 1 && empty.Parameters[0].RefKind == RefKind.None && empty.Parameters[0].Type.ToDisplayString() == RecordedName)
                hasEmpty = true;
            else
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.When, LocationInfo.From(empty.Locations.FirstOrDefault() ?? Location.None), type.Name,
                    string.Join(", ", empty.Parameters.Select(p => p.Type.Name)), $"the start row is 'public static {type.Name} Empty(RecordedEvent r)'"));
        }
        if (!sql && creators.Count == 0 && !hasEmpty && diagnostics.Count == 0)
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.Creation, location, type.Name,
                $"no static When creates the row; add 'public static {type.Name} When(<event> e, RecordedEvent r)' for the stream's first event, or 'public static {type.Name} Empty(RecordedEvent r)' to start every instance When"));
        if (!sql && aggregate is null && diagnostics.Count == 0)
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.Creation, location, type.Name, "no When names an event, so the stream is unknown"));

        // the columns
        var columns = new List<ColumnModel>();
        var parameters = type.InstanceConstructors.Where(c => c.Parameters.Length > 0)
            .SelectMany(c => c.Parameters).ToList();
        foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
        {
            if (property.IsStatic || property.IsIndexer || property.DeclaredAccessibility != Accessibility.Public || property.GetMethod is null
                || property.Name == "EqualityContract")
                continue;
            var sort = HasSort(property) || parameters.Any(p => p.Name == property.Name && HasSort(p));
            var column = Snake(property.Name);
            var mapped = Column(property.Type);
            string? problem = null;
            if (Reserved.Contains(column))
                problem = $"the column name '{column}' is reserved for the key (tenant, id, version, doc); the member stays in the row's jsonb";
            else if (mapped is null)
                problem = $"{property.Type.ToDisplayString()} has no column type (Guid, string, bool, short, int, long, decimal, double, DateTimeOffset, DateOnly, TimeOnly, enum, or an array of Guid, string, short, int, long, enum)";
            else if (mapped.Value.Array)
                problem = "an array column takes set filters only; it cannot be a sort";
            else if (mapped.Value.Nullable)
                problem = "a sort column cannot be nullable";
            if (problem is not null)
            {
                if (sort)
                    diagnostics.Add(DiagnosticInfo.Create(Diagnostics.Sort,
                        LocationInfo.From(property.Locations.FirstOrDefault() ?? Location.None), type.Name, property.Name, problem));
                if (mapped is null || Reserved.Contains(column))
                    continue;
            }
            var (columnType, valueType, getter, nullable, array) = mapped!.Value;
            columns.Add(new ColumnModel(property.Name, column, columnType, valueType, getter.Replace("{0}", "r." + property.Name), nullable, sort && !nullable && !array, array));
        }

        // the copies (Tarol Atlas 03): [From<TFrom>(reference, member)] on a property or its positional parameter
        var copies = new List<CopyModel>();
        foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var from = FromOf(property) ?? parameters.Where(p => p.Name == property.Name).Select(FromOf).FirstOrDefault(static a => a is not null);
            if (from is null)
                continue;
            var (copy, problem) = Copy(type, property, from, sql, columns);
            if (problem is not null)
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.Copy, LocationInfo.From(from.ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation()
                    ?? property.Locations.FirstOrDefault() ?? Location.None), type.Name, property.Name, problem));
            else
                copies.Add(copy!);
        }

        // the rollups (Tarol Atlas 07, D-21): [Count<TFrom>(reference)], [Collect<TFrom>(reference, member)], [Max<TFrom>(reference, member)] or
        // [Min<TFrom>(reference, member)] on a property or its positional parameter
        var rollups = new List<RollupModel>();
        foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = RollupsOf(property).Concat(parameters.Where(p => p.Name == property.Name).SelectMany(RollupsOf)).ToList();
            if (attributes.Count == 0)
                continue;
            var declared = attributes[0];
            var kind = KindOf(declared);
            var (rollup, problem) = attributes.Count > 1
                ? (null, "a member holds one rollup; declare another member for the second")
                : Rollup(type, property, declared, kind, sql, parameters);
            if (problem is not null)
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.Rollup, LocationInfo.From(declared.ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation()
                    ?? property.Locations.FirstOrDefault() ?? Location.None), kind, type.Name, property.Name, problem));
            else
                rollups.Add(rollup!);
        }

        if (diagnostics.Count > 0)
            return new Discovered(null, new EquatableArray<DiagnosticInfo>(diagnostics.ToImmutable()));
        var model = new ProjectionModel(
            type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString(),
            new EquatableArray<string>(Containing(type).ToImmutableArray()),
            type.Name,
            type.ToDisplayString(Qualified),
            name,
            version,
            aggregate ?? "",
            new EquatableArray<WhenModel>(creators.Select(c => c.Model).OrderByDescending(w => w.Depth).ThenBy(w => w.Event, System.StringComparer.Ordinal).ToImmutableArray()),
            new EquatableArray<WhenModel>(updaters.Select(c => c.Model).OrderByDescending(w => w.Depth).ThenBy(w => w.Event, System.StringComparer.Ordinal).ToImmutableArray()),
            new EquatableArray<ColumnModel>(columns.ToImmutableArray()))
        {
            HasEmpty = hasEmpty,
            PerEntity = perEntity,
            Sql = sql,
            Copies = new EquatableArray<CopyModel>(copies.ToImmutableArray()),
            Rollups = new EquatableArray<RollupModel>(rollups.ToImmutableArray()),
        };
        return new Discovered(model, new EquatableArray<DiagnosticInfo>(ImmutableArray<DiagnosticInfo>.Empty));
    }

    private static readonly Discovered None = new(null, new EquatableArray<DiagnosticInfo>(ImmutableArray<DiagnosticInfo>.Empty));

    private static Discovered Fail(DiagnosticInfo diagnostic) => new(null, new EquatableArray<DiagnosticInfo>(ImmutableArray.Create(diagnostic)));

    private static string? Declaration(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        if (!type.IsRecord || type.TypeKind != TypeKind.Class)
            return "a projection must be a partial record class (sealed partial record)";
        if (type.IsGenericType)
            return "a projection cannot be generic";
        if (type.IsFileLocal)
            return "a projection cannot be file-local";
        for (var current = type; current is not null; current = current.ContainingType)
        {
            var partial = current.DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancellationToken)).OfType<TypeDeclarationSyntax>()
                .Any(d => d.Modifiers.Any(SyntaxKind.PartialKeyword));
            if (!partial)
                return current.Equals(type, SymbolEqualityComparer.Default)
                    ? "it must be declared partial so that IProjection can be generated"
                    : $"its containing type '{current.Name}' must be declared partial";
            if (!current.Equals(type, SymbolEqualityComparer.Default) && current.IsGenericType)
                return $"its containing type '{current.Name}' cannot be generic";
        }
        return null;
    }

    /// <summary>Checks one When; returns why it is wrong, or its aggregate and model.</summary>
    private static (string? Why, string? Aggregate, WhenModel? Model) When(IMethodSymbol method, INamedTypeSymbol row)
    {
        if (method.IsGenericMethod)
            return ("a When cannot be generic", null, null);
        if (!SymbolEqualityComparer.Default.Equals(method.ReturnType, row))
            return ($"a When returns the row ({row.Name})", null, null);
        var parameters = method.Parameters;
        if (parameters.Length is not (1 or 2) || parameters.Any(p => p.RefKind != RefKind.None))
            return ("the parameters must be (TEvent) or (TEvent, RecordedEvent)", null, null);
        if (parameters.Length == 2 && parameters[1].Type.ToDisplayString() != RecordedName)
            return ($"the second parameter must be RecordedEvent, not {parameters[1].Type.Name}", null, null);
        if (parameters[0].Type is not INamedTypeSymbol domainEvent || domainEvent.IsAbstract || !IsDomainEvent(domainEvent))
            return ($"{parameters[0].Type.Name} is not a concrete event (a record deriving from an aggregate's or entity's Event, Created or Deleted)", null, null);
        var aggregate = AggregateOf(domainEvent);
        if (aggregate is null)
            return ($"{domainEvent.Name} is not an event of an aggregate (AggregateRoot<T>.Event or Entity<TRoot, T> events)", null, null);
        return (null, aggregate, new WhenModel(domainEvent.ToDisplayString(Qualified), parameters.Length == 2, Depth(domainEvent)));
    }

    private static bool IsDomainEvent(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
            if (current.ToDisplayString() == DomainEventName)
                return true;
        return false;
    }

    /// <summary>The aggregate whose stream holds the event: T of AggregateRoot&lt;T&gt;.Event, TRoot of Entity&lt;TRoot, T&gt; events.</summary>
    private static string? AggregateOf(INamedTypeSymbol domainEvent)
    {
        for (var current = domainEvent.BaseType; current is not null; current = current.BaseType)
        {
            if (current.ContainingType is not { } owner || owner.ContainingNamespace?.ToDisplayString() != "Tarol.Primitives")
                continue;
            if (owner.MetadataName == "AggregateRoot`1" && owner.TypeArguments.Length == 1)
                return owner.TypeArguments[0].ToDisplayString(Qualified);
            if (owner.MetadataName == "Entity`2" && owner.TypeArguments.Length == 2)
                return owner.TypeArguments[0].ToDisplayString(Qualified);
        }
        return null;
    }

    private static AttributeData? FromOf(ISymbol symbol)
        => symbol.GetAttributes().FirstOrDefault(static a => a.AttributeClass?.OriginalDefinition.ToDisplayString() == FromName);

    private static readonly SymbolDisplayFormat QualifiedNullable = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>Checks one [From]; returns its model or why it cannot be kept.</summary>
    private static (CopyModel? Model, string? Problem) Copy(INamedTypeSymbol row, IPropertySymbol property, AttributeData attribute, bool sql, List<ColumnModel> columns)
    {
        if (sql)
            return (null, "an SQL projection (Sql = true) writes its rows itself; copy in its SQL");
        if (attribute.AttributeClass is not { TypeArguments.Length: 1 } generic || generic.TypeArguments[0] is not INamedTypeSymbol from
            || attribute.ConstructorArguments.Length != 2
            || attribute.ConstructorArguments[0].Value is not string reference
            || attribute.ConstructorArguments[1].Value is not string member)
            return (null, "write [From<TFrom>(nameof(Reference), nameof(TFrom.Member))]");
        if (SymbolEqualityComparer.Default.Equals(from, row))
            return (null, "a row cannot copy from its own projection; the copy would wait for itself");
        var projection = from.GetAttributes().FirstOrDefault(static a => a.AttributeClass?.ToDisplayString() == AttributeName);
        if (projection is null)
            return (null, $"{from.Name} is not a [Projection] row");
        foreach (var argument in projection.NamedArguments)
        {
            if (argument.Key == "Sql" && argument.Value.Value is true)
                return (null, $"{from.Name} is an SQL projection's row (Sql = true); its rows have no feed events to keep the copy in step");
            if (argument.Key == "PerEntity" && argument.Value.Value is true)
                return (null, $"{from.Name} has a row per entity (PerEntity = true); copy from a projection with a row per stream");
        }
        var column = columns.FirstOrDefault(c => c.Member == property.Name);
        if (column is null || column.Array)
            return (null, $"{property.Type.ToDisplayString()} is no scalar column type, so the copy could neither be stored nor filtered");
        if (property.SetMethod is null || property.SetMethod.DeclaredAccessibility != Accessibility.Public)
            return (null, "the member needs a public init or set accessor ({ get; init; })");
        var target = row.GetMembers(reference).OfType<IPropertySymbol>().FirstOrDefault(static p => !p.IsStatic);
        if (target is null)
            return (null, $"'{reference}' is no member of {row.Name}; name the member holding the referenced row's id (nameof(System))");
        if (FromOf(target) is not null || row.InstanceConstructors.SelectMany(c => c.Parameters).Any(p => p.Name == reference && FromOf(p) is not null))
            return (null, $"the reference '{reference}' is itself a copy; copy the referenced row's copy instead (a chain of copies is kept in step)");
        var referenceType = target.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n ? n.TypeArguments[0] : target.Type;
        if (referenceType.ToDisplayString() != "System.Guid" || columns.All(c => c.Member != reference))
            return (null, $"the reference '{reference}' must be a Guid or Guid? column of {row.Name} (the referenced row's id)");
        var source = from.GetMembers(member).OfType<IPropertySymbol>()
            .FirstOrDefault(static p => !p.IsStatic && p.DeclaredAccessibility == Accessibility.Public && p.GetMethod is not null);
        if (source is null)
            return (null, $"'{member}' is no public member of {from.Name}");
        var sourceColumn = Column(source.Type);
        if (sourceColumn is null || sourceColumn.Value.Array || Reserved.Contains(Snake(member)))
            return (null, $"{from.Name}.{member} is no scalar column of {from.Name}");
        if (IsRollup(from, member))
            return (null, $"{from.Name}.{member} is a rollup ([Count], [Collect], [Max], [Min]); it changes without an event of {from.Name}, so a copy of it would go stale");
        if (!SymbolEqualityComparer.IncludeNullability.Equals(source.Type, property.Type))
            return (null, $"{from.Name}.{member} is {source.Type.ToDisplayString()}, the member {property.Type.ToDisplayString()}; the types must be the same");
        var empty = property.Type.SpecialType == SpecialType.System_String && !column.Nullable ? "\"\"" : "default";
        return (new CopyModel(property.Name, reference, from.ToDisplayString(Qualified), member, property.Type.ToDisplayString(QualifiedNullable), empty), null);
    }

    private static IEnumerable<AttributeData> RollupsOf(ISymbol symbol)
        => symbol.GetAttributes().Where(static a => a.AttributeClass?.OriginalDefinition.ToDisplayString() is CountName or CollectName or MaxName or MinName);

    private static string KindOf(AttributeData attribute) => attribute.AttributeClass!.OriginalDefinition.ToDisplayString() switch
    {
        CountName => "Count",
        CollectName => "Collect",
        MaxName => "Max",
        _ => "Min",
    };

    /// <summary>Whether <paramref name="member"/> of <paramref name="type"/> is a rollup (on the property or its positional parameter).</summary>
    private static bool IsCopy(INamedTypeSymbol type, string member, List<IParameterSymbol> parameters)
        => type.GetMembers(member).OfType<IPropertySymbol>().Any(static p => FromOf(p) is not null)
           || parameters.Any(p => p.Name == member && FromOf(p) is not null);

    private static bool IsRollup(INamedTypeSymbol type, string member)
        => type.GetMembers(member).OfType<IPropertySymbol>().Any(static p => RollupsOf(p).Any())
           || type.InstanceConstructors.SelectMany(static c => c.Parameters).Any(p => p.Name == member && RollupsOf(p).Any());

    /// <summary>A public instance property of <paramref name="type"/> with a getter, or null.</summary>
    private static IPropertySymbol? Readable(INamedTypeSymbol type, string member)
        => type.GetMembers(member).OfType<IPropertySymbol>()
            .FirstOrDefault(static p => !p.IsStatic && !p.IsIndexer && p.DeclaredAccessibility == Accessibility.Public && p.GetMethod is not null);

    private static ITypeSymbol Unwrap(ITypeSymbol type)
        => type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n ? n.TypeArguments[0] : type;

    /// <summary>The element of a T[] or IReadOnlyList&lt;T&gt; (null otherwise).</summary>
    private static ITypeSymbol? ElementOf(ITypeSymbol type)
        => type switch
        {
            IArrayTypeSymbol { Rank: 1 } a => a.ElementType,
            INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } list
                when list.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IReadOnlyList<T>" => list.TypeArguments[0],
            _ => null,
        };

    private static bool Collectable(ITypeSymbol element)
        => element.SpecialType is SpecialType.System_String or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64
           || element.ToDisplayString() == "System.Guid";

    /// <summary>
    /// The orderable type of a max or min member (Tarol Atlas D-21): <c>T?</c> of an enum whose values rise in declaration order, short,
    /// int, long, decimal, DateOnly, DateTimeOffset or string. Returns the conversion of a stored value <c>v</c> to <c>T</c>, or the problem.
    /// </summary>
    private static (string? FromStored, string? Problem) Orderable(ITypeSymbol type)
    {
        var display = type.ToDisplayString();
        var nullable = type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                       || (type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated);
        var plain = Unwrap(type);
        if (plain.TypeKind == TypeKind.Enum && plain is INamedTypeSymbol { EnumUnderlyingType: { } underlying } e)
        {
            if (underlying.SpecialType == SpecialType.System_UInt64)
                return (null, $"the enum {display} over ulong has no column");
            object? previous = null;
            foreach (var field in e.GetMembers().OfType<IFieldSymbol>().Where(static f => f.HasConstantValue))
            {
                var number = System.Convert.ToDecimal(field.ConstantValue, System.Globalization.CultureInfo.InvariantCulture);
                if (previous is decimal last && number <= last)
                    return (null, $"the values of {plain.ToDisplayString()} do not rise in declaration order ({field.Name} = {number}); a max or min orders an enum by its declaration order, which must be the order of its numbers");
                previous = number;
            }
            if (!nullable)
                return (null, $"the rollup type {display} is not nullable; a max or min is {display}? (null when no row matches, never a default member)");
            var stored = underlying.SpecialType is SpecialType.System_Int64 or SpecialType.System_UInt32 ? "long" : "int";
            return ($"({plain.ToDisplayString(Qualified)})({stored})v", null);
        }
        var known = plain.SpecialType is SpecialType.System_String or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64
                        or SpecialType.System_Decimal
                    || plain.ToDisplayString() is "System.DateOnly" or "System.DateTimeOffset";
        if (!known)
            return (null, $"the rollup type {display} is not orderable: a max or min is an enum, short, int, long, decimal, DateOnly, DateTimeOffset or string (nullable)");
        if (!nullable)
            return (null, $"the rollup type {display} is not nullable; a max or min is {display}? (null when no row matches)");
        return ($"({plain.ToDisplayString(Qualified)})v", null);
    }

    /// <summary>Checks one [Count], [Collect], [Max] or [Min]; returns its model or why it cannot be kept.</summary>
    private static (RollupModel? Model, string? Problem) Rollup(INamedTypeSymbol row, IPropertySymbol property, AttributeData attribute, string kind, bool sql,
        List<IParameterSymbol> parameters)
    {
        var count = kind == "Count";
        var extreme = kind is "Max" or "Min";
        if (sql)
            return (null, "an SQL projection (Sql = true) writes its rows itself; compute the rollup in its SQL");
        if (attribute.AttributeClass is not { TypeArguments.Length: 1 } generic || generic.TypeArguments[0] is not INamedTypeSymbol from
            || attribute.ConstructorArguments.Length != (count ? 1 : 2)
            || attribute.ConstructorArguments[0].Value is not string reference
            || (!count && attribute.ConstructorArguments[1].Value is not string))
            return (null, count ? "write [Count<TFrom>(nameof(TFrom.Reference))]" : $"write [{kind}<TFrom>(nameof(TFrom.Reference), nameof(TFrom.Member))]");
        var of = count ? null : (string)attribute.ConstructorArguments[1].Value!;
        var where = attribute.NamedArguments.Where(static a => a.Key == "Where").Select(static a => a.Value.Value as string).FirstOrDefault();
        var within = attribute.NamedArguments.Where(static a => a.Key == "Within").Select(static a => a.Value.Value as string).FirstOrDefault();
        var withinWhere = attribute.NamedArguments.Where(static a => a.Key == "WithinWhere").Select(static a => a.Value.Value as string).FirstOrDefault();
        var on = attribute.NamedArguments.Where(static a => a.Key == "On").Select(static a => a.Value.Value as string).FirstOrDefault();
        var andReference = attribute.NamedArguments.Where(static a => a.Key == "AndReference").Select(static a => a.Value.Value as string).FirstOrDefault();
        var andOn = attribute.NamedArguments.Where(static a => a.Key == "AndOn").Select(static a => a.Value.Value as string).FirstOrDefault();
        if (SymbolEqualityComparer.Default.Equals(from, row))
            return (null, "a row cannot roll up its own projection's rows");
        var projection = from.GetAttributes().FirstOrDefault(static a => a.AttributeClass?.ToDisplayString() == AttributeName);
        if (projection is null)
            return (null, $"{from.Name} is not a [Projection] row, so the referencing projection is unknown");
        if (projection.NamedArguments.Any(static a => a.Key == "Sql" && a.Value.Value is true))
            return (null, $"{from.Name} is an SQL projection's row (Sql = true); its rows are written by the application's SQL, which keeps no rollups in step");

        // the member
        if (FromOf(property) is not null || parameters.Any(p => p.Name == property.Name && FromOf(p) is not null))
            return (null, "the member is also a copy ([From]); a member is either a copy or a rollup");
        if (property.SetMethod is null || property.SetMethod.DeclaredAccessibility != Accessibility.Public)
            return (null, "the member needs a public init or set accessor ({ get; init; })");
        string? element = null;
        string? fromStored = null;
        if (extreme)
        {
            var (converter, unordered) = Orderable(property.Type);
            if (unordered is not null)
                return (null, unordered);
            fromStored = converter;
            element = Unwrap(property.Type).ToDisplayString(Qualified);
        }
        else if (count)
        {
            if (property.Type.SpecialType != SpecialType.System_Int32)
                return (null, $"the rollup type {property.Type.ToDisplayString()} is not supported: a count is an int member");
        }
        else
        {
            var e = ElementOf(property.Type);
            if (e is null || property.Type.NullableAnnotation == NullableAnnotation.Annotated || !Collectable(e)
                || (e.IsReferenceType && e.NullableAnnotation == NullableAnnotation.Annotated))
                return (null, $"the rollup type {property.Type.ToDisplayString()} is not supported: a collection is an IReadOnlyList<T> or T[] of Guid, string, short, int or long");
            element = e.ToDisplayString(Qualified);
        }

        // the reference: a Guid, Guid? or list of Guid column of TFrom (a copy, or a rollup of TFrom: §29); or with On its own Id
        var target = Readable(from, reference);
        if (target is null)
            return (null, $"'{reference}' is no public member of {from.Name}");
        var referenceKey = reference == "Id" && Snake(reference) == "id";
        if (referenceKey)
        {
            if (on is null)
                return (null, $"the reference {from.Name}.Id is the referencing row's own id; it matches a column of {row.Name} named by On, never {row.Name}'s own id");
            if (target.Type.ToDisplayString() != "System.Guid")
                return (null, $"{from.Name}.Id is {target.Type.ToDisplayString()}; the reference Id reads a non-nullable Guid member holding the row's id");
        }
        else
        {
            var referenceType = ElementOf(target.Type) ?? Unwrap(target.Type);
            if (referenceType.ToDisplayString() != "System.Guid" || Reserved.Contains(Snake(reference)) || Column(target.Type) is null)
                return (null, $"{from.Name}.{reference} is no reference column: a Guid, Guid? or a list of Guid (Guid[], IReadOnlyList<Guid>) holding this row's id");
        }

        // §29: the second reference of TFrom (a copy or a rollup allowed) and the columns of this row both references are matched to
        if ((andReference is null) != (andOn is null))
            return (null, andReference is null ? $"AndOn = {andOn} needs AndReference: name the second reference of {from.Name}" : $"AndReference = {andReference} needs AndOn: name the column of {row.Name} it holds");
        if (andReference is not null)
        {
            var second = Readable(from, andReference);
            if (second is null)
                return (null, $"'{andReference}' is no public member of {from.Name}");
            var secondType = ElementOf(second.Type) ?? Unwrap(second.Type);
            if (secondType.ToDisplayString() != "System.Guid" || Reserved.Contains(Snake(andReference)) || Column(second.Type) is null)
                return (null, $"AndReference = {andReference} is no reference column of {from.Name}: a Guid, Guid? or a list of Guid");
        }
        foreach (var (name, matched) in new[] { ("On", on), ("AndOn", andOn) })
        {
            if (matched is null)
                continue;
            var column = Readable(row, matched);
            if (column is null)
                return (null, $"{name} = {matched} is no public member of {row.Name}");
            if (IsRollup(row, matched) || IsCopy(row, matched, parameters))
                return (null, $"{name} = {matched} is a rollup or a copy; it names a column {row.Name}'s own events write");
            if (Unwrap(column.Type).ToDisplayString() != "System.Guid" || Reserved.Contains(Snake(matched)) || Column(column.Type) is not { Array: false })
                return (null, $"{name} = {matched} is no id column: it names a Guid or Guid? member of {row.Name}");
        }

        // the filter: a non-nullable bool column of TFrom
        if (where is not null)
        {
            var filter = Readable(from, where);
            if (filter is null || filter.Type.SpecialType != SpecialType.System_Boolean || Reserved.Contains(Snake(where)))
                return (null, $"the filter {from.Name}.{where} is no bool column: Where names a non-nullable bool member of {from.Name}");
            if (IsRollup(from, where))
                return (null, $"the filter {from.Name}.{where} is itself a rollup; a rollup reads columns {from.Name}'s own events write");
        }

        // the member of a max or min: a scalar column of T or T? (not Id, not a list)
        if (extreme)
        {
            var source = Readable(from, of!);
            if (source is null)
                return (null, $"'{of}' is no public member of {from.Name}");
            var shown = element!.Replace("global::", "");
            if (Reserved.Contains(Snake(of!)) || Column(source.Type) is not { Array: false }
                || Unwrap(source.Type).ToDisplayString(Qualified) != element)
                return (null, $"{from.Name}.{of} is {source.Type.ToDisplayString()}; a {kind.ToLowerInvariant()} of {shown} reads a scalar column of {shown} or {shown}?");
        }

        // the collected member: Id, or a column of T, T? or a list of T
        else if (of is not null)
        {
            var source = Readable(from, of);
            if (source is null)
                return (null, $"'{of}' is no public member of {from.Name}");
            var sourceElement = ElementOf(source.Type) ?? Unwrap(source.Type);
            var key = of == "Id" && Snake(of) == "id";
            if ((!key && (Reserved.Contains(Snake(of)) || Column(source.Type) is null))
                || sourceElement.ToDisplayString(Qualified) != element)
                return (null, $"{from.Name}.{of} is {source.Type.ToDisplayString()}; a collection of {element!.Replace("global::", "")} collects a column of {element.Replace("global::", "")}, its nullable type or a list of it");
        }
        // the hierarchy (§27): a Guid or Guid? column of this row naming its parent, and the bool column a row below must hold
        if (withinWhere is not null && within is null)
            return (null, $"WithinWhere = {withinWhere} needs Within: name the column of {row.Name} holding the parent row's id");
        if (within is not null)
        {
            var parent = Readable(row, within);
            if (parent is null)
                return (null, $"'{within}' is no public member of {row.Name}");
            if (IsRollup(row, within) || IsCopy(row, within, parameters))
                return (null, $"the hierarchy {row.Name}.{within} is a rollup or a copy; Within names a column {row.Name}'s own events write");
            if (Unwrap(parent.Type).ToDisplayString() != "System.Guid" || Reserved.Contains(Snake(within)) || Column(parent.Type) is not { Array: false })
                return (null, $"{row.Name}.{within} is no parent column: Within names a Guid or Guid? member of {row.Name} holding the id of the row it lies inside");
        }
        if (withinWhere is not null)
        {
            var entered = Readable(row, withinWhere);
            if (entered is null || entered.Type.SpecialType != SpecialType.System_Boolean || Reserved.Contains(Snake(withinWhere)))
                return (null, $"WithinWhere = {withinWhere} is no bool column: it names a non-nullable bool member of {row.Name}");
            if (IsRollup(row, withinWhere) || IsCopy(row, withinWhere, parameters))
                return (null, $"WithinWhere = {withinWhere} is a rollup or a copy; it names a column {row.Name}'s own events write");
        }
        return (new RollupModel(property.Name, kind, from.ToDisplayString(Qualified), reference, of, where, extreme ? null : element)
        {
            ValueType = extreme ? property.Type.ToDisplayString(QualifiedNullable) : null,
            FromStored = fromStored,
            Within = within,
            WithinWhere = withinWhere,
            On = on,
            AndReference = andReference,
            AndOn = andOn,
            ReferenceKey = referenceKey,
        }, null);
    }

    private static bool HasSort(ISymbol symbol) => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == SortName);

    /// <summary>The column of a member type: (ColumnType, stored type, getter format over {0}, nullable, array); null when none.</summary>
    private static (string Type, string ValueType, string Getter, bool Nullable, bool Array)? Column(ITypeSymbol type)
    {
        if (ArrayColumn(type) is { } array)
            return array;
        var scalar = Scalar(type);
        return scalar is { } s ? (s.Type, s.ValueType, s.Getter, s.Nullable, false) : null;
    }

    /// <summary>
    /// An array column (TN-6): <c>T[]</c> or <c>IReadOnlyList&lt;T&gt;</c> of a non-nullable Guid, string, short, int, long or
    /// enum (over int); the stored element type and a getter that yields a <c>T[]</c> (enums as their numbers).
    /// </summary>
    private static (string Type, string ValueType, string Getter, bool Nullable, bool Array)? ArrayColumn(ITypeSymbol type)
    {
        ITypeSymbol? element = null;
        var isArray = false;
        if (type is IArrayTypeSymbol { Rank: 1 } a)
            (element, isArray) = (a.ElementType, true);
        else if (type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } list
                 && list.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IReadOnlyList<T>")
            element = list.TypeArguments[0];
        if (element is null || element.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            || (element.IsReferenceType && element.NullableAnnotation == NullableAnnotation.Annotated))
            return null;
        var nullable = type.NullableAnnotation == NullableAnnotation.Annotated;
        string kind, stored;
        var cast = false;
        if (element.TypeKind == TypeKind.Enum && element is INamedTypeSymbol { EnumUnderlyingType.SpecialType: SpecialType.System_Int32 })
            (kind, stored, cast) = ("Int4", "int", true);
        else if (element.SpecialType == SpecialType.System_String)
            (kind, stored) = ("Text", "string");
        else if (element.SpecialType == SpecialType.System_Int16)
            (kind, stored) = ("Int2", "short");
        else if (element.SpecialType == SpecialType.System_Int32)
            (kind, stored) = ("Int4", "int");
        else if (element.SpecialType == SpecialType.System_Int64)
            (kind, stored) = ("BigInt", "long");
        else if (element.ToDisplayString() == "System.Guid")
            (kind, stored) = ("Uuid", "global::System.Guid");
        else
            return null;
        string getter;
        if (cast)
            getter = "{0} is null ? null : global::System.Linq.Enumerable.ToArray(global::System.Linq.Enumerable.Select({0}, static v => (int)v))";
        else if (isArray)
            getter = "{0}";
        else
            getter = "{0} is null ? null : global::System.Linq.Enumerable.ToArray({0})";
        return (kind, stored, getter, nullable, true);
    }

    private static (string Type, string ValueType, string Getter, bool Nullable)? Scalar(ITypeSymbol type)
    {
        var nullable = false;
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } wrapped)
        {
            type = wrapped.TypeArguments[0];
            nullable = true;
        }
        else if (type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            nullable = true;
        }
        var q = nullable && type.IsValueType ? "?" : "";
        if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol { EnumUnderlyingType: { } underlying })
        {
            return underlying.SpecialType switch
            {
                SpecialType.System_Int64 or SpecialType.System_UInt32 => ("BigInt", "long" + q, "(long" + q + "){0}", nullable),
                SpecialType.System_UInt64 => null,
                _ => ("Int4", "int" + q, "(int" + q + "){0}", nullable),
            };
        }
        var plain = (string Type, string ValueType) => ((string, string, string, bool)?)(Type, ValueType + q, "{0}", nullable);
        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                return ("Text", nullable ? "string?" : "string", "{0}", nullable);
            case SpecialType.System_Boolean:
                return plain("Boolean", "bool");
            case SpecialType.System_Int16:
                return plain("Int2", "short");
            case SpecialType.System_Int32:
                return plain("Int4", "int");
            case SpecialType.System_Int64:
                return plain("BigInt", "long");
            case SpecialType.System_Decimal:
                return plain("Numeric", "decimal");
            case SpecialType.System_Double:
                return plain("Float8", "double");
        }
        var name = type.ToDisplayString();
        if (name == "System.Guid")
            return plain("Uuid", "global::System.Guid");
        if (name == "System.DateOnly")
            return plain("Date", "global::System.DateOnly");
        if (name == "System.TimeOnly")
            return ("Time", "global::System.TimeOnly" + q, "global::Tarol.Queries.ColumnValues.Time({0})", nullable);
        if (name == "System.DateTimeOffset")
            return ("TimestampTz", "global::System.DateTimeOffset" + q, "global::Tarol.Queries.ColumnValues.Timestamp({0})", nullable);
        return null;
    }

    /// <summary>EndsAt → ends_at, HighestBid → highest_bid, URLPath → url_path.</summary>
    internal static string Snake(string name)
    {
        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                var previousLower = i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1]));
                var nextLower = i + 1 < name.Length && char.IsLower(name[i + 1]);
                if (i > 0 && name[i - 1] != '_' && (previousLower || (nextLower && char.IsUpper(name[i - 1]))))
                    sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static List<string> Containing(INamedTypeSymbol type)
    {
        var chain = new List<string>();
        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
            chain.Insert(0, (outer.IsRecord ? (outer.TypeKind == TypeKind.Struct ? "partial record struct" : "partial record")
                : outer.TypeKind == TypeKind.Struct ? "partial struct" : outer.TypeKind == TypeKind.Interface ? "partial interface" : "partial class") + " " + outer.Name);
        return chain;
    }

    private static int Depth(INamedTypeSymbol type)
    {
        var depth = 0;
        for (var current = type.BaseType; current is not null; current = current.BaseType)
            depth++;
        return depth;
    }

    private static string Simple(string qualified) => qualified.Substring(qualified.LastIndexOf('.') + 1);
}
