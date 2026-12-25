using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tarol.Validations.Generators;

/// <summary>
///     What System.Text.Json sets on a type besides the parameters of its primary constructor. Also compiled into
///     Tarol.Changes.AspNetCore.Generators (TWEB008), so both generators see the same members.
/// </summary>
/// <remarks>
///     Not seen, because the serializer's options decide it: fields with <c>IncludeFields</c>, and get-only collections with
///     <c>PreferredObjectCreationHandling = Populate</c> (the attribute on a member or type is).
/// </remarks>
internal static class JsonMembers
{
    private const string Json = "System.Text.Json.Serialization.";

    /// <summary>
    ///     The properties and fields JSON can set, declared or inherited, except those named like a primary-constructor parameter
    ///     of <paramref name="type" /> itself; the most derived declaration of a name wins.
    /// </summary>
    public static IEnumerable<(ISymbol Member, ITypeSymbol Type)> Settable(INamedTypeSymbol type)
    {
        var primary = type.InstanceConstructors.FirstOrDefault(static c => c.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is TypeDeclarationSyntax));
        var seen = new HashSet<string>(primary?.Parameters.Select(static p => p.Name) ?? [], StringComparer.Ordinal);
        // properties without a public setter are set through a constructor of the user's own: the marked one, or any when there is no primary one
        var assigned = new HashSet<string>(type.InstanceConstructors
            .Where(c => !SymbolEqualityComparer.Default.Equals(c, primary) && !IsCopy(c, type)
                && (Has(c, "JsonConstructorAttribute") || (primary is null && c.DeclaredAccessibility == Accessibility.Public)))
            .SelectMany(static c => c.Parameters).Select(static p => p.Name), StringComparer.OrdinalIgnoreCase);

        for (var current = type; current is { SpecialType: SpecialType.None }; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member.IsStatic || member is not (IPropertySymbol { IsIndexer: false } or IFieldSymbol { AssociatedSymbol: null }) || !seen.Add(member.Name) || Ignored(member)
                    || Has(member, "JsonExtensionDataAttribute"))                // what no member takes: raw JSON, no type with a rule
                    continue;

                var included = Has(member, "JsonIncludeAttribute");
                if (member is IPropertySymbol property)
                {
                    if (property.DeclaredAccessibility != Accessibility.Public && !included)
                        continue;
                    if (assigned.Contains(property.Name)
                        || (property.SetMethod is { } set
                            ? included || set.DeclaredAccessibility == Accessibility.Public
                            : Populated(property) || Populated(type)))
                        yield return (property, property.Type);
                }
                else if (member is IFieldSymbol { IsReadOnly: false, IsConst: false } field && included)
                {
                    yield return (field, field.Type);
                }
            }
        }
    }

    public static bool IsCopy(IMethodSymbol constructor, INamedTypeSymbol type)
        => constructor.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type, type);

    public static bool Has(ISymbol symbol, string attribute) => Find(symbol, attribute) is not null;

    private static AttributeData? Find(ISymbol symbol, string attribute)
        => symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == Json + attribute);

    /// <summary><c>[JsonIgnore]</c> without a condition, or with one that keeps JSON from setting the member.</summary>
    private static bool Ignored(ISymbol member)
        => Find(member, "JsonIgnoreAttribute") is { } ignore
           && (ignore.NamedArguments.FirstOrDefault(static n => n.Key == "Condition").Value is not { Kind: TypedConstantKind.Enum } condition
               || Name(condition) is "Always" or "WhenReading");

    private static bool Populated(ISymbol symbol)
        => Find(symbol, "JsonObjectCreationHandlingAttribute") is { ConstructorArguments.Length: 1 } handling && Name(handling.ConstructorArguments[0]) == "Populate";

    private static string? Name(TypedConstant constant)
        => constant.Type?.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, constant.Value))?.Name;
}
