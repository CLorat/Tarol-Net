namespace Tarol.Changes.Generators.Tests;

public sealed class DiagnosticTests
{
    private static string[] Diagnose(string body) => GeneratorTestHost.Diagnose(GeneratorTestHost.Usings + "namespace Shop;\n" + body).Ids();

    private static string Message(string body, string id)
        => GeneratorTestHost.Diagnose(GeneratorTestHost.Usings + "namespace Shop;\n" + body).Single(d => d.Id == id).GetMessage(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void TCHG001_no_id_member()
        => Diagnose("""
            public sealed partial record Close(string Number) : IChange<Order>
            { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            """).ShouldContain("TCHG001");

    [Fact]
    public void TCHG001_two_id_members_names_the_ways_out()
        => Message("""
            public sealed partial record Close(Id<Order> A, Id<Order> B) : IChange<Order>
            { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            """, "TCHG001").ShouldContain("found 2; implement 'Id<Order> IChange<Order>.Target' yourself, or make it an ILoads<Order>");

    [Fact]
    public void An_explicit_target_or_ILoads_needs_no_id_member()
        => Diagnose("""
            public sealed partial record CloseExplicit(Id<Order> A, Id<Order> B) : IChange<Order>
            { Id<Order> IChange<Order>.Target => B; public Result Execute(Order o, ChangeContext c) => o.Close(); }
            public sealed record CloseLoaded(string Number) : ILoads<Order>
            {
                public ValueTask<Result<Order>> Load(IAggregateReader r, ChangeContext c, CancellationToken ct) => ValueTask.FromResult<Result<Order>>(Error.NotFound("x"));
                public Result Execute(Order o, ChangeContext c) => o.Close();
            }
            """).ShouldBeEmpty();

    [Fact]
    public void TCHG002_not_partial()
        => Message("""
            public sealed record Close(Id<Order> Order) : IChange<Order>
            { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            """, "TCHG002").ShouldBe("'Close' must be declared partial so that IChange<Order>.Target can be generated");

    [Fact]
    public void TCHG002_containing_type_not_partial()
        => Message("""
            public static class Admin
            {
                public sealed partial record Close(Id<Order> Order) : IChange<Order>
                { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            }
            """, "TCHG002").ShouldStartWith("'Admin' must be declared partial");

    [Fact]
    public void A_member_named_Target_implements_the_interface_itself()
        => Diagnose("""
            public sealed record Close(Id<Order> Target) : IChange<Order>
            { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            """).ShouldBeEmpty();

    [Fact]
    public void A_creation_without_reads_needs_no_partial()
        => Diagnose("""
            public sealed record Open : ICreation<Order> { public Result<Order> Execute(ChangeContext c) => Order.Open(); }
            """).ShouldBeEmpty();

    [Fact]
    public void TCHG003_generic_change()
        => Diagnose("""
            public sealed partial record Close<T>(Id<Order> Order) : IChange<Order>
            { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            """).ShouldContain("TCHG003");

    [Fact]
    public void TCHG003_change_and_creation_at_once()
        => Message("""
            public sealed partial record Both(Id<Order> Order) : IChange<Order>, ICreation<Order>
            {
                public Result Execute(Order o, ChangeContext c) => o.Close();
                public Result<Order> Execute(ChangeContext c) => Order.Open();
            }
            """, "TCHG003").ShouldContain("more than one of IChange<T> and ICreation<T>");

    [Fact]
    public void TCHG004_read_on_something_that_is_not_an_aggregate_id()
        => Message("""
            public sealed partial record Close(Id<Order> Order, [Read] string Customer) : IChange<Order>
            { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            """, "TCHG004").ShouldBe("[Read] on 'Customer' of 'Close': it is not an Id<X> or an Option<Id<X>> of an aggregate");

    [Fact]
    public void TCHG004_read_of_the_own_target_only_when_no_other_member_is_the_target()
    {
        // TN-40 (Tatalu FB-F02.1-7): a read of another Order next to the target is fine
        GeneratorTestHost.Diagnose("""
            public sealed partial record Close(Id<Order> Order, [Read] Id<Order> Other) : IChange<Order>
            { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            """).Ids().ShouldNotContain("TCHG004");
        Message("""
            public sealed partial record Close([Read] Id<Order> Other) : IChange<Order>
            { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            """, "TCHG004").ShouldContain("is the change's own target");
    }

    [Theory]
    [InlineData("[Reads<Customer>]", "Customer is not [PerTenant]")]
    [InlineData("[Reads<Customer>(SameIdAs = \"Missing\")]", "'Missing' is not a member of Close")]
    [InlineData("[Reads<Customer>(SameIdAs = nameof(Count))]", "'Count' is neither an Id<X> nor a Guid")]
    [InlineData("[Reads<Order>(SameIdAs = nameof(Order))]", "Order is the change's own target")]
    public void TCHG013_reads_that_cannot_be_loaded(string attribute, string reason)
        => Message($$"""
            {{attribute}}
            public sealed partial record Close(Id<Order> Order, int Count) : IChange<Order>
            { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            """, "TCHG013").ShouldContain(reason);

    [Fact]
    public void TCHG013_a_hand_written_IHasReads_next_to_generated_reads()
        => Message("""
            [Reads<Customer>(SameIdAs = nameof(Order))]
            public sealed partial record Close(Id<Order> Order) : IChange<Order>
            {
                public Result Execute(Order o, ChangeContext c) => o.Close();
                ValueTask<Result<Reads>> IHasReads.LoadReads(IAggregateReader reader, Tarol.Kernel.OperationContext context, CancellationToken cancellationToken)
                    => throw new System.NotSupportedException();
            }
            """, "TCHG013").ShouldContain("implements IHasReads by hand");

    [Fact]
    public void TCHG004_read_of_a_type_that_is_no_aggregate()
        => Message("""
            public sealed class Note;
            public sealed partial record Close(Id<Order> Order, [Read] Id<Note> Note) : IChange<Order>
            { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            """, "TCHG004").ShouldContain("Note is not an aggregate root");

    [Fact]
    public void TCHG005_rules_that_would_not_run()
        => Message("""
            public readonly partial record struct Quantity([Range(1, 10)] int Value);
            public sealed partial record Close(Id<Order> Order, Quantity Quantity) : IChange<Order>
            { public Result Execute(Order o, ChangeContext c) => o.Close(); }
            """, "TCHG005").ShouldBe("'Close' has members with validation rules (Quantity) but does not implement IValidatable, so the pipeline cannot check them before the load");

    [Fact]
    public void An_IValidatable_change_with_rules_is_fine()
        => Diagnose("""
            public readonly partial record struct Quantity([Range(1, 10)] int Value);
            public sealed partial record Close(Id<Order> Order, Quantity Quantity) : IChange<Order>, IValidatable
            {
                public void Validate(ref ValidationErrors errors) { }
                public Result Execute(Order o, ChangeContext c) => o.Close();
            }
            """).ShouldBeEmpty();

    [Fact]
    public void A_type_named_like_the_interface_is_ignored()
        => Diagnose("""
            public interface IChange<T>;
            public sealed record NotAChange : IChange<int>;
            """).ShouldBeEmpty();

    // ── reactions ──────────────────────────────────────────────────────────────────────────────────────────────────

    private const string ReactionBody = "public Result Execute(Order o, ChangeContext c) => o.Close();";

    [Theory]
    [InlineData("public CloseOn From(Customer.Registered e) => new(Id<Order>.Empty);", "the factory must be static")]
    [InlineData("public static string From(Customer.Registered e) => \"\";", "the factory must return CloseOn, CloseOn? (nothing to do), IEnumerable<CloseOn> (one run per element) or, with a reader, IAsyncEnumerable<CloseOn>")]
    [InlineData("public static System.Collections.Generic.List<int> From(Customer.Registered e) => [];", "the factory must return CloseOn, CloseOn? (nothing to do), IEnumerable<CloseOn> (one run per element) or, with a reader, IAsyncEnumerable<CloseOn>")]
    [InlineData("public static CloseOn From(Order.Opened e) => new(Id<Order>.Empty);", "the parameters must be (Registered) or (Registered, RecordedEvent), and a reader last when the factory reads")]
    [InlineData("public static CloseOn From(Customer.Registered e, string s) => new(Id<Order>.Empty);", "the second parameter must be Tarol.Primitives.RecordedEvent, not string")]
    // Tatalu FB-F15.1-1: without 'using Tarol.Primitives;' the message read "must be RecordedEvent, not RecordedEvent"
    [InlineData("public static CloseOn From(Customer.Registered e, Unknown.RecordedEvent r) => new(Id<Order>.Empty);", "the type 'Unknown.RecordedEvent' of the second parameter is not found (missing 'using Tarol.Primitives;'?)")]
    [InlineData("public static CloseOn From() => new(Id<Order>.Empty);", "the parameters must be (Registered) or (Registered, RecordedEvent), and a reader last when the factory reads")]
    [InlineData("private static CloseOn From(Customer.Registered e) => new(Id<Order>.Empty);", "the factory (or a type containing it) is private; generated code must call it")]
    // N-8: a reading factory
    [InlineData("public static System.Collections.Generic.IEnumerable<CloseOn> From(Customer.Registered e, Rows rows) => [];", "a factory that reads (Rows) must return IAsyncEnumerable<CloseOn> (one run per row it reads)")]
    [InlineData("public static System.Collections.Generic.IAsyncEnumerable<CloseOn> From(Customer.Registered e) => null!;", "a factory that returns IAsyncEnumerable<CloseOn> reads: take a reader (an IReactionReader<T> such as Tarol.Queries.QueryRows) as the last parameter")]
    [InlineData("public static System.Collections.Generic.IAsyncEnumerable<CloseOn> From(Customer.Registered e, Rows rows, RecordedEvent r) => null!;", "a factory that returns IAsyncEnumerable<CloseOn> reads: take a reader (an IReactionReader<T> such as Tarol.Queries.QueryRows) as the last parameter")]
    [InlineData("public static System.Collections.Generic.IAsyncEnumerable<CloseOn> From(Customer.Registered e, string s, Rows rows) => null!;", "the second parameter must be Tarol.Primitives.RecordedEvent, not string")]
    public void TCHG006_factory_shape(string factory, string why)
        => Message($$"""
            public sealed partial record CloseOn(Id<Order> Order) : IChange<Order>
            {
                [OnEvent<Customer.Registered>]
                {{factory}}
                {{ReactionBody}}
            }
            {{Rows}}
            """, "TCHG006").ShouldBe("[OnEvent<Registered>] on 'CloseOn.From': " + why);

    private const string Rows = "public sealed class Rows : IReactionReader<Rows> { public static Rows Create(System.IServiceProvider s, PositionedEvent p) => new(); }";

    [Fact]
    public void TCHG006_a_creation_cannot_read()
        => Message($$"""
            public sealed partial record OpenFor : ICreation<Order>
            {
                [OnEvent<Customer.Registered>]
                public static System.Collections.Generic.IAsyncEnumerable<OpenFor> From(Customer.Registered e, Rows rows) => null!;
                public Result<Order> Execute(ChangeContext context) => Order.Open();
            }
            {{Rows}}
            """, "TCHG006").ShouldEndWith("OpenFor is a creation: a factory that reads cannot create (an element is keyed by its target, and a creation has none); return changes of existing aggregates");

    [Fact]
    public void TCHG006_not_on_a_change()
        => Message("""
            public static class Helpers
            {
                [OnEvent<Customer.Registered>]
                public static int From(Customer.Registered e) => 1;
            }
            """, "TCHG006").ShouldBe("[OnEvent<Registered>] on 'Helpers.From': Helpers is not a change (IChange<T>, ICreation<T> or ILoads<T>)");

    [Fact]
    public void TCHG006_empty_name()
        => Message($$"""
            public sealed partial record CloseOn(Id<Order> Order) : IChange<Order>
            {
                [OnEvent<Customer.Registered>(Name = " ")]
                public static CloseOn From(Customer.Registered e) => new(Id<Order>.Empty);
                {{ReactionBody}}
            }
            """, "TCHG006").ShouldEndWith("Name is empty");

    [Fact]
    public void TCHG007_two_changes_with_one_name()
        => Message($$"""
            public sealed partial record CloseA(Id<Order> Order) : IChange<Order>
            {
                [OnEvent<Customer.Registered>(Name = "Close")]
                public static CloseA From(Customer.Registered e) => new(Id<Order>.Empty);
                {{ReactionBody}}
            }
            public sealed partial record CloseB(Id<Order> Order) : IChange<Order>
            {
                [OnEvent<Order.Opened>(Name = "Close")]
                public static CloseB From(Order.Opened e) => new(Id<Order>.Empty);
                {{ReactionBody}}
            }
            """, "TCHG007").ShouldBe("The reaction 'Close' is declared more than once (CloseA on Registered, CloseB on Opened); reaction names are stored in outbox rows and idempotency keys and must be unique");

    [Fact]
    public void TCHG012_a_reaction_name_of_two_assemblies_is_reported_where_both_are_referenced()
    {
        // Tatalu FB-INT3-1: Planung and Kommunikation each had a reaction NotifyReminder; ReactionSet.Combine refused at start
        static string Context(string ns, string reaction, string? job = null) => $$"""
            {{GeneratorTestHost.Usings}}
            namespace {{ns}};
            public sealed partial record {{reaction}}(Id<Order> Order) : IChange<Order>
            {
                [OnEvent<Customer.Registered>]
                public static {{reaction}} From(Customer.Registered e) => new(Id<Order>.Empty);
                public Result Execute(Order o, ChangeContext c) => o.Close();
            }
            """;

        var both = GeneratorTestHost.DiagnoseHost("namespace Shop.Host; public static class Program;",
            ("Shop.Planung", Context("Shop.Planung", "NotifyReminder")), ("Shop.Kommunikation", Context("Shop.Kommunikation", "NotifyReminder")),
            ("Shop.Eltern", Context("Shop.Eltern", "NotifyParent")));

        both.Select(d => (d.Id, d.Severity, d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))).ShouldBe([("TCHG012", Microsoft.CodeAnalysis.DiagnosticSeverity.Error,
            "The reaction 'NotifyReminder' is declared in 'Shop.Kommunikation', 'Shop.Planung'; names are stored in outbox and job rows, so ReactionSet.Combine/JobSet.Combine refuse to start. Give one of them a unique Name ([OnEvent<T>(Name = …)] or [Scheduled(Name = …)]) before it is deployed.")]);
        GeneratorTestHost.DiagnoseHost("namespace Shop.Host; public static class Program;",
            ("Shop.Planung", Context("Shop.Planung", "NotifyReminder")), ("Shop.Kommunikation", Context("Shop.Kommunikation", "NotifyMessageReminder")))
            .ShouldBeEmpty();
    }

    [Fact]
    public void TCHG007_one_change_two_factories_for_one_event()
        => Diagnose($$"""
            public sealed partial record CloseOn(Id<Order> Order) : IChange<Order>
            {
                [OnEvent<Customer.Registered>]
                public static CloseOn From(Customer.Registered e) => new(Id<Order>.Empty);
                [OnEvent<Customer.Registered>]
                public static CloseOn Other(Customer.Registered e) => new(Id<Order>.Empty);
                {{ReactionBody}}
            }
            """).ShouldContain("TCHG007");

    [Fact]
    public void One_change_may_react_to_two_events_under_one_name()
        => Diagnose($$"""
            public sealed partial record CloseOn(Id<Order> Order) : IChange<Order>
            {
                [OnEvent<Customer.Registered>]
                public static CloseOn From(Customer.Registered e) => new(Id<Order>.Empty);
                [OnEvent<Order.Opened>]
                public static CloseOn From(Order.Opened e) => new(Id<Order>.Empty);
                {{ReactionBody}}
            }
            """).ShouldBeEmpty();

    [Theory]
    [InlineData("Note", "Registered has no DateTimeOffset property 'Note'")]
    [InlineData("Missing", "Registered has no DateTimeOffset property 'Missing'")]
    public void TCHG008_due_at(string member, string why)
        => Message($$"""
            public sealed partial record CloseOn(Id<Order> Order) : IChange<Order>
            {
                [OnEvent<Customer.Registered>(DueAt = "{{member}}")]
                public static CloseOn From(Customer.Registered e) => new(Id<Order>.Empty);
                {{ReactionBody}}
            }
            """, "TCHG008").ShouldBe($"[OnEvent<Registered>(DueAt = \"{member}\")] on 'CloseOn.From': " + why);

    [Fact]
    public void TCHG008_a_string_member_is_not_a_due_time()
        => Message($$"""
            public sealed partial record CloseOn(Id<Order> Order) : IChange<Order>
            {
                [OnEvent<Customer.ReminderSet>(DueAt = nameof(Customer.ReminderSet.Note))]
                public static CloseOn From(Customer.ReminderSet e) => new(Id<Order>.Empty);
                {{ReactionBody}}
            }
            """, "TCHG008").ShouldContain("ReminderSet has no DateTimeOffset property 'Note'");

    private const string JobBody = "public Result Execute(Order o, ChangeContext c) => o.Close();";

    [Theory]
    [InlineData("public CloseAt From(JobOccurrence o) => new(Id<Order>.Empty);", "the factory must be static")]
    [InlineData("public static Order From(JobOccurrence o) => null!;", "the factory must return CloseAt")]
    [InlineData("public static CloseAt From() => new(Id<Order>.Empty);", "the factory takes one JobOccurrence")]
    [InlineData("public static CloseAt From(DateTimeOffset at) => new(Id<Order>.Empty);", "the factory takes one JobOccurrence")]
    [InlineData("public static CloseAt From(JobOccurrence o, int x) => new(Id<Order>.Empty);", "the factory takes one JobOccurrence")]
    [InlineData("private static CloseAt From(JobOccurrence o) => new(Id<Order>.Empty);", "the factory (or a type containing it) is private; generated code must call it")]
    [InlineData("public static CloseAt From<T>(JobOccurrence o) => new(Id<Order>.Empty);", "the factory cannot be generic")]
    public void TCHG009_factory_shape(string factory, string why)
        => Message($$"""
            public sealed partial record CloseAt(Id<Order> Order) : IChange<Order>
            {
                [Scheduled("0 2 * * *")]
                {{factory}}
                {{JobBody}}
            }
            """, "TCHG009").ShouldBe("[Scheduled] on 'CloseAt.From': " + why);

    [Fact]
    public void TCHG009_not_on_a_change()
        => Message("""
            public static class Helpers
            {
                [Scheduled("0 2 * * *")]
                public static int From(JobOccurrence o) => 1;
            }
            """, "TCHG009").ShouldBe("[Scheduled] on 'Helpers.From': Helpers is not a change (IChange<T>, ICreation<T> or ILoads<T>)");

    [Theory]
    [InlineData("Name = \" \"", "Name is empty")]
    [InlineData("TimeZone = \"\"", "TimeZone is empty (leave it out for UTC)")]
    [InlineData("Missed = (Missed)7", "Missed is not a Missed value")]
    public void TCHG009_attribute_values(string argument, string why)
        => Message($$"""
            public sealed partial record CloseAt(Id<Order> Order) : IChange<Order>
            {
                [Scheduled("0 2 * * *", {{argument}})]
                public static CloseAt From(JobOccurrence o) => new(Id<Order>.Empty);
                {{JobBody}}
            }
            """, "TCHG009").ShouldEndWith(why);

    [Theory]
    [InlineData("0 2 * *", "a schedule has 5 fields (minute hour day-of-month month day-of-week), found 4")]
    [InlineData("0 0 2 * * *", "a schedule has 5 fields (minute hour day-of-month month day-of-week), found 6 (seconds are not supported)")]
    [InlineData("60 2 * * *", "minute: '60' is outside 0–59")]
    [InlineData("0 24 * * *", "hour: '24' is outside 0–23")]
    [InlineData("0 2 0 * *", "day-of-month: '0' is outside 1–31")]
    [InlineData("0 2 L * *", "day-of-month: 'L' is not supported (no L W # ?)")]
    [InlineData("0 2 15W * *", "day-of-month: '15W' is not supported (no L W # ?)")]
    [InlineData("0 2 ? * MON", "day-of-month: '#' and '?' are not supported")]
    [InlineData("0 2 * * MON#2", "day-of-week: '#' and '?' are not supported")]
    [InlineData("0 2 * FOO *", "month: 'FOO' is not a name (JAN FEB MAR APR MAY JUN JUL AUG SEP OCT NOV DEC)")]
    [InlineData("0 2 * * 8", "day-of-week: '8' is outside 0–7")]
    [InlineData("*/0 * * * *", "minute: the step in '*/0' must be 1–60")]
    [InlineData("0 5-2 * * *", "hour: the range '5-2' runs backwards")]
    [InlineData("0 2,,3 * * *", "hour: an empty list item in '2,,3'")]
    [InlineData("x 2 * * *", "minute: 'x' is not a number")]
    [InlineData("", "the expression is empty")]
    public void TCHG010_invalid_cron(string cron, string why)
        => Message($$"""
            public sealed partial record CloseAt(Id<Order> Order) : IChange<Order>
            {
                [Scheduled("{{cron}}")]
                public static CloseAt From(JobOccurrence o) => new(Id<Order>.Empty);
                {{JobBody}}
            }
            """, "TCHG010").ShouldBe($"[Scheduled(\"{cron}\")] on 'CloseAt.From': {why}");

    [Theory]
    [InlineData("0 2 * * *")]
    [InlineData("*/15 9-17 * * MON-FRI")]
    [InlineData("5/15 * 1,15 jan-mar 7")]
    [InlineData("0 0 13 * 5")]
    [InlineData("0\t2  * * sun")]
    public void Valid_cron_has_no_diagnostic(string cron)
        => Diagnose($$"""
            public sealed partial record CloseAt(Id<Order> Order) : IChange<Order>
            {
                [Scheduled("{{cron}}")]
                public static CloseAt From(JobOccurrence o) => new(Id<Order>.Empty);
                {{JobBody}}
            }
            """).ShouldBeEmpty();

    [Fact]
    public void TCHG011_two_changes_with_one_job_name()
        => Message($$"""
            public sealed partial record CloseA(Id<Order> Order) : IChange<Order>
            {
                [Scheduled("0 2 * * *", Name = "Close")]
                public static CloseA From(JobOccurrence o) => new(Id<Order>.Empty);
                {{JobBody}}
            }
            public sealed partial record CloseB(Id<Order> Order) : IChange<Order>
            {
                [Scheduled("0 3 * * *", Name = "Close")]
                public static CloseB From(JobOccurrence o) => new(Id<Order>.Empty);
                {{JobBody}}
            }
            """, "TCHG011").ShouldBe("The job 'Close' is declared more than once (CloseA, CloseB); job names are stored in job rows and idempotency keys and must be unique");
}
