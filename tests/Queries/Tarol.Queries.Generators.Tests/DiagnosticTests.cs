namespace Tarol.Queries.Generators.Tests;

public sealed class DiagnosticTests
{
    private static string[] Diagnose(string body) => GeneratorTestHost.Diagnose(GeneratorTestHost.Usings + "namespace Shop;\n" + body).Ids();

    private static string Message(string body, string id)
        => GeneratorTestHost.Diagnose(GeneratorTestHost.Usings + "namespace Shop;\n" + body).Single(d => d.Id == id)
            .GetMessage(System.Globalization.CultureInfo.InvariantCulture);

    private const string Valid = """
        { public static Row When(Order.Opened e, RecordedEvent r) => new(r.StreamId); }
        """;

    [Fact]
    public void An_sql_projections_row_has_columns_and_no_When()
        => Diagnose("[Projection(\"rows\", Sql = true)] public sealed partial record Row(Guid Id, [Sort] int Count);").ShouldBeEmpty();

    [Fact]
    public void TQRY003_an_sql_projections_row_with_a_When()
        => Message("[Projection(\"rows\", Sql = true)] public sealed partial record Row(Guid Id)\n" + Valid, "TQRY003")
            .ShouldContain("an SQL projection (Sql = true) has no When methods: its ISqlProjection<Row> writes the rows");

    [Fact]
    public void TQRY001_Aggregate_on_a_row_projection()
        => Message("[Projection(\"rows\", Aggregate = typeof(Order))] public sealed partial record Row(Guid Id)\n" + Valid, "TQRY001")
            .ShouldContain("Aggregate names the read grant of an SQL projection's rows");

    [Fact]
    public void TQRY001_an_sql_projection_per_entity()
        => Message("[Projection(\"rows\", Sql = true, PerEntity = true)] public sealed partial record Row(Guid Id);", "TQRY001")
            .ShouldContain("cannot be PerEntity");

    [Fact]
    public void A_valid_projection_has_no_diagnostics()
        => Diagnose("[Projection(\"rows\")] public sealed partial record Row(Guid Id)\n" + Valid).ShouldBeEmpty();

    [Fact]
    public void TQRY001_not_partial()
        => Message("[Projection(\"rows\")] public sealed record Row(Guid Id)\n" + Valid, "TQRY001").ShouldContain("must be declared partial");

    [Fact]
    public void TQRY001_not_a_record()
        => Message("""
            [Projection("rows")] public sealed partial class Row
            { public Guid Id { get; init; } public static Row When(Order.Opened e) => new(); }
            """, "TQRY001").ShouldContain("partial record class");

    [Fact]
    public void TQRY001_a_containing_type_not_partial()
        => Message("public static class Outer { [Projection(\"rows\")] public sealed partial record Row(Guid Id)\n" + Valid + " }", "TQRY001")
            .ShouldContain("containing type 'Outer'");

    [Fact]
    public void TQRY001_generic()
        => Message("""
            [Projection("rows")] public sealed partial record Row<T>(Guid Id)
            { public static Row<T> When(Order.Opened e, RecordedEvent r) => new(r.StreamId); }
            """, "TQRY001").ShouldContain("generic");

    [Theory]
    [InlineData("Rows")]
    [InlineData("1rows")]
    [InlineData("rows_list")]
    [InlineData("")]
    [InlineData("a-very-long-projection-name-that-does-not-fit")]
    public void TQRY001_bad_name(string name)
        => Message($"[Projection(\"{name}\")] public sealed partial record Row(Guid Id)\n" + Valid, "TQRY001").ShouldContain("lowercase letters");

    [Fact]
    public void TQRY001_bad_version()
        => Message("[Projection(\"rows\", Version = 0)] public sealed partial record Row(Guid Id)\n" + Valid, "TQRY001").ShouldContain("Version 0");

    [Fact]
    public void TQRY002_no_creating_When()
        => Message("""
            [Projection("rows")] public sealed partial record Row(Guid Id)
            { public Row When(Order.WasClosed e) => this with { }; }
            """, "TQRY002").ShouldContain("no static When creates the row");

    [Fact]
    public void An_Empty_start_row_replaces_the_creating_When_and_a_wrong_one_is_reported()
    {
        // TN-54 (Tatalu FB-F01.2-2)
        Diagnose("""
            [Projection("rows")] public sealed partial record Row(Guid Id)
            {
                public static Row Empty(RecordedEvent r) => new(r.StreamId);
                public Row When(Order.WasClosed e) => this with { };
            }
            """).ShouldBeEmpty();
        Message("""
            [Projection("rows")] public sealed partial record Row(Guid Id)
            {
                public static Row Empty(Guid id) => new(id);
                public Row When(Order.WasClosed e) => this with { };
            }
            """, "TQRY003").ShouldContain("Empty(RecordedEvent r)");
    }

    [Fact]
    public void TQRY002_two_When_for_one_event()
        => Message("""
            [Projection("rows")] public sealed partial record Row(Guid Id)
            {
                public static Row When(Order.Opened e) => new(Guid.Empty);
                public static Row When(Order.Opened e, RecordedEvent r) => new(r.StreamId);
            }
            """, "TQRY002").ShouldContain("two static When methods for Opened");

    [Fact]
    public void A_static_and_an_instance_When_for_one_event_are_fine()
        => Diagnose("""
            [Projection("rows")] public sealed partial record Row(Guid Id, int Opens)
            {
                public static Row When(Order.Opened e, RecordedEvent r) => new(r.StreamId, 1);
                public Row When(Order.Opened e) => this with { Opens = Opens + 1 };
            }
            """).ShouldBeEmpty();

    [Fact]
    public void TQRY003_an_event_of_another_aggregate()
        => Message("""
            [Projection("rows")] public sealed partial record Row(Guid Id)
            {
                public static Row When(Order.Opened e, RecordedEvent r) => new(r.StreamId);
                public Row When(Customer.Registered e) => this with { };
            }
            """, "TQRY003").ShouldContain("one aggregate; this one is of Customer, the first of Order");

    [Fact]
    public void An_entity_event_belongs_to_its_root()
        => Diagnose("""
            [Projection("rows")] public sealed partial record Row(Guid Id, int Lines)
            {
                public static Row When(Order.Opened e, RecordedEvent r) => new(r.StreamId, 0);
                public Row When(Line.Added e) => this with { Lines = Lines + 1 };
            }
            """).ShouldBeEmpty();

    [Theory]
    [InlineData("public static Row When(string e) => new(Guid.Empty);", "not a concrete event")]
    [InlineData("public static Row When(Order.Opened e, int r) => new(Guid.Empty);", "second parameter must be RecordedEvent")]
    [InlineData("public static Row When(Order.Opened e, RecordedEvent r, int x) => new(Guid.Empty);", "(TEvent) or (TEvent, RecordedEvent)")]
    [InlineData("public static string When(Order.Opened e) => \"\";", "returns the row")]
    [InlineData("public static Row When<T>(Order.Opened e) => new(Guid.Empty);", "cannot be generic")]
    [InlineData("public static Row When(ref Order.Opened e) => new(Guid.Empty);", "(TEvent) or (TEvent, RecordedEvent)")]
    [InlineData("public static Row When(Tarol.Primitives.DomainEvent e) => new(Guid.Empty);", "not a concrete event")]
    public void TQRY003_a_When_of_the_wrong_shape(string when, string reason)
        => Message("[Projection(\"rows\")] public sealed partial record Row(Guid Id)\n{ public static Row When(Order.WasClosed e, RecordedEvent r) => new(r.StreamId); "
                   + when + " }", "TQRY003").ShouldContain(reason);

    [Theory]
    [InlineData("[Sort] int[] Tags", "takes set filters only")]
    [InlineData("[Sort] System.Collections.Generic.List<int> Tags", "has no column type")]
    [InlineData("[Sort] string? Note", "cannot be nullable")]
    [InlineData("[Sort] int? Count", "cannot be nullable")]
    [InlineData("[Sort] long Version", "reserved for the key")]
    public void TQRY004_a_sort_without_a_sortable_column(string member, string reason)
        => Message($"[Projection(\"rows\")] public sealed partial record Row(Guid Id, {member})\n" + """
            { public static Row When(Order.Opened e, RecordedEvent r) => new(r.StreamId, default!); }
            """, "TQRY004").ShouldContain(reason);

    [Fact]
    public void Members_without_a_column_stay_in_the_jsonb_without_a_diagnostic()
        => Diagnose("""
            [Projection("rows")] public sealed partial record Row(Guid Id, int[] Tags, long Version, System.Collections.Generic.List<string> Names)
            { public static Row When(Order.Opened e, RecordedEvent r) => new(r.StreamId, [], 0, []); }
            """).ShouldBeEmpty();

    // Tarol Atlas 03: [From<TFrom>] (TQRY007)
    private const string Referenced = """
        [Projection("customers")] public sealed partial record CustomerRow(Guid Id, string Name, int Visits, Guid Owner)
        { public static CustomerRow When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, "", 0, default); }
        [Projection("customer-entities", PerEntity = true)] public sealed partial record LineRow(Guid Id, string Name)
        { public static LineRow When(Line.Added e, RecordedEvent r) => new(r.Event.EntityId, ""); }
        [Projection("customer-sums", Sql = true)] public sealed partial record SumRow(Guid Id, string Name);

        """;

    private static string Copy(string member, string reference = "Guid Customer")
        => Referenced + "[Projection(\"rows\")] public sealed partial record Row(Guid Id, " + reference + ")\n{ " + member
           + "\n public static Row When(Order.Opened e, RecordedEvent r) => new(r.StreamId, default); }";

    [Fact]
    public void A_copy_has_no_diagnostics()
        => Diagnose(Copy("[From<CustomerRow>(nameof(Customer), nameof(CustomerRow.Name))] [Sort] public string CustomerName { get; init; } = \"\";")).ShouldBeEmpty();

    [Fact]
    public void A_copy_through_a_nullable_reference_has_no_diagnostics()
        => Diagnose(Copy("[From<CustomerRow>(nameof(Customer), nameof(CustomerRow.Visits))] public int Visits { get; init; }", "Guid? Customer")).ShouldBeEmpty();

    [Theory]
    [InlineData("[From<CustomerRow>(nameof(Customer), nameof(CustomerRow.Visits))] public string Visits { get; init; } = \"\";", "is int, the member string; the types must be the same")]
    [InlineData("[From<CustomerRow>(nameof(Customer), \"Missing\")] public string Name { get; init; } = \"\";", "'Missing' is no public member of CustomerRow")]
    [InlineData("[From<CustomerRow>(\"Owner\", nameof(CustomerRow.Name))] public string Name { get; init; } = \"\";", "'Owner' is no member of Row")]
    [InlineData("[From<CustomerRow>(nameof(Id), nameof(CustomerRow.Name))] public string Name { get; init; } = \"\";", "must be a Guid or Guid? column of Row")]
    [InlineData("[From<CustomerRow>(nameof(Customer), nameof(CustomerRow.Name))] public string Name { get; } = \"\";", "needs a public init or set accessor")]
    [InlineData("[From<CustomerRow>(nameof(Customer), nameof(CustomerRow.Name))] public string Name => \"\";", "needs a public init or set accessor")]
    [InlineData("[From<LineRow>(nameof(Customer), nameof(LineRow.Name))] public string Name { get; init; } = \"\";", "has a row per entity (PerEntity = true)")]
    [InlineData("[From<SumRow>(nameof(Customer), nameof(SumRow.Name))] public string Name { get; init; } = \"\";", "is an SQL projection's row (Sql = true)")]
    [InlineData("[From<Order>(nameof(Customer), \"Closed\")] public bool Closed { get; init; }", "Order is not a [Projection] row")]
    [InlineData("[From<Row>(nameof(Customer), nameof(Customer))] public Guid Other { get; init; }", "a row cannot copy from its own projection")]
    public void TQRY007_a_copy_the_store_cannot_keep(string member, string message)
        => Message(Copy(member), "TQRY007").ShouldContain(message);

    [Fact]
    public void TQRY007_a_reference_that_is_itself_a_copy()
        => Message(Copy("""
            [From<CustomerRow>(nameof(Customer), nameof(CustomerRow.Owner))] public Guid Copied { get; init; }
            [From<CustomerRow>(nameof(Copied), nameof(CustomerRow.Name))] public string Name { get; init; } = "";
            """), "TQRY007").ShouldContain("the reference 'Copied' is itself a copy");

    [Fact]
    public void TQRY007_a_reference_that_is_not_a_guid()
        => Message(Copy("[From<CustomerRow>(nameof(Customer), nameof(CustomerRow.Name))] public string Name { get; init; } = \"\";", "string Customer"), "TQRY007")
            .ShouldContain("the reference 'Customer' must be a Guid or Guid? column of Row");

    // Tarol Atlas 07: [Count<TFrom>] and [Collect<TFrom>] (TQRY008)
    private const string Referencing = """
        [Projection("orders")] public sealed partial record OrderRow(Guid Id, Guid Customer, Guid? Payer, Guid[] Watchers, string Code, string? Note, int[] Tags,
            bool IsOpen, bool? Maybe, int Lines)
        {
            [From<Row>(nameof(Customer), nameof(Row.Name))] public string CustomerName { get; init; } = "";
            [Count<LineRow>(nameof(LineRow.Order))] public int Counted { get; init; }
            public static OrderRow When(Order.Opened e, RecordedEvent r) => new(r.StreamId, default, null, [], "", null, [], true, null, 0);
        }
        [Projection("lines")] public sealed partial record LineRow(Guid Id, Guid Order)
        { public static LineRow When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, default); }
        [Projection("order-sums", Sql = true)] public sealed partial record OrderSumRow(Guid Id, Guid Customer);

        """;

    private static string Rollup(string member, string header = "[Projection(\"rows\")]")
        => Referencing + header + " public sealed partial record Row(Guid Id, string Name)\n{ " + member
           + "\n public static Row When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, \"\"); }";

    [Fact]
    public void Rollups_have_no_diagnostics()
        => Diagnose(Rollup("""
            [Count<OrderRow>(nameof(OrderRow.Customer), Where = nameof(OrderRow.IsOpen))] [Sort] public int Open { get; init; }
            [Count<OrderRow>(nameof(OrderRow.Payer))] public int Paid { get; init; }
            [Count<OrderRow>(nameof(OrderRow.Watchers))] public int Watched { get; init; }
            [Collect<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.Id))] public System.Collections.Generic.IReadOnlyList<Guid> Orders { get; init; } = [];
            [Collect<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.Note))] public string[] Notes { get; init; } = [];
            [Collect<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.Tags))] public int[] Tags { get; init; } = [];
            """)).ShouldBeEmpty();

    [Theory]
    // the referencing projection is unknown
    [InlineData("[Count<Order>(\"Closed\")] public int Orders { get; init; }", "Order is not a [Projection] row, so the referencing projection is unknown")]
    [InlineData("[Count<OrderSumRow>(nameof(OrderSumRow.Customer))] public int Orders { get; init; }", "OrderSumRow is an SQL projection's row (Sql = true)")]
    [InlineData("[Count<Row>(nameof(Row.Id))] public int Orders { get; init; }", "a row cannot roll up its own projection's rows")]
    // the reference member is not a reference column
    [InlineData("[Count<OrderRow>(nameof(OrderRow.Code))] public int Orders { get; init; }", "OrderRow.Code is no reference column")]
    [InlineData("[Count<OrderRow>(nameof(OrderRow.Id))] public int Orders { get; init; }", "OrderRow.Id is the referencing row's own id; it matches a column of Row named by On")]
    [InlineData("[Count<OrderRow>(\"Missing\")] public int Orders { get; init; }", "'Missing' is no public member of OrderRow")]
    // the filter member is not a bool column
    [InlineData("[Count<OrderRow>(nameof(OrderRow.Customer), Where = nameof(OrderRow.Code))] public int Orders { get; init; }", "the filter OrderRow.Code is no bool column")]
    [InlineData("[Count<OrderRow>(nameof(OrderRow.Customer), Where = nameof(OrderRow.Maybe))] public int Orders { get; init; }", "the filter OrderRow.Maybe is no bool column")]
    [InlineData("[Count<OrderRow>(nameof(OrderRow.Customer), Where = \"Missing\")] public int Orders { get; init; }", "the filter OrderRow.Missing is no bool column")]
    // a rollup type is not supported
    [InlineData("[Count<OrderRow>(nameof(OrderRow.Customer))] public long Orders { get; init; }", "the rollup type long is not supported: a count is an int member")]
    [InlineData("[Collect<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.Id))] public System.Collections.Generic.List<Guid> Orders { get; init; } = [];", "the rollup type System.Collections.Generic.List<System.Guid> is not supported")]
    [InlineData("[Collect<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.IsOpen))] public bool[] Open { get; init; } = [];", "the rollup type bool[] is not supported")]
    [InlineData("[Collect<OrderRow>(nameof(OrderRow.Customer), nameof(OrderRow.Code))] public Guid[] Codes { get; init; } = [];", "OrderRow.Code is string; a collection of System.Guid collects a column of System.Guid")]
    [InlineData("[Collect<OrderRow>(nameof(OrderRow.Customer), \"Missing\")] public Guid[] Codes { get; init; } = [];", "'Missing' is no public member of OrderRow")]
    // the member
    [InlineData("[Count<OrderRow>(nameof(OrderRow.Customer))] public int Orders { get; }", "needs a public init or set accessor")]
    [InlineData("[Count<OrderRow>(nameof(OrderRow.Customer))] [Count<OrderRow>(nameof(OrderRow.Payer))] public int Orders { get; init; }", "a member holds one rollup")]
    // chains: a rollup over a rollup is refused
    public void TQRY008_a_rollup_the_store_cannot_keep(string member, string message)
        => Message(Rollup(member), "TQRY008").ShouldContain(message);

    [Fact]
    public void TQRY008_a_rollup_on_an_sql_projection()
        => Message(Referencing + """
            [Projection("rows", Sql = true)] public sealed partial record Row(Guid Id, string Name)
            { [Count<OrderRow>(nameof(OrderRow.Customer))] public int Orders { get; init; } }
            """, "TQRY008").ShouldContain("an SQL projection (Sql = true) writes its rows itself");

    [Fact]
    public void TQRY008_a_member_that_is_a_copy_and_a_rollup()
        => Message(Rollup("""
            [From<OrderRow>(nameof(Name), nameof(OrderRow.Lines))] [Count<OrderRow>(nameof(OrderRow.Customer))] public int Orders { get; init; }
            """), "TQRY008").ShouldContain("the member is also a copy ([From])");

    [Fact]
    public void TQRY007_a_copy_of_a_rollup()
        => Message(Referencing + """
            [Projection("rows")] public sealed partial record Row(Guid Id, string Name, Guid Order)
            {
                [From<OrderRow>(nameof(Order), nameof(OrderRow.Counted))] public int Counted { get; init; }
                public static Row When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, "", default);
            }
            """, "TQRY007").ShouldContain("OrderRow.Counted is a rollup ([Count], [Collect], [Max], [Min]); it changes without an event of OrderRow, so a copy of it would go stale");

    // Tarol Atlas D-21: [Max<TFrom>] and [Min<TFrom>] (TQRY008)
    private const string Rated = """
        public enum Level { Low, Mid, High }
        public enum Shuffled { Low = 2, Mid = 1, High = 3 }
        [Projection("ratings")] public sealed partial record RatingRow(Guid Id, Guid Target, Level Level, Level? Maybe, Shuffled Shuffled, int Hours, decimal Cost,
            DateOnly Due, DateTimeOffset At, string Code, string? Note, double Score, TimeOnly Time, bool IsOpen, int[] Tags, Guid Other, short Small, long Big)
        {
            [Count<LineRow>(nameof(LineRow.Order))] public int Counted { get; init; }
            [From<Row>(nameof(Target), nameof(Row.Name))] public string TargetName { get; init; } = "";
            public bool Copied => TargetName.Length > 0;
            public static RatingRow When(Order.Opened e, RecordedEvent r) => new(r.StreamId, default, default, null, default, 0, 0, default, default, "", null, 0, default, true, [], default, 0, 0);
        }
        [Projection("lines")] public sealed partial record LineRow(Guid Id, Guid Order)
        { public static LineRow When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, default); }

        """;

    private static string Extreme(string member)
        => Rated + "[Projection(\"rows\")] public sealed partial record Row(Guid Id, string Name)\n{ " + member
           + "\n public static Row When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, \"\"); }";

    [Fact]
    public void Max_and_min_of_every_orderable_type_have_no_diagnostics()
        => Diagnose(Extreme("""
            [Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Level), Where = nameof(RatingRow.IsOpen))] public Level? Level { get; init; }
            [Min<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Maybe))] public Level? Lowest { get; init; }
            [Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Where = nameof(RatingRow.Copied))] public int? Hours { get; init; }
            [Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Small))] public short? Small { get; init; }
            [Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Big))] public long? Big { get; init; }
            [Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Cost))] public decimal? Cost { get; init; }
            [Min<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Due))] public DateOnly? Due { get; init; }
            [Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.At))] public DateTimeOffset? At { get; init; }
            [Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Code))] public string? Code { get; init; }
            [Min<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Note))] public string? Note { get; init; }
            """)).ShouldBeEmpty();

    [Theory]
    // the column is not orderable (Tarol-Language: tarol check refuses these before the generator sees them)
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Tags))] public int? Tags { get; init; }", "RatingRow.Tags is int[]; a max of int reads a scalar column of int or int?")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Tags))] public int[]? Tags { get; init; }", "the rollup type int[]? is not orderable")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.IsOpen))] public bool? Open { get; init; }", "the rollup type bool? is not orderable")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Other))] public Guid? Other { get; init; }", "the rollup type System.Guid? is not orderable")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Score))] public double? Score { get; init; }", "the rollup type double? is not orderable")]
    [InlineData("[Min<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Time))] public TimeOnly? Time { get; init; }", "the rollup type System.TimeOnly? is not orderable")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Id))] public Guid? Last { get; init; }", "the rollup type System.Guid? is not orderable")]
    // an enum whose numbers do not follow its declaration
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Shuffled))] public Shuffled? Shuffled { get; init; }", "the values of Shop.Shuffled do not rise in declaration order (Mid = 1)")]
    // never a default for none
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Level))] public Level Level { get; init; }", "the rollup type Shop.Level is not nullable; a max or min is Shop.Level?")]
    [InlineData("[Min<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours))] public int Hours { get; init; }", "the rollup type int is not nullable")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Code))] public string Code { get; init; } = \"\";", "the rollup type string is not nullable")]
    // the source column
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours))] public decimal? Hours { get; init; }", "RatingRow.Hours is int; a max of decimal reads a scalar column of decimal or decimal?")]
    [InlineData("[Min<RatingRow>(nameof(RatingRow.Target), \"Missing\")] public int? Hours { get; init; }", "'Missing' is no public member of RatingRow")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Where = nameof(RatingRow.Hours))] public int? Hours { get; init; }", "the filter RatingRow.Hours is no bool column")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Code), nameof(RatingRow.Hours))] public int? Hours { get; init; }", "RatingRow.Code is no reference column")]
    public void TQRY008_a_max_or_min_the_store_cannot_keep(string member, string message)
        => Message(Extreme(member), "TQRY008").ShouldContain(message);

    // Tarol Atlas suggestion 45: a max or min within a hierarchy of the row's own projection (TQRY008, §27)
    private static string Hierarchy(string member)
        => Rated + "[Projection(\"rows\")] public sealed partial record Row(Guid Id, string Name, Guid? Parent, Guid Owner, Guid Rating, bool IsActive, int Rank, Guid[] Parents)\n{ "
           + "[Count<LineRow>(nameof(LineRow.Order))] public int Lines { get; init; }\n"
           + "[From<RatingRow>(nameof(Rating), nameof(RatingRow.Other))] public Guid CopiedParent { get; init; }\n"
           + "[From<RatingRow>(nameof(Rating), nameof(RatingRow.IsOpen))] public bool RatingOpen { get; init; }\n"
           + "public bool Listed => Rank > 0;\n" + member
           + "\n public static Row When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, \"\", null, default, default, true, 0, []); }";

    [Fact]
    public void A_max_or_min_within_a_hierarchy_has_no_diagnostics()
        => Diagnose(Hierarchy("""
            [Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Level), Within = nameof(Parent), WithinWhere = nameof(IsActive))] public Level? Level { get; init; }
            [Min<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Due), Within = nameof(Owner), WithinWhere = nameof(Listed))] public DateOnly? Due { get; init; }
            [Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Within = nameof(Parent))] public int? Hours { get; init; }
            """)).ShouldBeEmpty();

    [Theory]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), WithinWhere = nameof(IsActive))] public int? Hours { get; init; }", "WithinWhere = IsActive needs Within")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Within = \"Missing\")] public int? Hours { get; init; }", "'Missing' is no public member of Row")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Within = nameof(Name))] public int? Hours { get; init; }", "Row.Name is no parent column")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Within = nameof(Parents))] public int? Hours { get; init; }", "Row.Parents is no parent column")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Within = nameof(Id))] public int? Hours { get; init; }", "Row.Id is no parent column")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Within = nameof(CopiedParent))] public int? Hours { get; init; }", "the hierarchy Row.CopiedParent is a rollup or a copy")]
    [InlineData("[Min<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Within = nameof(Lines))] public int? Hours { get; init; }", "the hierarchy Row.Lines is a rollup or a copy")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Within = nameof(Parent), WithinWhere = nameof(Rank))] public int? Hours { get; init; }", "WithinWhere = Rank is no bool column")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Within = nameof(Parent), WithinWhere = \"Missing\")] public int? Hours { get; init; }", "WithinWhere = Missing is no bool column")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), Within = nameof(Parent), WithinWhere = nameof(RatingOpen))] public int? Hours { get; init; }", "WithinWhere = RatingOpen is a rollup or a copy")]
    public void TQRY008_a_hierarchy_the_store_cannot_follow(string member, string message)
        => Message(Hierarchy(member), "TQRY008").ShouldContain(message);

    // Tarol Atlas 55 (§29): matched by the row's own columns, a second reference, the referencing row's own id, a rollup over a rollup
    [Fact]
    public void A_rollup_matched_by_the_rows_columns_or_over_a_rollup_has_no_diagnostics()
        => Diagnose(Hierarchy("""
            [Max<RatingRow>(nameof(RatingRow.Other), nameof(RatingRow.Hours), On = nameof(Owner), AndReference = nameof(RatingRow.Target), AndOn = nameof(Rating), Within = nameof(Parent))] public int? Hours { get; init; }
            [Count<RatingRow>(nameof(RatingRow.Target), On = nameof(Parent))] public int Under { get; init; }
            [Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Counted))] public int? Counted { get; init; }
            [Collect<RatingRow>("Id", nameof(RatingRow.Other), On = nameof(Rating), Where = nameof(RatingRow.IsOpen))] public Guid[] Others { get; init; } = [];
            """)).ShouldBeEmpty();

    [Theory]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), On = nameof(Name))] public int? Hours { get; init; }", "On = Name is no id column")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), On = nameof(Parents))] public int? Hours { get; init; }", "On = Parents is no id column")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), On = \"Missing\")] public int? Hours { get; init; }", "On = Missing is no public member of Row")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), On = nameof(CopiedParent))] public int? Hours { get; init; }", "On = CopiedParent is a rollup or a copy")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), AndReference = nameof(RatingRow.Other))] public int? Hours { get; init; }", "AndReference = Other needs AndOn")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), AndOn = nameof(Rating))] public int? Hours { get; init; }", "AndOn = Rating needs AndReference")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), AndReference = nameof(RatingRow.Code), AndOn = nameof(Rating))] public int? Hours { get; init; }", "AndReference = Code is no reference column of RatingRow")]
    [InlineData("[Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours), AndReference = nameof(RatingRow.Other), AndOn = nameof(Lines))] public int? Hours { get; init; }", "AndOn = Lines is a rollup or a copy")]
    [InlineData("[Count<RatingRow>(\"Id\")] public int Self { get; init; }", "RatingRow.Id is the referencing row's own id; it matches a column of Row named by On")]
    public void TQRY008_a_match_the_store_cannot_keep(string member, string message)
        => Message(Hierarchy(member), "TQRY008").ShouldContain(message);

    [Fact]
    public void TQRY007_a_copy_of_a_max()
        => Message(Rated + """
            [Projection("rows")] public sealed partial record Row(Guid Id, string Name, Guid Rating)
            {
                [Max<RatingRow>(nameof(RatingRow.Target), nameof(RatingRow.Hours))] public int? Hours { get; init; }
                public static Row When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, "", default);
            }
            [Projection("copies")] public sealed partial record CopyRow(Guid Id, Guid Room)
            {
                [From<Row>(nameof(Room), nameof(Row.Hours))] public int? Hours { get; init; }
                public static CopyRow When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, default);
            }
            """, "TQRY007").ShouldContain("Row.Hours is a rollup ([Count], [Collect], [Max], [Min])");
}
