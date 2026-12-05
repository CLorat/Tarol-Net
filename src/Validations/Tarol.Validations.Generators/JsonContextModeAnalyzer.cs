using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tarol.Validations.Generators;

/// <summary>
///     TVAL011: a <c>JsonSerializerContext</c> of this assembly whose <c>[JsonSerializable]</c> types reach a value object of this
///     assembly, and that keeps the serialization fast path (any <c>GenerationMode</c> but <c>Metadata</c>). The fast path writes
///     the value object with the context's own options, past <c>ValueObjectJson.Resolver</c> (Tarol-Atlas upstream request 02).
///     The code fix (Tarol.Validations.CodeFixes) sets <c>GenerationMode = JsonSourceGenerationMode.Metadata</c>.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JsonContextModeAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Property of a TVAL011 diagnostic: "true" when the context has a <c>[JsonSourceGenerationOptions]</c> to change.</summary>
    public const string HasOptionsKey = "HasOptions";

    // System.Text.Json.Serialization.JsonSourceGenerationMode.Metadata
    private const int Metadata = 1;

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Diagnostics.ContextFastPath);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(Analyze, SymbolKind.NamedType);
    }

    private static void Analyze(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class || !ValidationAnalyzer.DerivesFromJsonContext(type))
            return;

        AttributeData? options = null;
        var mode = 0;
        foreach (var attribute in type.GetAttributes())
        {
            if (IsJsonAttribute(attribute, "JsonSourceGenerationOptionsAttribute"))
            {
                options = attribute;
                mode = ModeOf(attribute) ?? 0;
            }
        }

        // Every entry whose effective mode keeps the fast path and that reaches a value object of this assembly.
        var assembly = context.Compilation.Assembly;
        INamedTypeSymbol? valueObject = null;
        var entries = new List<Location>();
        foreach (var attribute in type.GetAttributes())
        {
            if (!IsJsonAttribute(attribute, "JsonSerializableAttribute")
                || attribute.ConstructorArguments.Length == 0
                || attribute.ConstructorArguments[0].Value is not ITypeSymbol root)
                continue;
            var own = ModeOf(attribute);
            if ((own ?? mode) == Metadata)
                continue;
            if (ValidationAnalyzer.Walk(root, assembly, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default), 0) is not { } found)
                continue;
            valueObject ??= found;
            // an entry that sets its own mode keeps it whatever the context says: the fix changes the entry too
            if (own is not null && attribute.ApplicationSyntaxReference is { } entry)
                entries.Add(entry.GetSyntax(context.CancellationToken).GetLocation());
        }

        if (valueObject is null)
            return;

        // On the declaration that carries [JsonSourceGenerationOptions], else on the first one in source.
        var location = options?.ApplicationSyntaxReference is { } reference
            ? reference.GetSyntax(context.CancellationToken).GetLocation()
            : type.Locations.FirstOrDefault(static l => l.IsInSource) ?? Location.None;
        var properties = ImmutableDictionary<string, string?>.Empty.Add(HasOptionsKey, options?.ApplicationSyntaxReference is null ? "false" : "true");
        context.ReportDiagnostic(Diagnostic.Create(Diagnostics.ContextFastPath, location, entries, properties, type.Name, valueObject.Name));
    }

    private static bool IsJsonAttribute(AttributeData attribute, string name)
        => attribute.AttributeClass is { } c && c.Name == name && c.ContainingNamespace?.ToDisplayString() == "System.Text.Json.Serialization";

    private static int? ModeOf(AttributeData attribute)
    {
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == "GenerationMode" && argument.Value.Value is int value)
                return value;
        }

        return null;
    }
}
