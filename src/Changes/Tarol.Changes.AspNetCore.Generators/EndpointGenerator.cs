using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tarol.Changes.AspNetCore.Generators;

/// <summary>
///     Generates the HTTP entries (docs/architecture/rest.md): for every <c>[Endpoint]</c> change, view or operation and every
///     <c>[Webhook]</c> factory, a <c>RequestDelegate</c>; per assembly <c>GeneratedEndpoints.MapChanges()</c>, and, when the
///     application references <c>Microsoft.AspNetCore.OpenApi</c>, <c>GeneratedOpenApi.AddTarolEndpoints(OpenApiOptions)</c>
///     (with <c>x-tarol-topics</c> when it also references <c>Tarol.Messaging.SignalR</c>).
///     The Request Delegate Generator does not see generated <c>MapPost</c> calls (C-12), so the delegates bind by
///     themselves. Diagnostics TWEB001–TWEB009. Models are symbol-free; a body edit or an unrelated file regenerates nothing.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class EndpointGenerator : IIncrementalGenerator
{
    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var entries = context.SyntaxProvider
            .ForAttributeWithMetadataName(Discovery.EndpointAttribute, static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, ct) => Discovery.Entry(ctx, ct))
            .WithTrackingName("Entries");
        context.RegisterSourceOutput(entries.Where(static e => !e.Diagnostics.IsEmpty), static (spc, e) =>
        {
            foreach (var diagnostic in e.Diagnostics)
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());
        });
        var models = entries.Where(static e => e.Model is not null).Select(static (e, _) => e.Model!).Collect();
        var valueObjects = entries.SelectMany(static (e, _) => e.ValueObjects).Collect();
        var memberRules = entries.SelectMany(static (e, _) => e.MemberRules).Collect();

        var hooks = context.SyntaxProvider
            .ForAttributeWithMetadataName(Discovery.WebhookAttribute, static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, ct) => Discovery.Hooks(ctx, ct))
            .SelectMany(static (h, _) => h)
            .WithTrackingName("Webhooks");
        context.RegisterSourceOutput(hooks.Where(static h => h.Diagnostic is not null), static (spc, h) => spc.ReportDiagnostic(h.Diagnostic!.ToDiagnostic()));
        var hookModels = hooks.Where(static h => h.Model is not null).Select(static (h, _) => h.Model!).Collect();

        // TN-35: [ContractType] and [ContractConstant] of this assembly (x-tarol-types, x-tarol-constants)
        var contractTypes = context.SyntaxProvider
            .ForAttributeWithMetadataName("Tarol.Kernel.ContractTypeAttribute", static (node, _) => node is BaseTypeDeclarationSyntax,
                static (ctx, _) => new ContractModel(((INamedTypeSymbol)ctx.TargetSymbol).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), null, null));
        var contractConstants = context.SyntaxProvider
            .ForAttributeWithMetadataName("Tarol.Kernel.ContractConstantAttribute", static (node, _) => node is VariableDeclaratorSyntax,
                static (ctx, _) => ctx.TargetSymbol is IFieldSymbol { IsConst: true, DeclaredAccessibility: Accessibility.Public } field && field.HasConstantValue
                    ? new ContractModel(null, ctx.Attributes[0].ConstructorArguments.Length == 1 && ctx.Attributes[0].ConstructorArguments[0].Value is string pinned ? pinned : field.ContainingType.Name + field.Name,
                        Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatPrimitive(field.ConstantValue!, quoteStrings: true, useHexadecimalNumbers: false))
                    : null)
            .Where(static c => c is not null).Select(static (c, _) => c!);
        var contracts = contractTypes.Collect().Combine(contractConstants.Collect())
            .Select(static (pair, _) => pair.Left.AddRange(pair.Right).OrderBy(c => c.Type ?? c.Constant, System.StringComparer.Ordinal).ToImmutableArray());

        var assembly = context.CompilationProvider.Select(static (c, _) => c.AssemblyName);
        var openApi = context.CompilationProvider.Select(static (c, _) => c.GetTypeByMetadataName("Microsoft.AspNetCore.OpenApi.OpenApiOptions") is not null);
        // [ClientType]: types the client has in an npm package, of this assembly and of the referenced ones
        var clientTypes = context.SyntaxProvider
            .ForAttributeWithMetadataName(ClientTypes.Attribute, static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => ClientTypes.Of((INamedTypeSymbol)ctx.TargetSymbol))
            .Where(static t => t is not null).Select(static (t, _) => t!).Collect()
            .Combine(context.CompilationProvider.Select(static (c, ct) => ClientTypes.Referenced(c, ct)))
            .Select(static (pair, _) => ClientTypes.Ordered(pair.Left, pair.Right))
            .WithTrackingName("ClientTypes");

        // BC-28: the codes row rules deny with, for the x-tarol-errors of the entries they guard
        IncrementalValueProvider<ImmutableArray<DenyModel>> denies = context.SyntaxProvider
            .CreateSyntaxProvider(static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (ctx, ct) => Discovery.Denies(ctx, ct))
            .Where(static d => d is not null).Select(static (d, _) => d!)
            .WithTrackingName("Denies")
            .Collect();
        // N-5: the codes of conditioned grants, May<TChange, TAggregate>(condition, "code")
        var grantDenies = context.SyntaxProvider
            .CreateSyntaxProvider(static (node, _) => node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.ValueText: "May", TypeArgumentList.Arguments.Count: 2 } or GenericNameSyntax { Identifier.ValueText: "MayRelated", TypeArgumentList.Arguments.Count: 3 } } },
                static (ctx, ct) => Discovery.GrantDenies(ctx, ct))
            .Where(static d => d is not null).Select(static (d, _) => d!)
            .WithTrackingName("GrantDenies")
            .Collect();
        denies = denies.Combine(grantDenies).Select(static (pair, _) => pair.Left.AddRange(pair.Right));

        context.RegisterSourceOutput(models.Combine(hookModels).Combine(assembly).Combine(denies), static (spc, all) =>
        {
            var (((entryModels, hookList), name), denyList) = all;
            entryModels = Discovery.WithDenies(entryModels, denyList);
            var duplicates = Discovery.Duplicates(entryModels, hookList).ToArray();
            foreach (var diagnostic in duplicates)
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());
            if ((entryModels.IsEmpty && hookList.IsEmpty) || duplicates.Length > 0)
                return;
            var ordered = entryModels.OrderBy(e => e.Pattern, System.StringComparer.Ordinal).ThenBy(e => e.Verb, System.StringComparer.Ordinal)
                .ThenBy(e => e.FullName, System.StringComparer.Ordinal).ToImmutableArray();
            spc.AddSource("GeneratedEndpoints.g.cs", Emitter.Endpoints(ordered, hookList, name));
        });


        context.RegisterSourceOutput(models.Combine(valueObjects).Combine(memberRules).Combine(openApi).Combine(assembly).Combine(contracts).Combine(denies).Combine(clientTypes), static (spc, all) =>
        {
            var (((((((entryModels, objects), rules), available), name), contractList), denyList), rich) = all;
            if (!available || entryModels.IsEmpty)
                return;
            spc.AddSource("GeneratedOpenApi.g.cs", OpenApiEmitter.Emit(Discovery.WithDenies(entryModels, denyList), objects, rules, name, contractList, rich));
        });
    }
}
