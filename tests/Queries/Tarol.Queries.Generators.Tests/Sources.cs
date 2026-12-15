namespace Tarol.Queries.Generators.Tests;

internal static class Sources
{
    /// <summary>A row with every column type, a creating When with the RecordedEvent, an entity event, and a nested one.</summary>
    public const string Projections = """
        using System;
        using Tarol.Primitives;
        using Tarol.Queries;

        namespace Shop;

        [Projection("order-list", Version = 2)]
        public sealed partial record OrderRow(Guid Id, string Customer, [Sort] DateTimeOffset At, OrderState State, int Lines, decimal Total,
            string? Note, DateTimeOffset? PaidAt, OrderState? Previous, bool Urgent, long Big, short Small, double Score, Guid Owner, int[] Tags,
            Guid[]? Watchers, System.Collections.Generic.IReadOnlyList<string> Labels, OrderState[] History,
            [Sort] DateOnly Due, TimeOnly? Slot)
        {
            [Sort]
            public string UrlPath => "/orders/" + Id;

            public static OrderRow When(Order.Opened e, RecordedEvent r)
                => new(r.StreamId, e.Customer, e.At, OrderState.Open, 0, 0m, null, null, null, false, 0, 0, 0, Guid.Empty, [], null, [], [], default, null);

            public OrderRow When(Line.Added e) => this with { Lines = Lines + e.Quantity };

            public OrderRow When(Order.WasClosed e, RecordedEvent r) => this with { State = OrderState.Paid, PaidAt = r.RecordedAt };
        }

        public static partial class Reports
        {
            [Projection("customers")]
            public sealed partial record CustomerRow(Guid Id, [Sort] Guid Since)
            {
                public static CustomerRow When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, r.EventId);
            }
        }
        """;

    /// <summary>Copies (Tarol Atlas 03): a positional and a body member, a nullable copy, two references to one row.</summary>
    public const string Copies = """
        using System;
        using Tarol.Primitives;
        using Tarol.Queries;

        namespace Shop;

        [Projection("customer-list")]
        public sealed partial record CustomerRow(Guid Id, string Name, string? Email, [Sort] DateTimeOffset Since)
        {
            public static CustomerRow When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, "", null, r.RecordedAt);
        }

        [Projection("invoices", Version = 3)]
        public sealed partial record InvoiceRow(Guid Id, Guid Customer, Guid? Payer,
            [From<CustomerRow>(nameof(Customer), nameof(CustomerRow.Email))] string? CustomerEmail)
        {
            [From<CustomerRow>(nameof(Customer), nameof(CustomerRow.Name))]
            [Sort] public string CustomerName { get; init; } = "";

            [From<CustomerRow>(nameof(Payer), nameof(CustomerRow.Since))]
            public DateTimeOffset PayerSince { get; init; }

            public static InvoiceRow When(Order.Opened e, RecordedEvent r) => new(r.StreamId, Guid.Empty, null, null);
        }
        """;

    /// <summary>Rollups (Tarol Atlas 07, D-21): a count with a filter, a collection of ids over a list of ids, of a column, of an array column, a positional rollup; a max of an enum, a min of a date over a list reference, a max of a decimal and of a string; a max and a min within a hierarchy (§27); a max matched by the row's columns with a second reference, a max over a rollup and a collection through the referencing row's own id (§29).</summary>
    public const string Rollups = """
        using System;
        using System.Collections.Generic;
        using Tarol.Primitives;
        using Tarol.Queries;

        namespace Shop;

        [Projection("customer-list", Version = 2)]
        public sealed partial record CustomerRow(Guid Id, string Name, [Count<OrderRow>(nameof(OrderRow.Payer))] int Paid)
        {
            [Count<OrderRow>(nameof(OrderRow.Customer), Where = nameof(OrderRow.IsOpen))]
            [Sort] public int OpenOrders { get; init; }

            [Collect<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.Id))]
            public IReadOnlyList<Guid> Orders { get; init; } = [];

            [Collect<OrderRow>(nameof(OrderRow.Watchers), nameof(OrderRow.Code), Where = nameof(OrderRow.IsOpen))]
            public string[] Watching { get; init; } = [];

            [Collect<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.Tags))]
            public IReadOnlyList<int> Tags { get; init; } = [];

            [Max<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.Priority), Where = nameof(OrderRow.IsOpen))]
            public Priority? Highest { get; init; }

            [Min<OrderRow>(nameof(OrderRow.Watchers), nameof(OrderRow.Due))]
            public DateOnly? NextDue { get; init; }

            [Max<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.Total))]
            public decimal? Largest { get; init; }

            [Max<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.Code))]
            public string? LastCode { get; init; }

            [Max<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.Priority), Where = nameof(OrderRow.IsOpen), Within = nameof(Parent), WithinWhere = nameof(IsListed))]
            public Priority? HighestBelow { get; init; }

            [Min<OrderRow>(nameof(OrderRow.Watchers), nameof(OrderRow.Due), Within = nameof(Parent))]
            public DateOnly? NextDueBelow { get; init; }

            [Max<OrderRow>(nameof(OrderRow.Payer), nameof(OrderRow.Priority), On = nameof(Region), AndReference = nameof(OrderRow.Watchers), AndOn = nameof(Parent), Within = nameof(Parent))]
            public Priority? HighestInRegion { get; init; }

            public Guid Region { get; init; }

            public Guid? Parent { get; init; }

            public bool IsListed => Name.Length > 0;

            public static CustomerRow When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, "", 0);
        }

        public enum Priority { Low, Normal, Urgent }

        [Projection("teams")]
        public sealed partial record TeamRow(Guid Id, Guid Lead)
        {
            [Max<CustomerRow>(nameof(CustomerRow.Parent), nameof(CustomerRow.Highest))]
            public Priority? Highest { get; init; }

            [Collect<OrderRow>("Id", nameof(OrderRow.Watchers), On = nameof(Lead))]
            public Guid[] Watched { get; init; } = [];

            public static TeamRow When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, Guid.Empty);
        }

        [Projection("orders")]
        public sealed partial record OrderRow(Guid Id, Guid Customer, Guid? Payer, IReadOnlyList<Guid> Watchers, string? Code, int[] Tags, bool IsOpen,
            Priority Priority, DateOnly? Due, decimal Total)
        {
            public static OrderRow When(Order.Opened e, RecordedEvent r) => new(r.StreamId, Guid.Empty, null, [], null, [], true, Priority.Low, null, 0);
        }
        """;
}
