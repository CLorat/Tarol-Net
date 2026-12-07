using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tarol.Changes.Generators;
using Tarol.Primitives.Generators;
using Tarol.Validations.Generators;

namespace Tarol.Messaging.Generators.Tests;

/// <summary>Compiles test sources against the real runtime packages and runs the consumer generator.</summary>
internal static class GeneratorTestHost
{
    public static readonly CSharpParseOptions Parse = new(LanguageVersion.Preview);

    /// <summary>The UI push and the OpenAPI package: only <see cref="CompileWeb"/> has them (they make GeneratedUiTopics).</summary>
    private static readonly string[] Web = ["Tarol.Messaging.SignalR.dll", "Microsoft.AspNetCore.OpenApi.dll", "Microsoft.OpenApi.dll"];

    private static IReadOnlyList<PortableExecutableReference> All { get; } =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Concat([
                typeof(MessageConsumers).Assembly.Location,
                typeof(Tarol.Sagas.DeliveryPolicy).Assembly.Location,
                typeof(Tarol.Changes.ChangePipeline).Assembly.Location,
                typeof(Tarol.Persistence.IAggregateStore).Assembly.Location,
                typeof(Tarol.Primitives.AggregateChanges).Assembly.Location,
                typeof(Tarol.Validations.IValidatable).Assembly.Location,
                typeof(Tarol.Results.Result).Assembly.Location,
                typeof(Tarol.Options.None).Assembly.Location,
                typeof(Tarol.Kernel.Actor).Assembly.Location,
                typeof(Tarol.StronglyTypedId.IStronglyTypedId).Assembly.Location])
            .Where(static path => !Path.GetFileName(path).StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
                                  && !Path.GetFileName(path).Contains(".Generators", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Concat([typeof(Tarol.Messaging.SignalR.UiPushTopics).Assembly.Location, typeof(Microsoft.AspNetCore.OpenApi.OpenApiOptions).Assembly.Location,
                typeof(Microsoft.OpenApi.OpenApiDocument).Assembly.Location])
            .Distinct(StringComparer.Ordinal)
            .Select(static path => MetadataReference.CreateFromFile(path)),
    ];

    // after All: static fields initialize in order
    private static readonly IReadOnlyList<MetadataReference> References = [.. All.Where(static r => !Web.Contains(Path.GetFileName(r.FilePath), StringComparer.Ordinal))];

    public const string Usings = """
        using System;
        using System.Text.Json.Serialization;
        using Tarol.Changes;
        using Tarol.Messaging;
        using Tarol.Primitives;
        using Tarol.Results;
        using Tarol.StronglyTypedId;
        using Tarol.Validations;

        """;

    public const string Domain = """
        using Tarol.Primitives;
        using Tarol.Results;
        using Tarol.StronglyTypedId;

        namespace Shop;

        public partial class Order : AggregateRoot<Order>
        {
            public decimal Paid { get; private set; }
            public static Order Open() { var o = new Order(Id<Order>.New()); o.Raise(new Opened()); return o; }
            public Result Pay(decimal amount) => Raise(new PaymentRecorded(amount));
            public sealed record Opened : Event;
            public sealed record PaymentRecorded(decimal Amount) : Event;
            private void On(Opened e) => Paid = 0;
            private void On(PaymentRecorded e) => Paid += e.Amount;
        }
        """;

    public static CSharpCompilation Compile(params string[] sources)
        => CSharpCompilation.Create(
            "Shop.Billing",
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, Parse, path: $"Source{i}.cs")),
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    /// <summary>An application with the UI push and an OpenAPI document (<c>Tarol.Messaging.SignalR</c>, <c>Microsoft.AspNetCore.OpenApi</c>).</summary>
    public static CSharpCompilation CompileWeb(params string[] sources)
        => Compile(sources).WithReferences(All)                     // the SDK's default /nowarn (as Tarol.Changes.AspNetCore.Generators.Tests)
            .WithOptions(Compile().Options.WithSpecificDiagnosticOptions([new("CS1701", ReportDiagnostic.Suppress), new("CS1702", ReportDiagnostic.Suppress)]));

    /// <summary>The compiler's warnings and errors of a web compilation with the consumer generator.</summary>
    public static ImmutableArray<Diagnostic> DiagnoseWeb(params string[] sources)
    {
        _ = CSharpGeneratorDriver.Create([new ConsumerGenerator().AsSourceGenerator()], parseOptions: Parse)
            .RunGeneratorsAndUpdateCompilation(CompileWeb(sources), out var output, out var generatorDiagnostics);
        return [.. generatorDiagnostics, .. output.GetDiagnostics().Where(static d => d.Severity >= DiagnosticSeverity.Warning)];
    }

    public static GeneratorDriver Run(CSharpCompilation compilation)
        => CSharpGeneratorDriver
            .Create([new ConsumerGenerator().AsSourceGenerator()], parseOptions: Parse,
                driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true))
            .RunGenerators(compilation);

    /// <summary>Generator diagnostics plus the compiler's warnings and errors with the Primitives, Changes, Validations and consumer generators.</summary>
    public static ImmutableArray<Diagnostic> Diagnose(params string[] sources)
    {
        var compilation = Compile([Domain, .. sources]);
        _ = CSharpGeneratorDriver
            .Create([new AggregateGenerator().AsSourceGenerator(), new ChangesGenerator().AsSourceGenerator(), new ValidationGenerator().AsSourceGenerator(),
                new ConsumerGenerator().AsSourceGenerator()], parseOptions: Parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);
        return [.. generatorDiagnostics, .. output.GetDiagnostics().Where(static d => d.Severity >= DiagnosticSeverity.Warning)];
    }

    public static string[] Ids(this ImmutableArray<Diagnostic> diagnostics) => [.. diagnostics.Select(static d => d.Id).Order(StringComparer.Ordinal)];
}

internal static class Sources
{
    public const string Consumers = GeneratorTestHost.Usings + """
        namespace Shop;

        public sealed record InvoicePaidV1(Guid Order, decimal Amount);
        public sealed record InvoicePaidV2(Guid Order, MoneyV2 Paid);
        public sealed record MoneyV2(decimal Amount, string Currency);

        public sealed partial record RecordPayment(Id<Order> Order, decimal Amount) : IChange<Order>
        {
            [Consumes("billing.invoice-paid", 1)]
            public static RecordPayment From(InvoicePaidV1 m) => new((Id<Order>)m.Order, m.Amount);

            [Consumes("billing.invoice-paid", 2)]
            public static RecordPayment From(InvoicePaidV2 m, Message envelope) => new((Id<Order>)m.Order, m.Paid.Amount);

            public Result Execute(Order order, ChangeContext context) => order.Pay(Amount);
        }

        public sealed partial record OpenForPayment(Guid Reference) : ICreation<Order>
        {
            [Consumes("billing.invoice-paid", 1, Name = "OpenOnPayment")]
            public static OpenForPayment From(InvoicePaidV1 m) => new(m.Order);

            public Result<Order> Execute(ChangeContext context) => Order.Open();
        }
        """;

    public const string Publications = GeneratorTestHost.Usings + """
        namespace Shop;

        public sealed record OrderPaidV1(Guid Order, decimal Amount);
        public sealed record OrderPaidV2(Guid Order, MoneyV2 Paid);
        public sealed record MoneyV2(decimal Amount, string Currency);
        public sealed record OrderMovedV1(Guid Order);
        public sealed record OrderShippedV1(string Carrier);

        public partial class Order
        {
            public Result Ship(string carrier) => Raise(new Shipped(carrier));
            public abstract record Moved : Event;
            public sealed record Shipped(string Carrier) : Moved;
            private void On(Shipped e) { }
        }

        public static class Publications
        {
            [Publishes<Order.PaymentRecorded>("shop.order-paid", 1)]
            public static OrderPaidV1 PaidV1(Order.PaymentRecorded e, RecordedEvent r) => new(r.StreamId, e.Amount);

            [Publishes<Order.PaymentRecorded>("shop.order-paid", 2)]
            internal static OrderPaidV2? PaidV2(Order.PaymentRecorded e, RecordedEvent r) => e.Amount > 0 ? new(r.StreamId, new(e.Amount, "EUR")) : null;

            [Publishes<Order.Moved>("shop.order-moved", 1)]
            public static OrderMovedV1 Moved(Order.Moved e, RecordedEvent r) => new(r.StreamId);

            [Publishes<Order.Shipped>("shop.order-shipped", 1)]
            public static OrderShippedV1 Shipped(Order.Shipped e) => new(e.Carrier);
        }
        """;

    /// <summary>Publications whose mapping methods take the aggregate as it was right after the event.</summary>
    public const string StatePublications = GeneratorTestHost.Usings + """
        namespace Shop;

        public sealed record OrderPaidV1(Guid Order, decimal Amount, decimal Total);
        public sealed record OrderOpenedV1(Guid Order);
        public sealed record OrderNotedV1(string Note);

        public partial class Order
        {
            public Result Note(string note) => Raise(new Noted(note));
            public sealed record Noted(string Note) : Event;
            private void On(Noted e) { }
        }

        public static class Publications
        {
            [Publishes<Order.PaymentRecorded>("shop.order-paid", 1)]
            public static OrderPaidV1 PaidV1(Order.PaymentRecorded e, RecordedEvent r, Order order) => new(r.StreamId, e.Amount, order.Paid);

            [Publishes<Order.Opened>("shop.order-opened", 1)]
            public static OrderOpenedV1 Opened(Order.Opened e, Order order) => new(order.Id.Value);

            [Publishes<Order.Noted>("shop.order-noted", 1)]
            public static OrderNotedV1 Noted(Order.Noted e) => new(e.Note);
        }
        """;

    /// <summary>A fan-out consumer (one change per element) and one that may have nothing to do.</summary>
    public const string FanOutConsumers = GeneratorTestHost.Usings + """
        namespace Shop;

        public sealed record PaidManyV1(Guid[] Orders, decimal Amount);
        public sealed record MaybePaidV1(Guid Order, decimal Amount);

        public sealed partial record PayEach(Id<Order> Order, decimal Amount) : IChange<Order>
        {
            [Consumes("billing.paid-many", 1)]
            public static System.Collections.Generic.IEnumerable<PayEach> From(PaidManyV1 m) => System.Linq.Enumerable.Select(m.Orders, o => new PayEach((Id<Order>)o, m.Amount));

            [Consumes("billing.maybe-paid", 1)]
            public static PayEach? From(MaybePaidV1 m) => m.Amount == 0 ? null : new((Id<Order>)m.Order, m.Amount);

            public Result Execute(Order order, ChangeContext context) => order.Pay(Amount);
        }

        """;
}
