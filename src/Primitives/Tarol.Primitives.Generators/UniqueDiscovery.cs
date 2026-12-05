using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace Tarol.Primitives.Generators;

/// <summary>
/// One <c>[Unique]</c> of a root: its name, conflict code, comparison (0 ordinal, 1 ignoring case), the members forming the key
/// and the release conditions (<c>Member == global::Enum.State</c>).
/// </summary>
internal sealed record UniqueModel(string Name, string Error, int Comparison, EquatableArray<string> Members, EquatableArray<string> Released);

/// <summary>
/// The unique-key part of discovery (C-16): a root's <c>[Unique]</c> declarations as <see cref="UniqueModel"/>s, and TPRM037 for
/// a declaration the generator cannot turn into a key extraction (it is left out, so the emitted code always compiles).
/// </summary>
internal static class UniqueDiscovery
{
    public const string Attribute = "UniqueAttribute";

    /// <summary>The valid declarations of a root; each invalid one adds a TPRM037.</summary>
    public static EquatableArray<UniqueModel> Of(INamedTypeSymbol root, List<(IFieldSymbol Field, ISymbol Member, LifecycleField Model)> lifecycles,
        List<DiagnosticInfo> diagnostics, CancellationToken ct)
    {
        var found = new List<UniqueModel>();
        var names = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var attribute in root.GetAttributes().Where(static a => Symbols.Is(a.AttributeClass, Attribute)))
        {
            ct.ThrowIfCancellationRequested();
            var location = attribute.ApplicationSyntaxReference is { } syntax ? LocationInfo.From(syntax.GetSyntax(ct).GetLocation()) : Discovery.LocationOf(root);
            var members = attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Kind == TypedConstantKind.Array
                ? attribute.ConstructorArguments[0].Values.Select(static v => v.Value as string).ToList()
                : [];
            var named = attribute.NamedArguments.ToDictionary(static n => n.Key, static n => n.Value);
            var name = named.TryGetValue("Name", out var n) ? n.Value as string : null;
            var error = named.TryGetValue("Error", out var e) ? e.Value as string : null;
            var comparison = named.TryGetValue("Comparison", out var c) && c.Value is int cv ? cv : 0;
            var released = named.TryGetValue("ReleasedIn", out var r) && r.Kind == TypedConstantKind.Array
                ? r.Values.Select(static v => v.Value as string).ToList()
                : [];

            string? Invalid()
            {
                if (members.Count == 0)
                    return "names no member: list the members forming the key, [Unique(nameof(Name))]";
                foreach (var member in members)
                {
                    if (string.IsNullOrWhiteSpace(member))
                        return "names an empty member";
                    if (Find(root, member!) is not { } symbol)
                        return $"names '{member}', which is no instance field or readable property of '{root.Name}'";
                    if (!SymbolEqualityComparer.Default.Equals(symbol.ContainingType, root) && symbol.DeclaredAccessibility == Accessibility.Private)
                        return $"names '{member}', a private member of the base class '{symbol.ContainingType.Name}'";
                    var type = symbol is IFieldSymbol f ? f.Type : ((IPropertySymbol)symbol).Type;
                    if (Symbols.ContainerChild(type).Child is not null)
                        return $"names '{member}', an entity container; a key member holds a value";
                    if (type is INamedTypeSymbol { IsGenericType: true } option && option.OriginalDefinition.ToDisplayString() == "Tarol.Options.Option<T>")
                        return $"names '{member}', an Option<T>; use a nullable member (an empty value claims nothing)";
                    if (PersonalDiscovery.Mark(symbol) is not null
                        || symbol is IPropertySymbol && root.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(x => SymbolEqualityComparer.Default.Equals(x.AssociatedSymbol, symbol)) is { } backing
                        && PersonalDiscovery.Mark(backing) is not null)
                        return $"names '{member}', which is [PersonalData]; a personal key is a blind-index lookup (StoreLookups.DefinePersonal), never stored as it is";
                }
                if (name is not null && name.Trim().Length == 0)
                    return "has an empty Name";
                if (error is not null && error.Trim().Length == 0)
                    return "has an empty Error";
                if (comparison is not (0 or 1))
                    return "has an unknown Comparison";
                return null;
            }

            var reason = Invalid();
            var conditions = new List<string>();
            if (reason is null)
            {
                foreach (var state in released)
                {
                    var matches = lifecycles.Where(l => l.Field.Type.GetMembers(state ?? "").OfType<IFieldSymbol>().Any(static m => m.HasConstantValue)).ToList();
                    if (matches.Count != 1)
                    {
                        reason = matches.Count == 0
                            ? $"releases in '{state}', which is no state of a [Lifecycle] member of '{root.Name}'"
                            : $"releases in '{state}', a state of several [Lifecycle] members ({string.Join(", ", matches.Select(static m => m.Member.Name))})";
                        break;
                    }
                    conditions.Add($"{matches[0].Member.Name} == {matches[0].Model.Enum}.{state}");
                }
            }

            name ??= string.Join("+", members.Select(static m => Clean(m!)));
            if (reason is null && !names.Add(name))
                reason = $"repeats the name '{name}'; give each key its own Name";
            if (reason is not null)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UniqueInvalid, location, root.Name, reason));
                continue;
            }

            found.Add(new UniqueModel(name, error ?? root.Name + "." + string.Concat(members.Select(static m => Clean(m!))) + "Taken", comparison,
                new EquatableArray<string>(members.Select(static m => m!).ToImmutableArray()),
                new EquatableArray<string>(conditions.Distinct().ToImmutableArray())));
        }

        return new EquatableArray<UniqueModel>(found.ToImmutableArray());
    }

    /// <summary>A member's name for the default name and code: <c>_code</c> → <c>Code</c>.</summary>
    private static string Clean(string member)
    {
        var trimmed = member.TrimStart('_');
        return trimmed.Length == 0 ? member : char.ToUpperInvariant(trimmed[0]) + trimmed.Substring(1);
    }

    /// <summary>An instance field or readable property of <paramref name="type"/> or a base class.</summary>
    private static ISymbol? Find(INamedTypeSymbol type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers(name))
            {
                if (member is IFieldSymbol { IsStatic: false } or IPropertySymbol { IsStatic: false, IsIndexer: false, GetMethod: not null })
                    return member;
            }
        }
        return null;
    }
}
