using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace Tarol.Changes.AspNetCore.Generators;

/// <summary>
/// Finds <c>[ClientType]</c> in the referenced assemblies. This runs on every edit, so only an assembly that uses the attribute is looked
/// through: its metadata says so in one short table, and the packages of Tarol without such a type cost nothing more.
/// </summary>
internal static class ClientTypes
{
    public const string Attribute = "Tarol.Kernel.ClientTypeAttribute";

    private const string Kernel = "Tarol.Kernel";

    public static EquatableArray<ClientTypeModel> Referenced(Compilation compilation, CancellationToken cancellationToken)
    {
        if (compilation.GetTypeByMetadataName(Attribute) is null)
            return default;
        var found = ImmutableArray.CreateBuilder<ClientTypeModel>();
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Uses(assembly))
                In(assembly.GlobalNamespace, found, cancellationToken);
        }

        return new EquatableArray<ClientTypeModel>(found.ToImmutable());
    }

    /// <summary>The mark of a type; <see langword="null"/> when the generated code can't name the type, or can't know all of them.</summary>
    public static ClientTypeModel? Of(INamedTypeSymbol type)
    {
        if (type.IsGenericType || !IsReachable(type))                          // generic: also when only what it stands in is
            return null;
        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == Attribute && attribute.ConstructorArguments.Length == 2
                && attribute.ConstructorArguments[0].Value is string name && attribute.ConstructorArguments[1].Value is string package)
                return new ClientTypeModel(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), name, package);
        return null;
    }

    /// <summary>In one order, whatever the order of the files and references is.</summary>
    public static EquatableArray<ClientTypeModel> Ordered(ImmutableArray<ClientTypeModel> own, EquatableArray<ClientTypeModel> referenced)
        => new([.. own.Concat(referenced).Distinct().OrderBy(static t => t.Type, System.StringComparer.Ordinal)]);

    private static bool Uses(IAssemblySymbol assembly)
    {
        if (assembly.GetMetadata() is not { } metadata)                        // a project of the same solution in an editor: no file yet
            return assembly.Modules.Any(static m => m.ReferencedAssemblies.Any(static a => a.Name == Kernel));
        foreach (var module in metadata.GetModules())
        {
            var reader = module.GetMetadataReader();
            foreach (var handle in reader.TypeReferences)
            {
                var type = reader.GetTypeReference(handle);
                if (reader.StringComparer.Equals(type.Name, "ClientTypeAttribute") && reader.StringComparer.Equals(type.Namespace, Kernel))
                    return true;
            }
        }

        return false;
    }

    private static void In(INamespaceOrTypeSymbol container, ICollection<ClientTypeModel> found, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var member in container.GetMembers())
        {
            if (member is not INamespaceOrTypeSymbol inner)
                continue;
            if (inner is INamedTypeSymbol type && type.DeclaredAccessibility == Accessibility.Public && Of(type) is { } marked)
                found.Add(marked);
            if (inner is INamespaceSymbol || inner.DeclaredAccessibility == Accessibility.Public)
                In(inner, found, cancellationToken);
        }
    }

    private static bool IsReachable(INamedTypeSymbol type)
    {
        for (var t = type; t is not null; t = t.ContainingType)
            if (t.IsFileLocal || t.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
                return false;
        return true;
    }
}
