using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;
using Tarol.Validations.Generators;

namespace Tarol.Validations.CodeFixes;

/// <summary>
/// TVAL011: sets <c>GenerationMode = JsonSourceGenerationMode.Metadata</c> in the context's <c>[JsonSourceGenerationOptions]</c>
/// (adding the attribute when the context has none) and in every <c>[JsonSerializable]</c> entry that set a mode of its own.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(MakeJsonContextMetadataOnly)), Shared]
public sealed class MakeJsonContextMetadataOnly : CodeFixProvider
{
    private const string Mode = "GenerationMode";
    private const string Metadata = "global::System.Text.Json.Serialization.JsonSourceGenerationMode.Metadata";

    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create("TVAL011");

    /// <inheritdoc />
    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    /// <inheritdoc />
    public override Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        foreach (var diagnostic in context.Diagnostics)
        {
            context.RegisterCodeFix(
                CodeAction.Create("Make the JSON context metadata-only", ct => Apply(context.Document.Project.Solution, diagnostic, ct), nameof(MakeJsonContextMetadataOnly)),
                diagnostic);
        }

        return Task.CompletedTask;
    }

    private static async Task<Solution> Apply(Solution solution, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        var hasOptions = diagnostic.Properties.TryGetValue(JsonContextModeAnalyzer.HasOptionsKey, out var value) && value == "true";
        // the context's attribute (or its declaration) and the entries with a mode of their own; one edit per document
        var targets = new[] { (Location: diagnostic.Location, Context: true) }
            .Concat(diagnostic.AdditionalLocations.Select(static l => (Location: l, Context: false)))
            .Where(static t => t.Location.SourceTree is not null);
        foreach (var group in targets.GroupBy(static t => t.Location.SourceTree!))
        {
            var document = solution.GetDocument(group.Key);
            if (document is null || await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root)
                continue;

            var replacements = new Dictionary<SyntaxNode, SyntaxNode>();
            foreach (var (location, isContext) in group)
            {
                var node = root.FindNode(location.SourceSpan);
                if (isContext && !hasOptions)
                {
                    if (node.FirstAncestorOrSelf<ClassDeclarationSyntax>() is { } declaration)
                    {
                        // the new list goes first and takes the declaration's leading comment with it
                        var list = OptionsList().WithLeadingTrivia(declaration.GetLeadingTrivia());
                        var bare = declaration.WithoutLeadingTrivia();
                        replacements[declaration] = bare.WithAttributeLists(bare.AttributeLists.Insert(0, list));
                    }
                }
                else if (node.FirstAncestorOrSelf<AttributeSyntax>() is { } attribute)
                {
                    replacements[attribute] = WithMetadataMode(attribute);
                }
            }

            if (replacements.Count == 0)
                continue;
            var updated = root.ReplaceNodes(replacements.Keys, (original, _) => replacements[original]);
            var changed = document.WithSyntaxRoot(updated);
            changed = await Simplifier.ReduceAsync(changed, Simplifier.Annotation, cancellationToken: cancellationToken).ConfigureAwait(false);
            changed = await Formatter.FormatAsync(changed, Formatter.Annotation, cancellationToken: cancellationToken).ConfigureAwait(false);
            solution = changed.Project.Solution;
        }

        return solution;
    }

    private static ExpressionSyntax MetadataMode() => SyntaxFactory.ParseExpression(Metadata).WithAdditionalAnnotations(Simplifier.Annotation);

    private static AttributeArgumentSyntax ModeArgument() => SyntaxFactory.AttributeArgument(SyntaxFactory.NameEquals(Mode), null, MetadataMode());

    private static AttributeSyntax WithMetadataMode(AttributeSyntax attribute)
    {
        var arguments = attribute.ArgumentList?.Arguments ?? default;
        var existing = arguments.FirstOrDefault(static a => a.NameEquals?.Name.Identifier.ValueText == Mode);
        var list = existing is not null
            ? arguments.Replace(existing, existing.WithExpression(MetadataMode().WithTriviaFrom(existing.Expression)))
            : arguments.Add(ModeArgument());
        return attribute.WithArgumentList((attribute.ArgumentList ?? SyntaxFactory.AttributeArgumentList()).WithArguments(list));
    }

    private static AttributeListSyntax OptionsList()
    {
        var attribute = SyntaxFactory.Attribute(
            SyntaxFactory.ParseName("global::System.Text.Json.Serialization.JsonSourceGenerationOptions"),
            SyntaxFactory.AttributeArgumentList(SyntaxFactory.SingletonSeparatedList(ModeArgument())));
        return SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(attribute))
            .WithTrailingTrivia(SyntaxFactory.ElasticLineFeed)
            .WithAdditionalAnnotations(Simplifier.Annotation, Formatter.Annotation);
    }
}
