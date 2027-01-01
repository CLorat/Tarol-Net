using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tarol.Changes.Generators;
using Tarol.Primitives.Generators;
using Tarol.Queries.Generators;
using Tarol.Validations.Generators;

namespace Tarol.Changes.AspNetCore.Generators.Tests;

/// <summary>Compiles test sources against the real runtime packages (and ASP.NET Core) and runs the endpoint generator.</summary>
internal static class GeneratorTestHost
{
    public static readonly CSharpParseOptions Parse = new(LanguageVersion.Preview);

    private static IReadOnlyList<MetadataReference> References(bool openApi, bool pushTopics)
        => [
            .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Concat([
                    typeof(ChangeEndpoints).Assembly.Location,
                    typeof(Tarol.Queries.ListQuery).Assembly.Location,
                    typeof(Tarol.Security.ChangeAuthorization).Assembly.Location,
                    typeof(ChangePipeline).Assembly.Location,
                    typeof(Tarol.Persistence.IAggregateStore).Assembly.Location,
                    typeof(Tarol.Primitives.AggregateChanges).Assembly.Location,
                    typeof(Tarol.Validations.IValidatable).Assembly.Location,
                    typeof(Tarol.Results.Result).Assembly.Location,
                    typeof(Tarol.Options.None).Assembly.Location,
                    typeof(Tarol.Kernel.Actor).Assembly.Location,
                    typeof(Tarol.StronglyTypedId.IStronglyTypedId).Assembly.Location,
                    typeof(Tarol.Files.FileRef).Assembly.Location])
                .Concat(openApi ? [typeof(Microsoft.AspNetCore.OpenApi.OpenApiOptions).Assembly.Location, typeof(Microsoft.OpenApi.OpenApiSchema).Assembly.Location] : [])
                .Where(static path => !Path.GetFileName(path).StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
                                      && !Path.GetFileName(path).Contains(".Generators", StringComparison.Ordinal)
                                      && !Path.GetFileName(path).StartsWith("Microsoft.AspNetCore.OpenApi", StringComparison.Ordinal)
                                      && !Path.GetFileName(path).StartsWith("Microsoft.OpenApi", StringComparison.Ordinal)
                                      && !Path.GetFileName(path).StartsWith("Tarol.Messaging", StringComparison.Ordinal))   // only with pushTopics
                .Concat(pushTopics ? [typeof(Tarol.Messaging.SignalR.UiPushTopics).Assembly.Location, typeof(Tarol.Messaging.PublicationInfo).Assembly.Location] : [])
                .Concat(openApi ? [typeof(Microsoft.AspNetCore.OpenApi.OpenApiOptions).Assembly.Location, typeof(Microsoft.OpenApi.OpenApiSchema).Assembly.Location] : [])
                .Distinct(StringComparer.Ordinal)
                .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path))
        ];

    public const string Usings = """
        using System;
        using System.Text.Json.Serialization;
        using Tarol.Changes;
        using Tarol.Changes.AspNetCore;
        using Tarol.Primitives;
        using Tarol.Queries;
        using Tarol.Results;
        using Tarol.StronglyTypedId;
        using Tarol.Validations;

        """;

    public const string Domain = """
        using Tarol.Primitives;
        using Tarol.Results;
        using Tarol.StronglyTypedId;
        using Tarol.Validations;

        namespace Shop;

        public readonly partial record struct Quantity([Range(1, 10)] int Value);
        public readonly partial record struct Note([Length(1, 80)] string Value);

        public partial class Order : AggregateRoot<Order>
        {
            public int Items { get; private set; }
            public static Result<Order> Open() { var o = new Order(Id<Order>.New()); o.Raise(new Opened()); return o; }
            public Result Add(int items) => Raise(new Added(items));
            public sealed record Opened : Event;
            public sealed record Added(int Items) : Event;
            private void On(Opened e) => Items = 0;
            private void On(Added e) => Items += e.Items;
        }

        public enum OrderState { Open, Paid }

        [Tarol.Queries.Projection("order-list")]
        public sealed partial record OrderRow(System.Guid Id, string Customer, [Tarol.Queries.Sort] int Items, OrderState State, System.Guid Owner,
            System.DateOnly Day, System.TimeOnly Slot, string[] Tags)
        {
            public static OrderRow When(Order.Opened e, RecordedEvent r) => new(r.StreamId, "", 0, OrderState.Open, System.Guid.Empty, default, default, []);
            public OrderRow When(Order.Added e) => this with { Items = Items + e.Items };
        }
        """;

    public static CSharpCompilation Compile(bool openApi, params string[] sources) => Compile(openApi, false, sources);

    /// <summary>Compiles, with <paramref name="pushTopics"/> also against <c>Tarol.Messaging.SignalR</c> (BC-25: x-tarol-topics).</summary>
    public static CSharpCompilation Compile(bool openApi, bool pushTopics, params string[] sources)
        => CSharpCompilation.Create(
            "Shop.Api",
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, Parse, path: $"Source{i}.cs")),
            References(openApi, pushTopics),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
                // the SDK's default NoWarn: unification notes (Microsoft.OpenApi references System.Text.Json 8, the app runs 11)
                .WithSpecificDiagnosticOptions([new("CS1701", ReportDiagnostic.Suppress), new("CS1702", ReportDiagnostic.Suppress)]));

    public static GeneratorDriver Run(CSharpCompilation compilation)
        => CSharpGeneratorDriver
            .Create([new EndpointGenerator().AsSourceGenerator()], parseOptions: Parse,
                driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true))
            .RunGenerators(compilation);

    /// <summary>Generator diagnostics plus the compiler's warnings and errors with the Primitives, Changes and endpoint generators.</summary>
    public static ImmutableArray<Diagnostic> Diagnose(bool openApi, params string[] sources) => Diagnose(openApi, false, sources);

    /// <summary>As <see cref="Diagnose(bool, string[])"/>, with <paramref name="pushTopics"/> against <c>Tarol.Messaging.SignalR</c>.</summary>
    public static ImmutableArray<Diagnostic> Diagnose(bool openApi, bool pushTopics, params string[] sources) => Diagnose(Compile(openApi, pushTopics, [Domain, .. sources]));

    /// <summary>As <see cref="Diagnose(bool, string[])"/>, for a compilation with references of its own.</summary>
    public static ImmutableArray<Diagnostic> Diagnose(CSharpCompilation compilation)
    {
        _ = CSharpGeneratorDriver
            .Create([new AggregateGenerator().AsSourceGenerator(), new ChangesGenerator().AsSourceGenerator(), new ValidationGenerator().AsSourceGenerator(),
                new ProjectionGenerator().AsSourceGenerator(), new EndpointGenerator().AsSourceGenerator()], parseOptions: Parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);
        return [.. generatorDiagnostics, .. output.GetDiagnostics().Where(static d => d.Severity >= DiagnosticSeverity.Warning)];
    }

    public static string[] Ids(this ImmutableArray<Diagnostic> diagnostics) => [.. diagnostics.Select(static d => d.Id).Order(StringComparer.Ordinal)];
}

internal static class Sources
{
    public const string Lists = GeneratorTestHost.Usings + """
        namespace Shop;

        public enum OrderSort { [Descending] Items, Id }

        [Endpoint("GET /orders", Policy = "orders:read")]
        public sealed record OrderSearch(OrderState? State, string? Customer, OrderSort Sort = OrderSort.Items) : IQuery<OrderRow>;

        [Endpoint("GET /my/orders", RequiresScope = true)]
        public sealed record MyOrders(OrderState? State, System.DateOnly? Day, System.TimeOnly? Slot) : IQuery<OrderRow>;

        [Endpoint("GET /customers/{customer}/orders")]
        public sealed record CustomerOrders(string Customer, [FromClaim("owner")] Guid Owner) : IQuery<OrderRow>;

        [Endpoint("GET /orders/tagged")]
        public sealed record TaggedOrders(string[]? Tags, OrderState[]? State, System.Collections.Generic.IReadOnlyList<System.DateOnly>? Day) : IQuery<OrderRow>;

        [Endpoint("GET /orders/search")]
        public sealed record OrdersContaining([Contains(nameof(OrderRow.Customer))] string? Q, OrderState? State) : IQuery<OrderRow>;

        [Endpoint("GET /order-rows/{order}", RequiresScope = true, Restricted = true)]
        public sealed record OrderRowById(Id<Order> Order) : IRowQuery<OrderRow>;
        """;
    /// <summary>Step FI-B: a creation with a required and an optional file, a change with only a file, two file views.</summary>
    public const string Files = GeneratorTestHost.Usings + """
        using Tarol.Files;
        using Tarol.Options;

        namespace Shop;

        [Endpoint("POST /orders/{order}/receipt")]
        public sealed partial record AttachReceipt(Id<Order> Order, Note Note,
            [File(Types = [FileTypes.Jpeg, FileTypes.Pdf], MaxBytes = 2048)] FileRef Receipt,
            [property: JsonPropertyName("signature_image")] [File(Types = [FileTypes.Png])] FileRef? Signature) : IChange<Order>, IValidatable
        {
            public Result Execute(Order order, ChangeContext context) => order.Add(0);
        }

        [Endpoint("PUT /orders/{order}/photo")]
        public sealed partial record SetOrderPhoto(Id<Order> Order, [File(Types = [FileTypes.WebP])] FileRef Photo) : IChange<Order>
        {
            public Result Execute(Order order, ChangeContext context) => order.Add(0);
        }

        [Endpoint("GET /orders/{order}/photo")]
        public sealed record OrderPhoto : IFileView<Order, OrderPhoto>
        {
            public static Option<FileRef> From(Order order) => Option.None;
        }

        [Endpoint("GET /orders/{order}/receipt", Restricted = true)]
        public sealed record OrderReceipt : IFileView<Order, OrderReceipt>
        {
            public static Option<FileRef> From(Order order, ViewContext context) => Option.None;
        }
        """;

    /// <summary>Operations (N-47): a body with a read aggregate and services, a file, every kind of query member, no answer.</summary>
    public const string Operations = GeneratorTestHost.Usings + """
        using System.Threading;
        using System.Threading.Tasks;
        using Tarol.Options;

        namespace Shop;

        public interface IWriter { string? Write(string prompt); }
        public sealed class Clock;
        public sealed record Quote(string Text);

        public sealed partial record DraftQuote([Read] Id<Order> Order, Note Wish, [Read(Optional = true)] Id<Order>? Like, [Read] Option<Id<Order>> Base) : IValidatable;

        [Endpoint("POST /orders/{order}/quote-draft", Policy = "orders:write", Raises = ["Writer.Slow"])]
        public sealed class DraftQuoteOperation(Clock clock, IWriter? writer, IWriter second = null!) : IOperation<DraftQuote, Quote>
        {
            private const string Offline = "Writer.Offline";

            public Task<Result<Quote>> Run(DraftQuote input, ChangeContext context, CancellationToken cancellationToken)
                => Task.FromResult<Result<Quote>>(writer?.Write(input.Wish.ToString()) is { } text ? new Quote(text + clock + second) : Error.Unavailable(Offline));
        }

        public sealed record OrderSheet([Read] Id<Order> Order, bool Prices = false);

        [Endpoint("GET /orders/{order}/sheet", Produces = "application/pdf")]
        public sealed class OrderSheetOperation : IOperation<OrderSheet, FileAnswer>
        {
            Task<Result<FileAnswer>> IOperation<OrderSheet, FileAnswer>.Run(OrderSheet input, ChangeContext context, CancellationToken cancellationToken)
                => Task.FromResult<Result<FileAnswer>>(new FileAnswer(new byte[] { 1 }, "order.pdf"));
        }

        public enum Size { Small, Large }

        public sealed partial record Suggest(int Count, Quantity Pieces, [property: JsonPropertyName("the_size")] Size Size = Size.Large, DateOnly? Day = null,
            TimeOnly? At = null, DateTimeOffset? Since = null, Id<Order>? Than = null, Option<string> Text = default, decimal Price = 1.5m) : IValidatable;

        [Endpoint("GET /suggestions")]
        public sealed class SuggestOperation : IOperation<Suggest, string[]>
        {
            public Task<Result<string[]>> Run(Suggest input, ChangeContext context, CancellationToken cancellationToken) => Task.FromResult<Result<string[]>>(new[] { "a" });
        }

        public sealed record Ping;

        [Endpoint("POST /ping")]
        public sealed class PingOperation : IOperation<Ping>
        {
            public Task<Result> Run(Ping input, ChangeContext context, CancellationToken cancellationToken) => Task.FromResult(Result.Success());
        }
        """;

    public const string Entries = GeneratorTestHost.Usings + """
        namespace Shop;

        [Endpoint("POST /orders", Policy = "orders:write")]
        public sealed partial record OpenOrder(string Customer) : ICreation<Order>
        {
            public Result<Order> Execute(ChangeContext context) => Order.Open();
        }

        [Endpoint("POST /orders/{order}/items")]
        public sealed partial record AddItems(Id<Order> Order, Quantity Quantity, [property: JsonPropertyName("note_text")] Note? Note = null, int Priority = 2) : IChange<Order>, IValidatable
        {
            public Result Execute(Order order, ChangeContext context) => order.Add(Quantity.Value);
        }

        [Endpoint("DELETE /orders/{order}/lines/{line}", Anonymous = true)]
        public sealed partial record RemoveLine(Id<Order> Order, int Line) : IChange<Order>
        {
            public Result Execute(Order order, ChangeContext context) => order.Add(-Line);
        }

        [Endpoint("GET /orders/{order}")]
        public sealed record OrderView(Guid Id, int Items) : IView<Order, OrderView>
        {
            public static OrderView From(Order order) => new(order.Id.Value, order.Items);
        }

        public sealed record ShippedV1(Guid Order, int Count);

        public sealed partial record ShipItems(Id<Order> Order, int Count) : IChange<Order>
        {
            [Webhook("carrier", "shipment.done", Version = "1")]
            public static ShipItems From(ShippedV1 s) => new((Id<Order>)s.Order, s.Count);

            public Result Execute(Order order, ChangeContext context) => order.Add(Count);
        }
        """;
}
