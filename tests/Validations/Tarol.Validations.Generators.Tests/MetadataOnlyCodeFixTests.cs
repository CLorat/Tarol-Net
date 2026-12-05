using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Tarol.Validations.CodeFixes;

namespace Tarol.Validations.Generators.Tests;

/// <summary>The code fix of TVAL011 (make the context metadata-only), through Roslyn's public code-fix API.</summary>
public class MetadataOnlyCodeFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Model = """
        using Tarol.Options; using Tarol.Validations;
        namespace Shop;

        public readonly partial record struct Owner([Length(1, 100)] string Value);
        public sealed record OwnerChanged(Option<Owner> Owner);
        public sealed record Renamed(string Name);
        """;

    private static string Context(string name, string attributes) => $$"""
        using System.Text.Json; using System.Text.Json.Serialization;
        namespace Shop;

        // the shop's JSON types
        {{attributes}}
        public partial class {{name}}() : JsonSerializerContext(null)
        {
            protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
            public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
        }
        """;

    private static (Solution Solution, DocumentId Context) Workspace(string context)
    {
        var workspace = new AdhocWorkspace();
        var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Default, "Shop", "Shop", LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable),
            parseOptions: GeneratorTestHost.Parse, metadataReferences: GeneratorTestHost.References));
        workspace.AddDocument(project.Id, "Model.cs", SourceText.From(Model));
        var document = workspace.AddDocument(project.Id, "ShopJson.cs", SourceText.From(context));
        return (workspace.CurrentSolution, document.Id);
    }

    private static async Task<ImmutableArray<Diagnostic>> Analyze(Solution solution)
    {
        var compilation = (await solution.Projects.Single().GetCompilationAsync(Ct))!;
        var all = await compilation.WithAnalyzers([new JsonContextModeAnalyzer()]).GetAnalyzerDiagnosticsAsync(Ct);
        return [.. all.Where(static d => d.Id == "TVAL011")];
    }

    private static async Task<Solution> Fix(Solution solution, Diagnostic diagnostic)
    {
        var document = solution.GetDocument(diagnostic.Location.SourceTree)!;
        var actions = new List<CodeAction>();
        await new MakeJsonContextMetadataOnly().RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (a, _) => actions.Add(a), Ct));
        var operations = await actions.Single().GetOperationsAsync(Ct);
        return operations.OfType<ApplyChangesOperation>().Single().ChangedSolution;
    }

    private static async Task<string> FixedText(string context)
    {
        var (solution, id) = Workspace(context);
        var found = (await Analyze(solution)).ShouldHaveSingleItem();
        var fixedSolution = await Fix(solution, found);
        (await Analyze(fixedSolution)).ShouldBeEmpty();
        return (await fixedSolution.GetDocument(id)!.GetTextAsync(Ct)).ToString();
    }

    [Fact]
    public async Task The_fix_adds_the_mode_to_the_existing_options_and_keeps_them()
    {
        var text = await FixedText(Context("ShopJson", """
            [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
            [JsonSerializable(typeof(OwnerChanged))]
            """));

        text.ShouldContain("[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, GenerationMode = JsonSourceGenerationMode.Metadata)]");
        text.ShouldContain("// the shop's JSON types");
    }

    [Fact]
    public async Task The_fix_adds_the_options_when_the_context_has_none()
    {
        var text = await FixedText(Context("ShopJson", "[JsonSerializable(typeof(OwnerChanged))]"));

        text.ShouldContain("""
            // the shop's JSON types
            [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
            [JsonSerializable(typeof(OwnerChanged))]
            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task The_fix_replaces_another_mode_in_the_options_and_in_an_entry()
    {
        var text = await FixedText(Context("ShopJson", """
            [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Serialization)]
            [JsonSerializable(typeof(OwnerChanged), GenerationMode = JsonSourceGenerationMode.Default)]
            [JsonSerializable(typeof(Renamed), GenerationMode = JsonSourceGenerationMode.Serialization)]
            """));

        text.ShouldContain("[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]");
        text.ShouldContain("[JsonSerializable(typeof(OwnerChanged), GenerationMode = JsonSourceGenerationMode.Metadata)]");
        // an entry without a value object keeps its fast path
        text.ShouldContain("[JsonSerializable(typeof(Renamed), GenerationMode = JsonSourceGenerationMode.Serialization)]");
    }

    [Fact]
    public async Task Fix_all_makes_every_context_of_the_document_metadata_only()
    {
        var (solution, id) = Workspace(Context("ShopJson", "[JsonSerializable(typeof(OwnerChanged))]")
            + "\n[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]\n[JsonSerializable(typeof(Option<Owner>))]\n"
            + "public partial class OtherJson() : JsonSerializerContext(null)\n{\n    protected override JsonSerializerOptions? GeneratedSerializerOptions => null;\n"
            + "    public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;\n}\n");
        solution = solution.WithDocumentText(id, SourceText.From("using Tarol.Options;\n" + (await solution.GetDocument(id)!.GetTextAsync(Ct))));
        var found = await Analyze(solution);
        found.Length.ShouldBe(2);

        var provider = new MakeJsonContextMetadataOnly();
        var context = new FixAllContext(solution.GetDocument(id)!, provider, FixAllScope.Document, nameof(MakeJsonContextMetadataOnly),
            provider.FixableDiagnosticIds, new Provider(found), Ct);
        var action = await provider.GetFixAllProvider().GetFixAsync(context);
        var fixedSolution = (await action!.GetOperationsAsync(Ct)).OfType<ApplyChangesOperation>().Single().ChangedSolution;

        (await Analyze(fixedSolution)).ShouldBeEmpty();
        var text = (await fixedSolution.GetDocument(id)!.GetTextAsync(Ct)).ToString();
        text.ShouldContain("[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]");
        text.ShouldContain("[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, GenerationMode = JsonSourceGenerationMode.Metadata)]");
    }

    private sealed class Provider(ImmutableArray<Diagnostic> diagnostics) : FixAllContext.DiagnosticProvider
    {
        public override Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken cancellationToken) => Task.FromResult<IEnumerable<Diagnostic>>(diagnostics);

        public override async Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken cancellationToken)
        {
            var tree = await document.GetSyntaxTreeAsync(cancellationToken);
            return diagnostics.Where(d => d.Location.SourceTree == tree);
        }

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken cancellationToken) => Task.FromResult<IEnumerable<Diagnostic>>([]);
    }
}
