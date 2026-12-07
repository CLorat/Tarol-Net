using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace Tarol.Messaging.Generators;

internal static class Discovery
{
    public const string ConsumesAttribute = "Tarol.Messaging.ConsumesAttribute";
    public const string PublishesAttribute = "Tarol.Messaging.PublishesAttribute`1";
    public const string JsonSerializableAttribute = "System.Text.Json.Serialization.JsonSerializableAttribute";

    private static readonly SymbolDisplayFormat Fq = SymbolDisplayFormat.FullyQualifiedFormat;

    public static ImmutableArray<ConsumerResult> Consumers(GeneratorAttributeSyntaxContext context, CancellationToken ct)
    {
        var method = (IMethodSymbol)context.TargetSymbol;
        var location = LocationInfo.From(method.Locations.FirstOrDefault() ?? Location.None);
        var change = method.ContainingType;
        var results = ImmutableArray.CreateBuilder<ConsumerResult>();
        foreach (var attribute in context.Attributes)
        {
            ct.ThrowIfCancellationRequested();
            var contract = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? "" : "";
            var version = attribute.ConstructorArguments.Length > 1 && attribute.ConstructorArguments[1].Value is int v ? v : 0;
            var pinned = attribute.NamedArguments.FirstOrDefault(n => n.Key == "Name").Value.Value as string;
            var name = pinned ?? change.Name;
            var versionText = version.ToString(System.Globalization.CultureInfo.InvariantCulture);

            if (ContractProblem(contract, version) is { } badContract)
            {
                results.Add(new ConsumerResult(null, DiagnosticInfo.Create(Diagnostics.BadContract, location, $"[Consumes(\"{contract}\", {versionText})]",
                    method.Name, badContract)));
                continue;
            }
            string? why = null;
            if (!method.IsStatic || method.DeclaredAccessibility != Accessibility.Public || method.Parameters.Length is < 1 or > 2)
                why = "the factory is a public static method taking the contract record, or the record and the Message";
            else if (method.Parameters.Length == 2 && method.Parameters[1].Type.ToDisplayString() != "Tarol.Messaging.Message")
                why = "the second parameter is the Message (Tarol.Messaging.Message)";
            else if (method.Parameters[0].Type is not { IsReferenceType: true })
                why = "the contract record is a class (a record)";
            else if (Returns(method.ReturnType, change) < 0)
                why = $"the factory returns its change, {change.Name}, {change.Name}? (nothing to do) or IEnumerable<{change.Name}> (one run per element)";
            else if (!change.AllInterfaces.Any(i => i.OriginalDefinition.ToDisplayString() is "Tarol.Changes.IChange<T>" or "Tarol.Changes.ICreation<T>"))
                why = $"{change.Name} is not a change (IChange<T> or ICreation<T>)";
            else if (name.Length == 0 || name.Any(c => !(char.IsLetterOrDigit(c) || c == '_' || c == '-')))
                why = $"the consumer's name '{name}' is letters, digits, '-' and '_' (it names a subscription)";
            results.Add(why is not null
                ? new ConsumerResult(null, DiagnosticInfo.Create(Diagnostics.BadFactory, location, contract, versionText, method.Name, why))
                : new ConsumerResult(new ConsumerModel(name, contract, version, method.Parameters[0].Type.ToDisplayString(Fq), change.ToDisplayString(Fq),
                    method.Name, method.Parameters.Length == 2, location)
                {
                    Returns = Returns(method.ReturnType, change),
                    Target = TargetOf(change),
                }, null));
        }
        return results.ToImmutable();
    }

    // 0: the change; 1: the change or null (nothing to do); 2: several changes (IEnumerable<T> or a type implementing it); -1: neither
    private static int Returns(ITypeSymbol type, INamedTypeSymbol change)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            return SymbolEqualityComparer.Default.Equals(nullable.TypeArguments[0], change) ? 1 : -1;
        if (SymbolEqualityComparer.Default.Equals(type, change))
            return type.NullableAnnotation == NullableAnnotation.Annotated ? 1 : 0;
        if (type.SpecialType == SpecialType.System_String)
            return -1;
        static bool IsEnumerableOf(ITypeSymbol t, INamedTypeSymbol change) => t is INamedTypeSymbol named
            && named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
            && SymbolEqualityComparer.Default.Equals(named.TypeArguments[0].WithNullableAnnotation(NullableAnnotation.NotAnnotated), change);
        return IsEnumerableOf(type, change) || type.AllInterfaces.Any(i => IsEnumerableOf(i, change)) ? 2 : -1;
    }

    // the aggregate T of IChange<T>, whose Target keys each element of a fan-out; null for a creation
    private static string? TargetOf(INamedTypeSymbol change)
        => change.AllInterfaces.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() == "Tarol.Changes.IChange<T>")?.TypeArguments[0].ToDisplayString(Fq);

    public static ImmutableArray<PublicationResult> Publications(GeneratorAttributeSyntaxContext context, CancellationToken ct)
    {
        var method = (IMethodSymbol)context.TargetSymbol;
        var location = LocationInfo.From(method.Locations.FirstOrDefault() ?? Location.None);
        var results = ImmutableArray.CreateBuilder<PublicationResult>();
        foreach (var attribute in context.Attributes)
        {
            ct.ThrowIfCancellationRequested();
            var domainEvent = attribute.AttributeClass?.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
            var contract = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? "" : "";
            var version = attribute.ConstructorArguments.Length > 1 && attribute.ConstructorArguments[1].Value is int v ? v : 0;
            var versionText = version.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var eventName = domainEvent?.Name ?? "?";
            if (ContractProblem(contract, version) is { } badContract)
            {
                results.Add(new PublicationResult(null, DiagnosticInfo.Create(Diagnostics.BadContract, location,
                    $"[Publishes<{eventName}>(\"{contract}\", {versionText})]", method.Name, badContract)));
                continue;
            }
            string? why = null;
            if (domainEvent is null)
                why = "the event type is not known";
            else if (!method.IsStatic || method.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal) || method.IsGenericMethod
                     || method.Parameters.Length is < 1 or > 3 || Hidden(method.ContainingType))
                why = "the publication is a public or internal static method of a visible type, taking the event, then optionally the RecordedEvent, then optionally the event's aggregate";
            else if (!SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, domainEvent))
                why = $"the first parameter is the event, {domainEvent.Name}";
            else if (Shape(method, domainEvent) is { Why: { } badShape })
                why = badShape;
            else if (method.ReturnsVoid || method.ReturnType is not INamedTypeSymbol { TypeKind: TypeKind.Class } returned || returned.SpecialType == SpecialType.System_String
                     || returned.IsAbstract || returned.IsGenericType && returned.ToDisplayString().StartsWith("System.Threading.Tasks.", StringComparison.Ordinal))
                why = "the publication returns the contract record, a class (null publishes nothing)";
            if (why is not null)
            {
                results.Add(new PublicationResult(null, DiagnosticInfo.Create(Diagnostics.BadPublication, location, eventName, contract, versionText, method.Name, why)));
                continue;
            }
            var bases = ImmutableArray.CreateBuilder<string>();
            for (var b = domainEvent!.BaseType; b is not null && b.SpecialType != SpecialType.System_Object; b = b.BaseType)
                bases.Add(b.ToDisplayString(Fq));
            var record = method.ReturnType.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(Fq);
            var shape = Shape(method, domainEvent);
            var model = new PublicationModel(contract, version, domainEvent.ToDisplayString(Fq), new EquatableArray<string>(bases.ToImmutable()),
                record, method.ContainingType.ToDisplayString(Fq), method.Name, shape.TakesRecorded, location)
            {
                Stream = StreamOf(domainEvent),
                State = shape.State,
            };
            results.Add(new PublicationResult(model, null));
        }
        return results.ToImmutable();
    }

    public static IEnumerable<DiagnosticInfo> PublicationCollisions(ImmutableArray<PublicationModel> publications)
    {
        // TN-83 (R-4): several events may publish one contract version when they all map to the same contract record; two
        // methods for one event, or two records under one contract version, still collide
        foreach (var group in publications.GroupBy(p => (p.Contract, p.Version)).Where(g => g.Count() > 1))
        {
            var all = group.OrderBy(p => p.Type, StringComparer.Ordinal).ThenBy(p => p.Method, StringComparer.Ordinal).ToArray();
            var version = group.Key.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (all.Select(p => p.Record).Distinct().Count() > 1)
            {
                var other = all.First(p => p.Record != all[0].Record);
                yield return DiagnosticInfo.Create(Diagnostics.PublicationCollision, other.Location,
                    $"{group.Key.Contract} v{version} is published as two records, {Simple(all[0].Record)} ('{Simple(all[0].Type)}.{all[0].Method}') and {Simple(other.Record)} ('{Simple(other.Type)}.{other.Method}'); one contract record per contract version");
                continue;
            }
            foreach (var same in all.GroupBy(p => p.Event).Where(g => g.Count() > 1))
            {
                var twice = same.ToArray();
                yield return DiagnosticInfo.Create(Diagnostics.PublicationCollision, twice[1].Location,
                    $"{group.Key.Contract} v{version} is published from {Simple(same.Key)} by two methods, '{Simple(twice[0].Type)}.{twice[0].Method}' and '{Simple(twice[1].Type)}.{twice[1].Method}'; one method per event and contract version");
            }
        }
    }

    public static DiagnosticInfo? TwoPrefixes(ImmutableArray<PublicationModel> publications)
    {
        var prefixes = publications.Select(p => p.Contract.Substring(0, p.Contract.IndexOf('.'))).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToArray();
        if (prefixes.Length < 2)
            return null;
        var first = publications.OrderBy(p => p.Contract, StringComparer.Ordinal).ThenBy(p => p.Version)
            .First(p => p.Contract.StartsWith(prefixes[1] + ".", StringComparison.Ordinal));
        return DiagnosticInfo.AsWarning(Diagnostics.PublicationCollision, first.Location,
            $"This assembly publishes under {prefixes.Length} system prefixes ({string.Join(", ", prefixes)}); a system publishes under its own prefix, which consumers trust as the source");
    }

    /// <summary>
    /// The parameters after the event: <c>RecordedEvent</c>, then the event's aggregate (the root of its stream), each optional;
    /// the aggregate is passed as it was right after the event.
    /// </summary>
    private static (bool TakesRecorded, string? State, string? Why) Shape(IMethodSymbol method, INamedTypeSymbol domainEvent)
    {
        var rest = method.Parameters.Skip(1).ToList();
        var recorded = rest.Count > 0 && rest[0].Type.ToDisplayString() == "Tarol.Primitives.RecordedEvent";
        if (recorded)
            rest.RemoveAt(0);
        if (rest.Count == 0)
            return (recorded, null, null);
        if (rest.Count > 1)
            return (recorded, null, "the parameters are the event, then optionally the RecordedEvent (Tarol.Primitives.RecordedEvent), then optionally the event's aggregate");
        var root = RootOf(domainEvent);
        if (root is null)
            return (recorded, null, $"the last parameter is the event's aggregate, but {domainEvent.Name} is not an event of an aggregate root or entity");
        if (!SymbolEqualityComparer.Default.Equals(rest[0].Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated), root))
            return (recorded, null, method.Parameters.Length == 2 && rest[0].Type is not INamedTypeSymbol { TypeKind: TypeKind.Class }
                ? "the second parameter is the RecordedEvent (Tarol.Primitives.RecordedEvent) or the event's aggregate, " + root.Name
                : $"the last parameter is the event's aggregate, {root.Name} (the root of its stream), passed as it was right after the event");
        return (recorded, root.ToDisplayString(Fq), null);
    }

    private static INamedTypeSymbol? RootOf(INamedTypeSymbol domainEvent)
    {
        for (var b = domainEvent.BaseType; b is not null && b.SpecialType != SpecialType.System_Object; b = b.BaseType)
            if (b.ContainingType is { IsGenericType: true, TypeArguments.Length: > 0 } owner
                && owner.OriginalDefinition.ToDisplayString() is "Tarol.Primitives.AggregateRoot<TSelf>" or "Tarol.Primitives.Entity<TRoot, TSelf>")
                return owner.TypeArguments[0] as INamedTypeSymbol is { } root and not IErrorTypeSymbol ? root : null;
        return null;
    }

    /// <summary>
    /// The aggregate whose stream the event belongs to (BC-25): the root of the nearest base declared by
    /// <c>AggregateRoot&lt;TSelf&gt;</c> (<c>Event</c>) or <c>Entity&lt;TRoot, TSelf&gt;</c> (<c>Event</c>, <c>Created</c>,
    /// <c>CreatedIn&lt;T&gt;</c>, <c>Deleted</c>); <see langword="null"/> for an event that derives from neither (not known statically).
    /// </summary>
    private static string? StreamOf(INamedTypeSymbol domainEvent) => RootOf(domainEvent)?.Name;

    private static bool Hidden(INamedTypeSymbol type)
    {
        for (var t = type; t is not null; t = t.ContainingType)
            if (t.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal) || t.IsGenericType)
                return true;
        return false;
    }

    /// <summary>The types a JsonSerializerContext of this compilation lists.</summary>
    public static ImmutableArray<string> JsonTypes(GeneratorAttributeSyntaxContext context, CancellationToken ct)
    {
        var type = (INamedTypeSymbol)context.TargetSymbol;
        for (var b = type.BaseType; b is not null; b = b.BaseType)
            if (b.ToDisplayString() == "System.Text.Json.Serialization.JsonSerializerContext")
                return [.. context.Attributes
                    .Select(a => a.ConstructorArguments.Length > 0 ? a.ConstructorArguments[0].Value as ITypeSymbol : null)
                    .Where(t => t is not null)
                    .Select(t => t!.ToDisplayString(Fq))];
        return [];
    }

    public static IEnumerable<DiagnosticInfo> Collisions(ImmutableArray<ConsumerModel> consumers)
    {
        foreach (var group in consumers.GroupBy(c => (c.Name, c.Contract, c.Version)).Where(g => g.Count() > 1))
        {
            var all = group.OrderBy(c => c.Change, StringComparer.Ordinal).ThenBy(c => c.Method, StringComparer.Ordinal).ToArray();
            yield return DiagnosticInfo.Create(Diagnostics.Duplicate, all[1].Location, group.Key.Name, group.Key.Contract,
                group.Key.Version.ToString(System.Globalization.CultureInfo.InvariantCulture), Short(all[0]), Short(all[1]));
        }
        foreach (var group in consumers.GroupBy(c => c.Change).Where(g => g.Select(c => c.Name).Distinct().Count() > 1))
        {
            var names = group.Select(c => c.Name).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray();
            yield return DiagnosticInfo.Create(Diagnostics.Name, group.First().Location,
                $"The factories of {Simple(group.Key)} name the consumer differently ({string.Join(", ", names)}); one change is one consumer");
        }
        foreach (var group in consumers.GroupBy(c => c.Name).Where(g => g.Select(c => c.Change).Distinct().Count() > 1))
        {
            var changes = group.Select(c => Simple(c.Change)).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray();
            yield return DiagnosticInfo.Create(Diagnostics.Name, group.First().Location,
                $"The consumer name '{group.Key}' is used by {string.Join(" and ", changes)}; pin a unique Name");
        }
    }

    private static string? ContractProblem(string contract, int version)
    {
        if (version < 1)
            return "the version is 1 or more";
        var dot = contract.IndexOf('.');
        if (dot <= 0 || dot == contract.Length - 1)
            return "the contract is <system>.<name>, e.g. \"billing.invoice-paid\"";
        if (!char.IsLower(contract[0]) || contract.Substring(0, dot).Any(c => !(char.IsLower(c) || char.IsDigit(c) || c == '-')))
            return "the system prefix is lowercase letters, digits and '-', starting with a letter";
        if (contract.Substring(dot + 1).Any(c => !(char.IsLower(c) || char.IsDigit(c) || c == '-' || c == '.')) || contract.EndsWith(".", StringComparison.Ordinal))
            return "the name after the system is lowercase letters, digits, '-' and '.'";
        return null;
    }

    private static string Short(ConsumerModel model) => Simple(model.Change) + "." + model.Method;

    private static string Simple(string fq) => fq.Substring(fq.LastIndexOf('.') + 1);
}
