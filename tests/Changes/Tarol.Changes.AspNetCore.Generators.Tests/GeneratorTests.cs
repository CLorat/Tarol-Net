using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tarol.Testing.Generators;

namespace Tarol.Changes.AspNetCore.Generators.Tests;

public sealed class GeneratorTests
{
    [Fact]
    public void Entries_get_their_delegates_binders_views_and_webhooks()
        => Snapshot.Match("endpoints", GeneratorTestHost.Run(GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, Sources.Entries)));

    [Fact]
    public void Lists_get_their_delegates_and_openapi_parameters()
        => Snapshot.Match("lists", GeneratorTestHost.Run(GeneratorTestHost.Compile(true, GeneratorTestHost.Domain, Sources.Lists)));

    [Fact]
    public void The_generated_lists_compile_without_warnings()
        => string.Join("\n", GeneratorTestHost.Diagnose(true, Sources.Lists).Select(d => d.ToString())).ShouldBeEmpty();

    [Fact]
    public void With_OpenApi_referenced_the_transformers_are_generated_too()
        => Snapshot.Match("openapi", GeneratorTestHost.Run(GeneratorTestHost.Compile(true, GeneratorTestHost.Domain, Sources.Entries)));

    [Fact]
    public void The_generated_code_compiles_without_warnings_with_and_without_OpenApi()
    {
        string.Join("\n", GeneratorTestHost.Diagnose(false, Sources.Entries).Select(d => d.ToString())).ShouldBeEmpty();
        string.Join("\n", GeneratorTestHost.Diagnose(true, Sources.Entries).Select(d => d.ToString())).ShouldBeEmpty();
    }

    [Fact]
    public void With_the_UI_push_referenced_the_topics_are_in_the_document()            // BC-25: x-tarol-topics
        => Snapshot.Match("topics", GeneratorTestHost.Run(GeneratorTestHost.Compile(true, true, GeneratorTestHost.Domain, Sources.Entries)));

    [Fact]
    public void The_topics_transformer_compiles_without_warnings()
        => string.Join("\n", GeneratorTestHost.Diagnose(true, true, Sources.Entries).Select(d => d.ToString())).ShouldBeEmpty();

    [Fact]
    public void The_problem_codes_name_what_can_happen()                // TN-30, TN-38 (Tatalu FB-F04.1-2, FB-F17.6-1, FB-F01.1-9)
    {
        const string source = GeneratorTestHost.Usings + """
            namespace Shop;

            public partial class Customer : AggregateRoot<Customer>
            {
                public sealed record Joined : Event;
                private void On(Joined e) { }
            }

            [Endpoint("POST /orders/{order}/items")]
            public sealed partial record AddItems(Id<Order> Order, [property: Read] Id<Customer> Buyer, int Items) : IChange<Order>
            {
                public Result Execute(Order order, ChangeContext context) => Items > 9 ? Invalid.Field("items", "Order.TooMany") : order.Add(Items);
            }

            [Endpoint("PUT /orders/{order}/start")]
            public sealed partial record StartOrder(Id<Order> Order) : ILoads<Order>
            {
                public async System.Threading.Tasks.ValueTask<Result<Order>> Load(Tarol.Persistence.IAggregateStore store, ChangeContext context, System.Threading.CancellationToken ct)
                    => (await store.Load(Order, context.Operation, ct)).TryGetValue(out Order? o) ? o : Order.Open();
                public Result Execute(Order order, ChangeContext context) => order.Add(0);
            }
            """;
        var generated = string.Join("\n", GeneratorTestHost.Run(GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, source)).GetRunResult()
            .GeneratedTrees.Select(t => t.GetText(TestContext.Current.CancellationToken).ToString()));

        // [Read] target and an Invalid.Field code of the change; ILoads that loads or starts: no Order.NotFound
        generated.ShouldContain("""Errors = new string[] { "Auth.Forbidden", "Customer.NotFound", "Idempotency.DuplicateKey", "Idempotency.KeyReused", "Order.NotFound", "Order.TooMany", "Stream.VersionConflict" },""");
        generated.ShouldContain("""Errors = new string[] { "Auth.Forbidden", "Idempotency.DuplicateKey", "Idempotency.KeyReused", "Stream.VersionConflict" },""");
    }

    [Fact]
    public void A_change_that_counts_a_lists_rows_may_answer_that_the_projection_is_building()     // N-37
    {
        const string source = GeneratorTestHost.Usings + """
            namespace Shop;

            [Endpoint("PUT /orders/{order}/close")]
            public sealed partial record CloseOrder(Id<Order> Order) : IReads<Order, Tarol.Queries.QueryRows, long>
            {
                public System.Threading.Tasks.ValueTask<Result<long>> Read(Tarol.Queries.QueryRows rows, Order order, ChangeContext context, System.Threading.CancellationToken ct)
                    => rows.Count<OrderRow>([], ct);
                public Result Execute(Order order, long others, ChangeContext context) => order.Add(0);
            }
            """;
        var generated = string.Join("\n", GeneratorTestHost.Run(GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, source)).GetRunResult()
            .GeneratedTrees.Select(t => t.GetText(TestContext.Current.CancellationToken).ToString()));

        generated.ShouldContain("""Errors = new string[] { "Auth.Forbidden", "Idempotency.DuplicateKey", "Idempotency.KeyReused", "Order.NotFound", "Projection.Building", "Stream.VersionConflict" },""");
    }

    [Fact]
    public void The_conflicts_of_the_aggregates_unique_keys_are_listed()           // C-16: a taken key fails the commit
    {
        const string source = GeneratorTestHost.Usings + """
            namespace Shop;

            [Unique(nameof(Name), Error = "Shelf.NameTaken")]
            [Unique(nameof(_code))]
            public partial class Shelf : AggregateRoot<Shelf>
            {
                private string? _code;
                public string Name { get; private set; } = "";
                public static Shelf Put(string name) { var s = new Shelf(Id<Shelf>.New()); s.Raise(new Placed(name)); return s; }
                public Success Rename(string name) => Raise(new Placed(name));
                public sealed record Placed(string Name) : Event;
                private void On(Placed e) { Name = e.Name; _code = e.Name; }
            }

            [Endpoint("POST /shelves")]
            public sealed partial record PutShelf(string Name) : ICreation<Shelf>
            {
                public Result<Shelf> Execute(ChangeContext context) => Shelf.Put(Name);
            }

            [Endpoint("PUT /shelves/{shelf}/name")]
            public sealed partial record RenameShelf(Id<Shelf> Shelf, string Name) : IChange<Shelf>
            {
                public Result Execute(Shelf shelf, ChangeContext context) => shelf.Rename(Name);
            }
            """;
        var generated = string.Join("\n", GeneratorTestHost.Run(GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, source)).GetRunResult()
            .GeneratedTrees.Select(t => t.GetText(TestContext.Current.CancellationToken).ToString()));

        generated.ShouldContain("""Errors = new string[] { "Auth.Forbidden", "Idempotency.DuplicateKey", "Idempotency.KeyReused", "Shelf.CodeTaken", "Shelf.NameTaken", "Stream.VersionConflict" },""");
        generated.ShouldContain("""Errors = new string[] { "Auth.Forbidden", "Idempotency.DuplicateKey", "Idempotency.KeyReused", "Shelf.CodeTaken", "Shelf.NameTaken", "Shelf.NotFound", "Stream.VersionConflict" },""");
    }

    [Fact]
    public void The_static_problem_codes_of_a_change_are_its_metadata()            // BC-3: x-tarol-errors
    {
        const string source = GeneratorTestHost.Usings + """
            namespace Shop;

            [Endpoint("POST /orders/{order}/ship")]
            public sealed record ShipOrder(Id<Order> Order, int Items) : IChange<Order>
            {
                private const string Late = "Order.Late";

                public Result Execute(Order order, ChangeContext context) => context.Now.Hour > 20 ? Error.Conflict(Late) : Check(order, Items);

                private static Result Check(Order order, int items)
                    => items > 9 ? Error.Conflict(detail: "too many", code: "Order.TooMany")
                     : items < 0 ? Error.Forbidden()
                     : items == 0 ? Error.Conflict("Order." + order.Id)
                     : order.Add(items);
            }
            """;
        var generated = string.Join("\n", GeneratorTestHost.Run(GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, source)).GetRunResult()
            .GeneratedTrees.Select(t => t.GetText(TestContext.Current.CancellationToken).ToString()));

        generated.ShouldContain("""Errors = new string[] { "Auth.Forbidden", "Idempotency.DuplicateKey", "Idempotency.KeyReused", "Order.Late", "Order.NotFound", "Order.TooMany", "Stream.VersionConflict" },""");
        generated.ShouldContain("""new("order", "id", web.Names(("Order", null))[0]) { Aggregate = "Order" }""");
    }

    [Fact]
    public void The_code_of_a_conditioned_grant_is_in_the_changes_metadata()          // N-5
    {
        const string source = GeneratorTestHost.Usings + """
            namespace Shop;

            [Endpoint("POST /orders/{order}/ship")]
            public sealed record ShipOrder(Id<Order> Order, int Items) : IChange<Order>
            {
                public Result Execute(Order order, ChangeContext context) => order.Add(Items);
            }

            public static class Roles
            {
                public static void Map(Tarol.Security.ChangeRoles roles)
                    => roles.Role("clerk").May<ShipOrder, Order>(static (change, order, user) => order.Items < 10, "Order.TooBig");
            }
            """;
        var generated = string.Join("\n", GeneratorTestHost.Run(GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, source)).GetRunResult()
            .GeneratedTrees.Select(t => t.GetText(TestContext.Current.CancellationToken).ToString()));

        generated.ShouldContain("\"Order.TooBig\"");
    }

    [Fact]
    public void The_code_of_a_relation_grant_is_in_the_changes_metadata()          // N-16
    {
        const string source = GeneratorTestHost.Usings + """
            namespace Shop;

            [Endpoint("POST /orders/{order}/ship")]
            public sealed record ShipOrder(Id<Order> Order, int Items) : IChange<Order>
            {
                public Result Execute(Order order, ChangeContext context) => order.Add(Items);
            }

            public sealed class Assigned : Tarol.Security.IRelation
            {
                public System.Threading.Tasks.ValueTask<System.Collections.Generic.IReadOnlySet<System.Guid>> Related(System.Security.Claims.ClaimsPrincipal user,
                    Tarol.Kernel.OperationContext operation, System.Threading.CancellationToken cancellationToken)
                    => new(new System.Collections.Generic.HashSet<System.Guid>());
            }

            public static class Roles
            {
                public static void Map(Tarol.Security.ChangeRoles roles)
                    => roles.Role("clerk").MayRelated<ShipOrder, Order, Assigned>(static (change, order) => order.Id.Value, "Order.NotAssigned");
            }
            """;
        var generated = string.Join("\n", GeneratorTestHost.Run(GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, source)).GetRunResult()
            .GeneratedTrees.Select(t => t.GetText(TestContext.Current.CancellationToken).ToString()));

        generated.ShouldContain("\"Order.NotAssigned\"");
    }

    [Fact]
    public void An_assembly_without_entries_gets_nothing()
        => GeneratorTestHost.Run(GeneratorTestHost.Compile(true, GeneratorTestHost.Domain)).GetRunResult().GeneratedTrees.ShouldBeEmpty();

    [Fact]
    public void Without_OpenApi_no_transformers_are_generated()
        => GeneratorTestHost.Run(GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, Sources.Entries)).GetRunResult().GeneratedTrees
            .ShouldNotContain(t => t.FilePath.EndsWith("GeneratedOpenApi.g.cs", StringComparison.Ordinal));

    // ---- [ClientType]: types the client has in an npm package ----

    private const string Marked = """
        using Tarol.Kernel;

        namespace Colours;

        [ClientType("Colour", "@shop/colours")]
        public sealed record Shade(int Value)
        {
            [ClientType("Tone", "@shop/colours")]
            public sealed class Inner;
        }

        [ClientType("Hidden", "@shop/colours")]
        internal sealed class Hidden
        {
            [ClientType("Covered", "@shop/colours")]
            public sealed class Covered;
        }

        [ClientType("Several", "@shop/colours")]
        public sealed class Several<T>;

        public static class OfAll<T>
        {
            [ClientType("Within", "@shop/colours")]
            public sealed class Within;
        }

        public sealed class Plain;
        """;

    /// <summary>The same library as a package has it (a file) and as an editor does (another project's compilation).</summary>
    private static MetadataReference Library(bool file, string name = "Colours", string source = Marked)
    {
        var library = GeneratorTestHost.Compile(false, source).WithAssemblyName(name);
        if (!file)
            return library.ToMetadataReference();
        using var stream = new MemoryStream();
        library.Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success.ShouldBeTrue();
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static string OpenApi(CSharpCompilation compilation)
        => GeneratorTestHost.Run(compilation).GetRunResult().GeneratedTrees.Single(static t => t.FilePath.EndsWith("GeneratedOpenApi.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken).ToString();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_marked_type_of_a_library_Should_be_named_and_one_nobody_can_name_not(bool file)
    {
        var compilation = GeneratorTestHost.Compile(true, GeneratorTestHost.Domain, Sources.Entries);

        var generated = OpenApi(compilation.AddReferences(Library(file)));

        generated.ShouldContain("""
                private static (string Name, string From)? ClientType(global::System.Type type)
                    => (type.Assembly.GetName().Name, type.FullName) switch
                    {
                        ("Colours", "Colours.Shade") => ("Colour", "@shop/colours"),
                        ("Colours", "Colours.Shade+Inner") => ("Tone", "@shop/colours"),
                        _ => null,
                    };
            """);
        // the two above are all: no internal one, none inside something internal, none that needs an argument
        generated.Split("\"@shop/colours\"").Length.ShouldBe(3);
        // without one, not a word of it
        OpenApi(compilation).ShouldNotContain("ClientType");
        OpenApi(compilation).ShouldNotContain("x-tarol-import");
    }

    [Fact]
    public void A_marked_type_of_the_application_Should_be_named_too_and_the_code_compile()
    {
        const string own = """
            namespace Shop;

            [Tarol.Kernel.ClientType("Say \"hi\"", "@shop/words")]
            internal sealed record Greeting(string Text);

            internal static class Holder
            {
                [Tarol.Kernel.ClientType("Own", "@shop/words")]
                private sealed class Own;
            }

            [Tarol.Kernel.ClientType("Near", "@shop/words")]
            file sealed class Near;
            """;

        OpenApi(GeneratorTestHost.Compile(true, GeneratorTestHost.Domain, Sources.Entries, own)).ShouldContain("""
                        ("Shop.Api", "Shop.Greeting") => ("Say \"hi\"", "@shop/words"),
                        _ => null,
            """);
        string.Join("\n", GeneratorTestHost.Diagnose(true, Sources.Entries, own).Select(d => d.ToString())).ShouldBeEmpty();
    }

    [Fact]
    public void Marked_types_nobody_uses_Should_not_break_the_build()
    {
        const string old = """
            using System;
            using System.Diagnostics.CodeAnalysis;
            using Tarol.Kernel;

            namespace Colours.@event;

            [Obsolete("Use Shade."), ClientType("Old", "@shop/colours")]
            public sealed class Old;

            [Obsolete("Use Shade.", error: true), ClientType("Gone", "@shop/colours")]
            public sealed class Gone;

            [Experimental("LIB1"), ClientType("Tried", "@shop/colours")]
            public sealed class Tried;

            [ClientType("Twice", "@shop/colours")]
            public sealed class Twice;
            """;
        var compilation = GeneratorTestHost.Compile(true, GeneratorTestHost.Domain, Sources.Entries)
            .AddReferences(Library(true, source: old), Library(true, "Paints", old.Replace("@shop/colours", "@shop/paints", StringComparison.Ordinal)));

        string.Join("\n", GeneratorTestHost.Diagnose(compilation).Select(static d => d.ToString())).ShouldBeEmpty();
        OpenApi(compilation).ShouldContain("""
                        ("Colours", "Colours.event.Twice") => ("Twice", "@shop/colours"),
                        ("Paints", "Colours.event.Twice") => ("Twice", "@shop/paints"),
            """);
    }

    /// <summary>What a converter reads has names only the converter knows, so the binder doesn't look for the record's members in it.</summary>
    [Theory]
    [InlineData("", "", true)]
    [InlineData("[JsonConverter(typeof(ShadeConverter))]", "", false)]
    [InlineData("[Own]", "", false)]                                             // an attribute derived from it
    [InlineData("[Tarol.Kernel.ClientType(\"Shade\", \"@shop/colours\")]", "", false)]
    [InlineData("", "[property: JsonConverter(typeof(ShadeConverter))] ", false)]
    public void A_record_with_a_converter_of_its_own_Should_not_be_searched_for_missing_members(string onType, string onMember, bool searched)
    {
        var source = GeneratorTestHost.Usings + $$"""
            namespace Shop;

            {{onType}}
            public sealed record Shade(int Depth);

            public sealed record Wall(int Height, {{onMember}}Shade Inside);

            public sealed class OwnAttribute : JsonConverterAttribute { public override JsonConverter CreateConverter(Type type) => new ShadeConverter(); }

            public sealed class ShadeConverter : JsonConverter<Shade>
            {
                public override Shade? Read(ref System.Text.Json.Utf8JsonReader reader, Type type, System.Text.Json.JsonSerializerOptions options) => null;
                public override void Write(System.Text.Json.Utf8JsonWriter writer, Shade value, System.Text.Json.JsonSerializerOptions options) => writer.WriteNullValue();
            }

            [Endpoint("POST /orders/{order}/paint")]
            public sealed partial record Paint(Id<Order> Order, Wall Front, System.Collections.Generic.IReadOnlyList<Wall> Others) : IChange<Order>
            {
                public Result Execute(Order order, ChangeContext context) => order.Add(1);
            }
            """;

        string.Join("\n", GeneratorTestHost.Diagnose(true, source).Select(static d => d.ToString())).ShouldBeEmpty();
        var generated = GeneratorTestHost.Run(GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, source)).GetRunResult().GeneratedTrees
            .Single(static t => t.FilePath.EndsWith("GeneratedEndpoints.g.cs", StringComparison.Ordinal)).GetText(TestContext.Current.CancellationToken).ToString();

        generated.Split("new(\"Height\", null, false").Length.ShouldBe(3);         // what stands around it is still looked for
        generated.Split("new(\"Depth\", null, false").Length.ShouldBe(searched ? 3 : 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_unrelated_file_Should_regenerate_nothing_beside_marked_types(bool file)
    {
        var compilation = GeneratorTestHost.Compile(true, GeneratorTestHost.Domain, Sources.Entries).AddReferences(Library(file));
        var driver = GeneratorTestHost.Run(compilation);
        var next = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText("namespace Shop; public sealed class Unrelated;", GeneratorTestHost.Parse, "Other.cs",
            cancellationToken: TestContext.Current.CancellationToken));

        Incrementality.RegeneratedOutputs(driver.RunGenerators(next, TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }

    private static (GeneratorDriver Driver, CSharpCompilation Compilation) First()
    {
        var compilation = GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, Sources.Entries);
        return (GeneratorTestHost.Run(compilation), compilation);
    }

    [Fact]
    public void An_unrelated_file_regenerates_nothing()
    {
        var (driver, compilation) = First();
        var next = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText("namespace Shop; public sealed class Unrelated;", GeneratorTestHost.Parse, "Other.cs",
            cancellationToken: TestContext.Current.CancellationToken));

        Incrementality.RegeneratedOutputs(driver.RunGenerators(next, TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }

    [Fact]
    public void Editing_an_Execute_body_regenerates_nothing()
    {
        var (driver, compilation) = First();
        var edited = Sources.Entries.Replace("=> order.Add(Count);", "=> order.Add(Count + 0);", StringComparison.Ordinal);
        var next = compilation.ReplaceSyntaxTree(compilation.SyntaxTrees.Single(t => t.FilePath == "Source1.cs"),
            CSharpSyntaxTree.ParseText(edited, GeneratorTestHost.Parse, "Source1.cs", cancellationToken: TestContext.Current.CancellationToken));

        Incrementality.RegeneratedOutputs(driver.RunGenerators(next, TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }

    [Fact]
    public void Editing_only_MaxBody_regenerates_the_limit()
    {
        const string entry = """
            using Tarol.Changes; using Tarol.Changes.AspNetCore; using Tarol.Results; using Tarol.StronglyTypedId;
            namespace Shop;
            [Endpoint("PUT /orders/{order}/text", MaxBody = 524_288)] public sealed partial record Write(Id<Order> Order, string Text) : IChange<Order> { public Result Execute(Order o, ChangeContext c) => o.Add(1); }
            """;
        var compilation = GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, entry);
        var driver = GeneratorTestHost.Run(compilation);
        var next = compilation.ReplaceSyntaxTree(compilation.SyntaxTrees.Single(t => t.FilePath == "Source1.cs"),
            CSharpSyntaxTree.ParseText(entry.Replace("524_288", "100_000", StringComparison.Ordinal), GeneratorTestHost.Parse, "Source1.cs", cancellationToken: TestContext.Current.CancellationToken));

        string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(static t => t.ToString())).ShouldContain("web.ReadJson(http, 524288);");
        string.Join("\n", driver.RunGenerators(next, TestContext.Current.CancellationToken).GetRunResult().GeneratedTrees.Select(static t => t.ToString()))
            .ShouldContain("web.ReadJson(http, 100000);");
    }
}

public sealed class DiagnosticTests
{
    private static string[] Diagnose(string body) => GeneratorTestHost.Diagnose(false, GeneratorTestHost.Usings + "namespace Shop;\n" + body).Ids();

    private static string Message(string body, string id)
        => GeneratorTestHost.Diagnose(false, GeneratorTestHost.Usings + "namespace Shop;\n" + body).First(d => d.Id == id).GetMessage(System.Globalization.CultureInfo.InvariantCulture);

    private const string Close = " : IChange<Order> { public Result Execute(Order o, ChangeContext c) => o.Add(1); }";

    [Theory]
    [InlineData("orders", "write the verb")]
    [InlineData("POST orders", "write the verb")]
    [InlineData("FETCH /orders/{order}", "'FETCH' is not GET")]
    public void TWEB001_the_route_is_a_verb_and_a_pattern(string route, string message)
        => Message($$"""[Endpoint("{{route}}")] public sealed partial record C(Id<Order> Order)""" + Close, "TWEB001").ShouldContain(message);

    [Fact]
    public void TWEB002_only_changes_and_views_are_entries()
    {
        Message("""[Endpoint("POST /x")] public sealed record NotAChange(int X);""", "TWEB002").ShouldContain("neither IChange<T>");
        Message("""[Endpoint("GET /orders/{order}")] public sealed partial record C(Id<Order> Order)""" + Close, "TWEB002").ShouldContain("not read with GET");
        Message("""[Endpoint("POST /orders/{order}/x", RequiresScope = true)] public sealed partial record C(Id<Order> Order)""" + Close, "TWEB002")
            .ShouldContain("RequiresScope applies to list and row queries");
        Message("""
            [Endpoint("POST /orders/{order}")] public sealed record V(Guid Id) : IView<Order, V> { public static V From(Order o) => new(o.Id.Value); }
            """, "TWEB002").ShouldContain("read with GET");
        Message("""
            [Endpoint("GET /items/{item}")] public partial class Item : AggregateRoot<Item> { public sealed record Made : Event; private void On(Made e) { } }
            """, "TWEB002").ShouldContain("stored state is not an API");
        Message("""
            [Endpoint("GET /orders/{id}")] public sealed record V(Guid Id) : IView<Order, V>
            {
                public static V From(Order o) => new(o.Id.Value);
                public static System.Threading.Tasks.ValueTask<V> From(Order o, ViewContext c, System.Threading.CancellationToken t) => System.Threading.Tasks.ValueTask.FromResult(new V(o.Id.Value));
            }
            """, "TWEB002").ShouldContain("a view declares one factory");
    }

    [Fact]
    public void MaxBody_is_the_limit_of_that_entry_s_body_only()
    {
        var compilation = GeneratorTestHost.Compile(false, GeneratorTestHost.Domain, GeneratorTestHost.Usings + """
            namespace Shop;
            [Endpoint("PUT /orders/{order}/text", MaxBody = 512 * 1024)] public sealed partial record Long(Id<Order> Order, string Text) : IChange<Order> { public Result Execute(Order o, ChangeContext c) => o.Add(1); }
            [Endpoint("PUT /orders/{order}/note")] public sealed partial record Short(Id<Order> Order, string Text) : IChange<Order> { public Result Execute(Order o, ChangeContext c) => o.Add(1); }
            [Endpoint("PUT /orders/{order}/page", MaxBody = 300_000)] public sealed partial record Page(Id<Order> Order, string Text, [Tarol.Files.File(Types = [Tarol.Files.FileTypes.Jpeg])] Tarol.Files.FileRef Photo) : IChange<Order> { public Result Execute(Order o, ChangeContext c) => o.Add(1); }
            public sealed record Draft(string Text);
            [Endpoint("POST /drafts", MaxBody = 400_000)] public sealed class Drafting : IOperation<Draft> { public System.Threading.Tasks.Task<Result> Run(Draft i, ChangeContext c, System.Threading.CancellationToken t) => System.Threading.Tasks.Task.FromResult(Result.Success); }
            """);

        var code = string.Join("\n", GeneratorTestHost.Run(compilation).GetRunResult().GeneratedTrees.Select(static t => t.ToString()));

        code.ShouldContain("web.ReadJson(http, 524288);");
        code.ShouldContain("web.ReadJson(http);");
        code.ShouldContain("web.ReadJson(http, 400000);");
        code.ShouldContain("(web), 300000);");
    }

    [Theory]
    [InlineData("""[Endpoint("PUT /orders/{order}/text", MaxBody = 0)] public sealed partial record C(Id<Order> Order, string Text)""" + Close, "at least 1")]
    [InlineData("""[Endpoint("POST /orders/{order}/close", MaxBody = 1000)] public sealed partial record C(Id<Order> Order)""" + Close, "reads none")]
    [InlineData("""[Endpoint("GET /orders/{order}", MaxBody = 1000)] public sealed record V(Guid Id) : IView<Order, V> { public static V From(Order o) => new(o.Id.Value); }""", "reads none")]
    [InlineData("""[Endpoint("GET /orders", MaxBody = 1000)] public sealed record Q(OrderState? State) : IQuery<OrderRow>;""", "reads none")]
    public void TWEB002_MaxBody_needs_a_body_and_a_size(string body, string message) => Message(body, "TWEB002").ShouldContain(message);

    [Fact]
    public void A_capability_link_is_a_change_without_a_policy_with_the_tenant_and_the_token_in_its_route()
    {
        Diagnose("""[Endpoint("POST /links/{tenant}/{token}/close", Capability = true)] public sealed partial record C(Id<Order> Order)""" + Close).ShouldBeEmpty();
        Message("""[Endpoint("POST /links/{tenant}/close", Capability = true)] public sealed partial record C(Id<Order> Order)""" + Close, "TWEB003")
            .ShouldContain("names the tenant and the token in its route");
        Message("""[Endpoint("POST /links/{tenant}/{token}", Capability = true, Policy = "p")] public sealed partial record C(Id<Order> Order)""" + Close, "TWEB002")
            .ShouldContain("has no Policy");
        Message("""
            [Endpoint("GET /links/{tenant}/{token}", Capability = true)] public sealed record V(Guid Id) : IView<Order, V> { public static V From(Order o) => new(o.Id.Value); }
            """, "TWEB002").ShouldContain("a change or a creation, not a read");
    }

    [Fact]
    public void TWEB003_route_values_bind_supported_members()
    {
        Message("""[Endpoint("POST /orders/{order}/{other}")] public sealed partial record C(Id<Order> Order)""" + Close, "TWEB003").ShouldContain("'{other}' is not a member");
        Message("""[Endpoint("POST /orders/{order}/{when}")] public sealed partial record C(Id<Order> Order, DateTimeOffset When)""" + Close, "TWEB003").ShouldContain("route members are Id<T>");
        Message("""
            [Endpoint("GET /orders")] public sealed record V(Guid Id) : IView<Order, V> { public static V From(Order o) => new(o.Id.Value); }
            """, "TWEB003").ShouldContain("exactly one value");
    }

    [Fact]
    public void TWEB004_two_entries_share_a_route()
        => Diagnose("""[Endpoint("POST /orders/{order}/a")] public sealed partial record A(Id<Order> Order)""" + Close + "\n"
                    + """[Endpoint("POST /orders/{id}/a")] public sealed partial record B(Id<Order> Id)""" + Close).ShouldContain("TWEB004");

    [Fact]
    public void TWEB005_webhook_factories()
    {
        Message("""
            public sealed record P(Guid Order);
            public sealed partial record C(Id<Order> Order) : IChange<Order>
            {
                [Webhook("carrier", "done")] public C From(P p) => new((Id<Order>)p.Order);
                public Result Execute(Order o, ChangeContext c) => o.Add(1);
            }
            """, "TWEB005").ShouldContain("public static method");
        Message("""
            public sealed record P(Guid Order);
            public sealed partial record C(Id<Order> Order) : IChange<Order>
            {
                [Webhook("carrier", "done")] public static C From(P p) => new((Id<Order>)p.Order);
                [Webhook("carrier", "done")] public static C From2(P p) => new((Id<Order>)p.Order);
                public Result Execute(Order o, ChangeContext c) => o.Add(1);
            }
            """, "TWEB005").ShouldContain("same (sender, type, version none)");
        Message("""
            public sealed record P(Guid Order);
            public static class NotAChange { [Webhook("carrier", "done")] public static int From(P p) => 1; }
            """, "TWEB005").ShouldContain("returns its change");
    }

    [Fact]
    public void Files_get_a_multipart_delegate_and_file_views()                          // step FI-B
        => Snapshot.Match("files", GeneratorTestHost.Run(GeneratorTestHost.Compile(true, GeneratorTestHost.Domain, Sources.Files)));

    [Fact]
    public void The_generated_file_entries_compile_without_warnings_with_and_without_OpenApi()
    {
        string.Join("\n", GeneratorTestHost.Diagnose(false, Sources.Files).Select(d => d.ToString())).ShouldBeEmpty();
        string.Join("\n", GeneratorTestHost.Diagnose(true, Sources.Files).Select(d => d.ToString())).ShouldBeEmpty();
    }

    [Fact]
    public void Operations_get_their_delegates_query_parameters_and_answers()            // N-47
        => Snapshot.Match("operations", GeneratorTestHost.Run(GeneratorTestHost.Compile(true, GeneratorTestHost.Domain, Sources.Operations)));

    [Fact]
    public void The_generated_operations_compile_without_warnings_with_and_without_OpenApi()
    {
        string.Join("\n", GeneratorTestHost.Diagnose(false, Sources.Operations).Select(d => d.ToString())).ShouldBeEmpty();
        string.Join("\n", GeneratorTestHost.Diagnose(true, Sources.Operations).Select(d => d.ToString())).ShouldBeEmpty();
    }

    private const string Asked = "public sealed record In(Id<Order> Order);\n";
    private const string Runs = " : IOperation<In> { public System.Threading.Tasks.Task<Result> Run(In i, ChangeContext c, System.Threading.CancellationToken t) => System.Threading.Tasks.Task.FromResult(Result.Success()); }";

    [Theory]
    [InlineData("""[Endpoint("POST /a/{order}")] public abstract class Op""", "public, non-generic, non-abstract class")]
    [InlineData("""[Endpoint("POST /a/{order}")] internal sealed class Op""", "public, non-generic, non-abstract class")]
    [InlineData("""[Endpoint("POST /a/{order}", Anonymous = true)] public sealed class Op""", "no Anonymous, no Capability")]
    [InlineData("""[Endpoint("POST /a/{tenant}/{token}/{order}", Capability = true)] public sealed class Op""", "no Anonymous, no Capability")]
    [InlineData("""[Endpoint("GET /a/{order}", Sensitive = true)] public sealed class Op""", "apply to reads")]
    [InlineData("""[Endpoint("GET /a/{order}", Produces = "text/plain")] public sealed class Op""", "content type of a FileAnswer")]
    [InlineData("""[Endpoint("POST /a/{order}")] public sealed class Op(int retries)""", "'retries' is not a service by its type")]
    public void TWEB002_an_operation_is_a_public_class_granted_by_role(string op, string message)
        => Message(Asked + op + Runs, "TWEB002").ShouldContain(message);

    [Fact]
    public void TWEB002_an_operations_input_is_its_own_record()
    {
        const string task = "System.Threading.Tasks.Task<Result> Run(IN i, ChangeContext c, System.Threading.CancellationToken t) => System.Threading.Tasks.Task.FromResult(Result.Success()); }";
        string Op(string name, string input, string route) => $"[Endpoint(\"{route}\")] public sealed class {name} : IOperation<{input}> {{ public " + task.Replace("IN", input, StringComparison.Ordinal);

        Message("public sealed partial record C(Id<Order> Order)" + Close + Op("Op", "C", "POST /a/{order}"), "TWEB002").ShouldContain("C is a change");
        Message(Asked + Op("A", "In", "POST /a/{order}") + Op("B", "In", "POST /b/{order}"), "TWEB002").ShouldContain("A takes In too");
        Message("public sealed record In([Read] string Order); " + Op("Op", "In", "POST /a"), "TWEB002").ShouldContain("[Read] goes on an Id<T> member");
        Message(FileUsings + "public sealed record In([File(Types = [FileTypes.Pdf])] FileRef Scan); " + Op("Op", "In", "POST /a"), "TWEB002").ShouldContain("takes no file");
        Message(Asked + """[Endpoint("POST /a/{order}", Raises = ["X.Y"])] public sealed partial record C(Id<Order> Order)""" + Close, "TWEB002").ShouldContain("apply to operations");
        Message(Asked + Op("Op", "In", "POST /a/{order}/{nope}"), "TWEB003").ShouldContain("'{nope}' is not a member");
    }

    [Theory]
    [InlineData("string[] Tags", "string[]")]
    [InlineData("Quote Quote", "Shop.Quote")]
    public void TWEB003_a_GET_operation_reads_single_values_from_the_query_string(string member, string type)
        => Message($$"""
            public sealed record Quote(string Text, int Count); public sealed record In({{member}});
            [Endpoint("GET /a")] public sealed class Op{{Runs}}
            """, "TWEB003").ShouldContain($"is a {type}, which cannot be read from the query string");

    private const string Rules = "using System.Collections.Generic;\nusing Tarol.Options;\npublic readonly partial record struct Zip([Length(4, 4)] string Value);\n";

    [Theory]
    [InlineData("public sealed record In(Id<Order> Order, Zip Bad);")]
    [InlineData("public sealed record In(Id<Order> Order, Zip? Bad);")]
    [InlineData("public sealed record In(Id<Order> Order, Option<Zip> Bad);")]
    [InlineData("public sealed record In(Id<Order> Order, IReadOnlyList<Zip> Bad);")]
    [InlineData("public sealed partial record In(Id<Order> Order, [Range(1, 5)] int Bad);")]                                        // a rule of its own
    [InlineData("public sealed partial record Line(Zip Zip) : IValidatable; public sealed record In(Id<Order> Order, Line[] Bad);")]
    [InlineData("public sealed record Line(Zip Zip); public sealed record In(Id<Order> Order, Line Bad);")]                         // in a plain record
    [InlineData("public readonly partial record struct Even(int Value) { private static void Validate(int value, ref ValidationErrors errors) { } } public sealed record In(Id<Order> Order, Even Bad);")]
    public void TWEB009_an_operations_input_with_rules_is_IValidatable(string input)
    {
        var found = GeneratorTestHost.Diagnose(false, GeneratorTestHost.Usings + "namespace Shop;\n" + Rules + input
            + """[Endpoint("POST /a/{order}")] public sealed class Op""" + Runs).Where(d => d.Id == "TWEB009").ShouldHaveSingleItem();

        found.Severity.ShouldBe(DiagnosticSeverity.Warning);
        found.GetMessage(System.Globalization.CultureInfo.InvariantCulture).ShouldBe("the input 'In' has members with validation rules (Bad) but does not implement IValidatable, so 'Op' runs with values nothing checked; declare it 'partial record In(…) : IValidatable'");
    }

    [Theory]
    [InlineData("public sealed partial record In(Id<Order> Order, Zip Bad) : IValidatable;")]
    [InlineData("public sealed record In(Id<Order> Order, string? Wish = null, int Count = 1, IReadOnlyList<Id<Order>>? More = null);")]  // no rule to miss
    public void TWEB009_is_silent_when_nothing_is_missed(string input)
        => Diagnose(Rules + input + """[Endpoint("POST /a/{order}")] public sealed class Op""" + Runs).ShouldNotContain("TWEB009");

    private const string FileUsings = "using Tarol.Files;\nusing Tarol.Options;\n";

    [Fact]
    public void TWEB008_a_file_member_needs_File_with_types()
    {
        Message(FileUsings + """[Endpoint("POST /orders/{order}/r")] public sealed partial record C(Id<Order> Order, FileRef Receipt)""" + Close, "TWEB008")
            .ShouldContain("needs [File(Types = [...])]");
        Message(FileUsings + """[Endpoint("POST /orders/{order}/r")] public sealed partial record C(Id<Order> Order, [File] FileRef Receipt)""" + Close, "TWEB008")
            .ShouldContain("names the accepted types");
        Message(FileUsings + """[Endpoint("POST /orders/{order}/r")] public sealed partial record C(Id<Order> Order, [File(Types = [FileTypes.Pdf], MaxBytes = 0)] FileRef Receipt)""" + Close, "TWEB008")
            .ShouldContain("MaxBytes is at least 1");
        Message(FileUsings + """[Endpoint("POST /orders/{order}/r")] public sealed partial record C(Id<Order> Order, [File(Types = [FileTypes.Pdf])] string Receipt)""" + Close, "TWEB008")
            .ShouldContain("goes on a FileRef");
    }

    [Fact]
    public void TWEB008_a_file_reference_never_comes_from_the_json()
    {
        Message(FileUsings + """[Endpoint("POST /orders/{order}/r")] public sealed partial record C(Id<Order> Order, FileRef[] Receipts)""" + Close, "TWEB008")
            .ShouldContain("direct [File] member");
        Message(FileUsings + """[Endpoint("POST /orders/{order}/r")] public sealed partial record C(Id<Order> Order, Option<FileRef> Receipt)""" + Close, "TWEB008")
            .ShouldContain("direct [File] member");
        Message(FileUsings + """
            public sealed record Proof(string Kind, FileRef File);
            [Endpoint("POST /orders/{order}/r")] public sealed partial record C(Id<Order> Order, Proof Proof)
            """ + Close, "TWEB008").ShouldContain("nested record");
        Message(FileUsings + """[Endpoint("POST /links/{tenant}/{token}", Capability = true)] public sealed partial record C(Id<Order> Order, [File(Types = [FileTypes.Pdf])] FileRef Receipt)""" + Close, "TWEB008")
            .ShouldContain("capability link takes no file");
    }

    [Theory]
    [InlineData("public sealed record Proof(string Kind) { public FileRef? File { get; init; } }")]
    [InlineData("public sealed record Proof { public required FileRef File { get; init; } }")]
    [InlineData("public sealed class Proof { public FileRef? File { get; set; } }")]                                    // no record
    [InlineData("public abstract record Base { public FileRef? File { get; init; } } public sealed record Proof(string Kind) : Base;")]
    [InlineData("public sealed record Proof(Dictionary<string, FileRef> Files);")]
    [InlineData("public sealed class Proof : List<FileRef>;")]
    [InlineData("[System.Text.Json.Serialization.JsonDerivedType(typeof(Scan), \"scan\")] public abstract record Proof; public sealed record Scan(FileRef File) : Proof;")]
    [InlineData("public sealed record Proof(A A); public sealed record A(B B); public sealed record B(C2 C); public sealed record C2(D D); public sealed record D(E E); public sealed record E(FileRef File);")]
    public void TWEB008_a_nested_file_reference_is_found_wherever_the_json_sets_it(string types)
        => Message(FileUsings + "using System.Collections.Generic;\n" + types + """[Endpoint("POST /orders/{order}/r")] public sealed partial record C(Id<Order> Order, Proof Proof)""" + Close, "TWEB008")
            .ShouldContain("nested record");

    [Theory]
    [InlineData("public sealed record Proof(string Kind) { [System.Text.Json.Serialization.JsonIgnore] public FileRef? File { get; init; } }")]
    [InlineData("public sealed record Proof(string Kind) { public FileRef? File => null; }")]
    [InlineData("public sealed class Album { public FileRef? Cover { get; set; } } public sealed record Proof(Id<Album> Album, Proof? Next);")]    // an id holds no file
    public void TWEB008_is_silent_where_the_json_sets_no_file_reference(string types)
        => Diagnose(FileUsings + types + """[Endpoint("POST /orders/{order}/r")] public sealed partial record C(Id<Order> Order, Proof Proof)""" + Close).ShouldNotContain("TWEB008");

    [Fact]
    public void A_file_view_declares_one_factory_and_is_read_with_GET()
    {
        Message(FileUsings + """
            [Endpoint("GET /orders/{order}/photo")]
            public sealed record P : IFileView<Order, P>
            {
                public static Option<FileRef> From(Order o) => Option.None;
                public static Option<FileRef> From(Order o, ViewContext c) => Option.None;
            }
            """, "TWEB002").ShouldContain("a file view declares one factory");
        Message(FileUsings + """
            [Endpoint("POST /orders/{order}/photo")]
            public sealed record P : IFileView<Order, P> { public static Option<FileRef> From(Order o) => Option.None; }
            """, "TWEB002").ShouldContain("read with GET");
    }

    [Fact]
    public void TWEB006_an_input_needs_a_constructor_for_its_members()
        => Diagnose("""
            [Endpoint("POST /orders/{order}/note")]
            public sealed partial record C : IChange<Order>
            {
                public Id<Order> Order { get; init; }
                public Id<Order> Target => Order;
                public Result Execute(Order o, ChangeContext c) => o.Add(1);
            }
            """).ShouldContain("TWEB006");

    [Theory]
    [InlineData("public sealed record Q(int? Nope) : IQuery<OrderRow>;", "has no typed column 'Nope'")]
    [InlineData("public sealed record Q(int Items) : IQuery<OrderRow>;", "a filter member is nullable")]
    [InlineData("public sealed record Q(long? Items) : IQuery<OrderRow>;", "holds int, not long")]
    [InlineData("public sealed record Q(S Sort = S.Customer) : IQuery<OrderRow>; public enum S { Customer }", "names no [Sort] member")]
    [InlineData("public sealed record Q([FromClaim(\"sub\")] OrderState State) : IQuery<OrderRow>;", "a string or a Guid")]
    [InlineData("public sealed record Q([AtLeast(\"Nope\")] int? From) : IQuery<OrderRow>;", "has no typed column 'Nope' for the [AtLeast] bound")]  // TN-44
    [InlineData("public sealed record Q([AtMost(nameof(OrderRow.Items))] long? Until) : IQuery<OrderRow>;", "holds int, not long")]
    [InlineData("public sealed record Q([AtMost(nameof(OrderRow.Items))] int Until) : IQuery<OrderRow>;", "a filter member is nullable")]
    [InlineData("public sealed record Q(string? Tags) : IQuery<OrderRow>;", "the column 'tags' is an array: filter it with an array member (string[]? Tags)")]  // N-19
    [InlineData("public sealed record Q(int[]? Tags) : IQuery<OrderRow>;", "the array column 'tags' holds string, not int")]
    [InlineData("public sealed record Q(long[]? Items) : IQuery<OrderRow>;", "the column 'items' holds int, not long")]
    [InlineData("public sealed record Q(string[]? Nope) : IQuery<OrderRow>;", "has no column 'Nope' for the set filter")]
    [InlineData("public sealed record Q(string[] Tags) : IQuery<OrderRow>;", "a filter member is nullable")]
    [InlineData("public sealed record Q([FromClaim(\"sub\")] string[]? Tags) : IQuery<OrderRow>;", "an array member is a set filter read from the query string")]
    [InlineData("public sealed record Q([Contains(\"Nope\")] string? Text) : IQuery<OrderRow>;", "has no text column 'Nope' to search")]
    [InlineData("public sealed record Q([Contains(nameof(OrderRow.Customer), nameof(OrderRow.Items))] string? Text) : IQuery<OrderRow>;", "has no text column 'Items' to search")]
    [InlineData("public sealed record Q([Contains(nameof(OrderRow.Tags))] string? Text) : IQuery<OrderRow>;", "has no text column 'Tags' to search")]
    [InlineData("public sealed record Q([Contains] string? Text) : IQuery<OrderRow>;", "names at least one text of OrderRow")]
    [InlineData("public sealed record Q([Contains(nameof(OrderRow.Customer))] string Text) : IQuery<OrderRow>;", "a filter member is nullable")]
    [InlineData("public sealed record Q([Contains(nameof(OrderRow.Customer))] int? Text) : IQuery<OrderRow>;", "a [Contains] member is a string, not int")]
    [InlineData("public sealed record Q([Contains(nameof(OrderRow.Customer)), FromClaim(\"sub\")] string? Text) : IQuery<OrderRow>;", "a [Contains] member is read from the query string")]
    [InlineData("public sealed record Q([property: Contains(nameof(OrderRow.Customer)), AtLeast(nameof(OrderRow.Customer))] string? Text) : IQuery<OrderRow>;", "and is no bound")]
    public void TQRY005_query_members_name_columns(string record, string message)
        => Message("[Endpoint(\"GET /q\")] " + record, "TQRY005").ShouldContain(message);

    [Fact]
    public void TWEB007_an_option_member_with_a_default_warns()                 // CC-5
    {
        Message("""[Endpoint("POST /orders/{order}/note")] public sealed record Note(Id<Order> Order, Tarol.Options.Option<string> Text = default) : IChange<Order> { public Result Execute(Order o, ChangeContext c) => o.Add(1); }""", "TWEB007")
            .ShouldContain("'Note.Text' is an Option<T> with a default value");
        Message("""[Endpoint("GET /orders/{order}")] public sealed record OrderView(Guid Id, Tarol.Options.Option<int> Items = default) : IView<Order, OrderView> { public static OrderView From(Order o) => new(o.Id.Value); }""", "TWEB007")
            .ShouldContain("'OrderView.Items'");
        Diagnose("""[Endpoint("POST /orders/{order}/note")] public sealed record Note(Id<Order> Order, Tarol.Options.Option<string> Text) : IChange<Order> { public Result Execute(Order o, ChangeContext c) => o.Add(1); }""")
            .ShouldNotContain("TWEB007");
    }

    [Fact]
    public void TQRY006_a_claim_member_named_by_the_route_warns()
        => Message("""[Endpoint("GET /c/{customer}")] public sealed record Q([FromClaim("sub")] string Customer) : IQuery<OrderRow>;""", "TQRY006")
            .ShouldContain("the claim wins");

    [Fact]
    public void A_list_is_read_with_GET()
        => Message("""[Endpoint("POST /q")] public sealed record Q(string? Customer) : IQuery<OrderRow>;""", "TWEB002").ShouldContain("read with GET");

    [Fact]
    public void Valid_entries_report_nothing()
        => Diagnose("""[Endpoint("POST /orders/{order}/a")] public sealed partial record A(Id<Order> Order)""" + Close).ShouldBeEmpty();
}

/// <summary>The list scope example of skills/tarol-list-endpoints/SKILL.md (TN-6), read from the file: every API name compiles.</summary>
public sealed class ListScopeSkillExampleTests
{
    [Fact]
    public void The_scope_example_compiles_with_the_generators()
    {
        var skill = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../src/Changes/Tarol.Changes.AspNetCore/skills/tarol-list-endpoints/SKILL.md"));
        var start = skill.IndexOf("[Endpoint(\"GET /logs\"", StringComparison.Ordinal);
        var example = skill[start..skill.IndexOf("```", start, StringComparison.Ordinal)];
        var source = GeneratorTestHost.Usings + """
            using System.Collections.Generic;
            using System.Security.Claims;
            using System.Threading;
            using System.Threading.Tasks;
            namespace Shop;

            [Projection("log-list")]
            public sealed partial record LogRow(Guid Id, Guid Child, Guid[] Tagged)
            {
                public static LogRow When(Order.Opened e, RecordedEvent r) => new(r.StreamId, Guid.Empty, []);
            }

            """ + example;

        GeneratorTestHost.Diagnose(false, source).Select(d => d.ToString()).ShouldBeEmpty();
    }
}

/// <summary>The example of skills/tarol-operation-endpoints/SKILL.md (N-47), read from the file: every API name compiles.</summary>
public sealed class OperationSkillExampleTests
{
    [Fact]
    public void The_example_compiles_with_the_generators()
    {
        var skill = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../src/Changes/Tarol.Changes.AspNetCore/skills/tarol-operation-endpoints/SKILL.md"));
        var start = skill.IndexOf("public sealed partial record DraftQuote", StringComparison.Ordinal);
        var example = skill[start..skill.IndexOf("```", start, StringComparison.Ordinal)];
        GeneratorTestHost.Diagnose(true, GeneratorTestHost.Usings + "using System.Threading;\nusing System.Threading.Tasks;\nnamespace Shop;\n" + example)
            .Select(d => d.ToString()).ShouldBeEmpty();
    }
}
