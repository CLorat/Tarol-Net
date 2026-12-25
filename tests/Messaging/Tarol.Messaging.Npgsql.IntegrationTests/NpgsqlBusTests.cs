using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Messaging.Contract;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.Sagas;
using Tarol.StronglyTypedId;

namespace Tarol.Messaging.Npgsql.IntegrationTests;

/// <summary>The bus's own rows: who may publish under a prefix (docs/migration/messaging.md §3.2), leases, order, dead letters, retention, hosting.</summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlBusTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Message Raw(string contract, string? data = null, Guid? id = null) => new()
    {
        Id = id ?? Guid.CreateVersion7(),
        Source = Message.SystemOf(contract),
        Type = contract,
        Version = 1,
        Time = TimeProvider.System.GetUtcNow(),
        Correlation = Id<ICorrelation>.New(),
        Data = System.Text.Encoding.UTF8.GetBytes(data ?? "{}"),
    };

    private NpgsqlBus Bus(string schema, NpgsqlBusOptions? options = null)
        => new(postgres.DataSource, TimeProvider.System, (options ?? new NpgsqlBusOptions()) with { Schema = schema, PollInterval = TimeSpan.FromMilliseconds(20) });

    private static async Task<List<Incoming>> Collect(NpgsqlBus bus, Subscription subscription, int count, Func<Incoming, Task<Handled>>? answer = null)
    {
        var seen = new ConcurrentQueue<Incoming>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var consume = bus.Consume(subscription, async (incoming, ct) =>
        {
            seen.Enqueue(incoming);
            var handled = answer is null ? new Handled(Ack.Ack) : await answer(incoming);
            if (seen.Count >= count)
                await stop.CancelAsync();
            return handled;
        }, stop.Token);
        await consume;
        return [.. seen];
    }

    [Fact]
    public async Task Row_level_security_refuses_a_foreign_prefix_and_without_it_the_stamped_role_is_buried()
    {
        var secured = Postgres.NewSchema();
        var open = Postgres.NewSchema();
        var owner = Bus(secured);
        await owner.EnsureSchema(Ct);
        await Bus(open).EnsureSchema(Ct);
        await owner.Prepare([], [new Subscription("artflow.RecordPayment", ["billing.invoice-paid"])], Ct);
        await postgres.Execute("""
            SELECT pg_advisory_lock(hashtext('tarol.test.roles'));
            DO $$ BEGIN
              IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'artflow') THEN CREATE ROLE artflow LOGIN PASSWORD 'artflow'; END IF;
              IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'billing') THEN CREATE ROLE billing LOGIN PASSWORD 'billing'; END IF;
            END $$;
            SELECT pg_advisory_unlock(hashtext('tarol.test.roles'));
            """);
        await postgres.Execute(NpgsqlBusSchema.RowLevelSecurityScript(secured) + NpgsqlBusSchema.GrantScript("artflow", secured) + NpgsqlBusSchema.GrantScript("billing", secured)
            + NpgsqlBusSchema.GrantScript("artflow", open) + NpgsqlBusSchema.GrantScript("billing", open));
        var roles = new Dictionary<string, string> { ["artflow"] = "artflow", ["billing"] = "billing" };
        await using var billingDb = new NpgsqlSlimDataSourceBuilder(new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Username = "billing", Password = "billing" }.ConnectionString).Build();
        var billing = new NpgsqlBus(billingDb, TimeProvider.System, new NpgsqlBusOptions { Schema = secured, EnsureSchema = false, Roles = roles });

        var refused = await Should.ThrowAsync<PostgresException>(() => billing.Publish(Raw("artflow.auction-settled"), Ct));
        refused.SqlState.ShouldBe("42501");                                                          // row-level security
        await billing.Publish(Raw("billing.invoice-paid"), Ct);                                       // its own prefix
        var own = (await Collect(new NpgsqlBus(postgres.DataSource, TimeProvider.System, new NpgsqlBusOptions { Schema = secured, Roles = roles }),
            new Subscription("artflow.RecordPayment", ["billing.invoice-paid"]), 1)).Single();
        own.AuthenticatedAs.ShouldBe("billing");

        // without the policy the database still stamps the role: the consumer sees billing, not artflow, and buries it
        await using var harness = await new ContractHarness(new NpgsqlBus(postgres.DataSource, TimeProvider.System, new NpgsqlBusOptions { Schema = open, Roles = roles }),
            GeneratedConsumers.Set, "billing", new DeliveryPolicy { MaxAttempts = 2 }).Start();
        var forged = TransportContractMessages.Settled();
        await new NpgsqlBus(billingDb, TimeProvider.System, new NpgsqlBusOptions { Schema = open, EnsureSchema = false }).Publish(forged, Ct);
        await harness.Until(() => harness.DeadLetters.List(10, Ct).Result.Count == 2, "two dead letters");
        (await harness.DeadLetters.List(10, Ct)).ShouldAllBe(d => d.Reason == "Messaging.SourceMismatch: contract artflow.auction-settled, ce-source artflow, authenticated billing");
        harness.Seen.ShouldAllBe(s => s.Incoming.AuthenticatedAs == "billing");
        // a role the map does not know is never a source
        await billing.Publish(Raw("billing.invoice-paid"), Ct);
        (await Collect(new NpgsqlBus(postgres.DataSource, TimeProvider.System, new NpgsqlBusOptions { Schema = secured, Roles = new Dictionary<string, string>() }),
            new Subscription("artflow.RecordPayment", ["billing.invoice-paid"]), 1, static _ => Task.FromResult(new Handled(Ack.Retry))))
            .Single().AuthenticatedAs.ShouldBe("role:billing");
    }

    /// <summary>The scripts of 0.8.0-beta.5 and earlier: the publisher only a default, and nothing on deliveries and subscriptions.</summary>
    private static string Beta4(string s, params string[] roles) => $"""
        ALTER TABLE {s}.messages ENABLE ROW LEVEL SECURITY;
        CREATE POLICY publish_own_prefix ON {s}.messages FOR INSERT WITH CHECK (split_part(type, '.', 1) = session_user);
        CREATE POLICY read_all ON {s}.messages FOR SELECT USING (true);
        """ + string.Concat(roles.Select(r => $"""
        GRANT USAGE ON SCHEMA {s} TO {r};
        GRANT SELECT, INSERT ON {s}.messages, {s}.subscriptions TO {r};
        GRANT SELECT, INSERT, UPDATE, DELETE ON {s}.deliveries TO {r};
        GRANT SELECT ON {s}.schema_version TO {r};
        """));

    private async Task<NpgsqlDataSource> Role(string name)
    {
        await postgres.Execute($"""
            SELECT pg_advisory_lock(hashtext('tarol.test.roles'));
            DO $$ BEGIN
              IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{name}') THEN CREATE ROLE {name} LOGIN PASSWORD '{name}'; END IF;
            END $$;
            SELECT pg_advisory_unlock(hashtext('tarol.test.roles'));
            """);
        return new NpgsqlSlimDataSourceBuilder(new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Username = name, Password = name }.ConnectionString).Build();
    }

    private static async Task<int> As(NpgsqlDataSource role, string sql)
    {
        await using var command = role.CreateCommand(sql);
        return await command.ExecuteNonQueryAsync(Ct);
    }

    private static string Forge(string schema, string columns, string values)
        => $"INSERT INTO {schema}.messages (id, type, version, headers, data, published_at, {columns}) VALUES (gen_random_uuid(), 'evil.x', 1, jsonb_build_object(), '', now(), {values})";

    [Theory]
    [InlineData(true)]                                                                          // the scripts of an earlier version ran before
    [InlineData(false)]
    public async Task A_role_can_neither_name_another_publisher_nor_touch_another_systems_deliveries(bool upgraded)
    {
        var schema = Postgres.NewSchema();
        await Bus(schema).EnsureSchema(Ct);
        await using var artflowDb = await Role("artflow");
        await using var billingDb = await Role("billing");
        await using var evilDb = await Role("evil");
        var options = new NpgsqlBusOptions
        {
            Schema = schema,
            EnsureSchema = false,
            PollInterval = TimeSpan.FromMilliseconds(20),
            Roles = new Dictionary<string, string> { ["artflow"] = "artflow", ["billing"] = "billing" },
        };
        var artflow = new NpgsqlBus(artflowDb, TimeProvider.System, options);
        var billing = new NpgsqlBus(billingDb, TimeProvider.System, options);
        var subscription = new Subscription("artflow.RecordPayment", ["billing.invoice-paid"]);
        var waiting = Raw("billing.invoice-paid");
        if (upgraded)
        {
            await postgres.Execute(Beta4(schema, "artflow", "billing", "evil"));
            await artflow.Prepare([], [subscription], Ct);
            await billing.Publish(waiting, Ct);                                                 // in flight during the upgrade
        }
        await postgres.Execute(NpgsqlBusSchema.RowLevelSecurityScript(schema) + NpgsqlBusSchema.GrantScript("artflow", schema)
            + NpgsqlBusSchema.GrantScript("billing", schema) + NpgsqlBusSchema.GrantScript("evil", schema));
        await artflow.Prepare([], [subscription], Ct);
        await billing.Prepare([], [new Subscription("billing.Own", ["billing.invoice-paid"])], Ct);
        var sent = Raw("billing.invoice-paid");
        await billing.Publish(sent, Ct);                                                        // the statement is that of earlier versions
        await billing.Publish(sent, Ct);                                                        // a republish is still dropped

        async Task Refused(string sql) => (await Should.ThrowAsync<PostgresException>(() => As(evilDb, sql))).SqlState.ShouldBe("42501");
        await Refused(Forge(schema, "source, publisher", "'evil', 'billing'"));
        await Refused($"INSERT INTO {schema}.deliveries (subscription, message_id, type, version, due_at) VALUES ('artflow.RecordPayment', gen_random_uuid(), 'evil.x', 1, now())");
        await Refused($"INSERT INTO {schema}.subscriptions (topic, name) VALUES ('evil.x', 'artflow.RecordPayment')");
        await postgres.Execute($"GRANT INSERT ON {schema}.messages TO evil");                   // a grant of an earlier version that stayed
        await Refused(Forge(schema, "source, publisher", "'evil', 'billing'"));                 // the policy holds alone
        await Refused(Forge(schema, "source", "'billing'"));
        (await As(evilDb, Forge(schema, "source", "'evil'"))).ShouldBe(1);                      // its own
        (await As(evilDb, $"DELETE FROM {schema}.deliveries")).ShouldBe(0);
        (await As(evilDb, $"UPDATE {schema}.deliveries SET due_at = 'infinity'")).ShouldBe(0);
        (await new NpgsqlBus(evilDb, TimeProvider.System, options).Pending("artflow.RecordPayment", Ct)).ShouldBe(0);

        // and the system itself consumes as its role: the fan-out reached both subscriptions once
        (await billing.Pending("billing.Own", Ct)).ShouldBe(1);
        Guid[] expected = upgraded ? [waiting.Id, sent.Id] : [sent.Id];
        (await artflow.Pending(subscription.Name, Ct)).ShouldBe(expected.Length);
        var seen = await Collect(artflow, subscription, expected.Length + 1, i => Task.FromResult(
            i.Attempt == 1 && i.Message!.Id == sent.Id ? new Handled(Ack.Retry, TimeSpan.FromMilliseconds(100)) : new Handled(Ack.Ack)));
        seen.Select(i => i.Message!.Id).ShouldBe([.. expected, sent.Id]);
        seen.ShouldAllBe(i => i.AuthenticatedAs == "billing");
        (await artflow.Pending(subscription.Name, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task The_script_refuses_to_cut_off_an_application_no_login_role_is_named_like()
    {
        var schema = Postgres.NewSchema();
        await Bus(schema).EnsureSchema(Ct);
        await using var artflowDb = await Role("artflow");
        await postgres.Execute(Beta4(schema, "artflow"));
        var options = new NpgsqlBusOptions { Schema = schema, EnsureSchema = false, PollInterval = TimeSpan.FromMilliseconds(20) };
        var shop = new NpgsqlBus(artflowDb, TimeProvider.System, options);                        // AddMessaging("shop", …) connected as artflow
        var subscription = new Subscription("shop.Rec", ["artflow.auction-settled"]);
        await shop.Prepare([], [subscription, new Subscription("artflow.Rec", ["artflow.auction-settled"])], Ct);
        await shop.Publish(Raw("artflow.auction-settled"), Ct);

        var refused = await Should.ThrowAsync<PostgresException>(() => postgres.Execute(NpgsqlBusSchema.RowLevelSecurityScript(schema)));

        refused.MessageText.ShouldContain("shop has subscriptions");
        refused.MessageText.ShouldNotContain("artflow,");
        (await postgres.Scalar($"SELECT count(*) FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid WHERE c.relnamespace = '{schema}'::regnamespace AND t.tgname = 'fan_out'")).ShouldBe(0L);
        (await Collect(shop, subscription, 1)).Count.ShouldBe(1);                                  // nothing changed: it still runs

        await postgres.Execute(NpgsqlBusSchema.RowLevelSecurityScript(schema, ["shop"]));          // it connects as the owner from now on
        await shop.Publish(Raw("artflow.auction-settled"), Ct);
        (await Collect(new NpgsqlBus(postgres.DataSource, TimeProvider.System, options), subscription, 1)).Count.ShouldBe(1);
        var wrong = await Should.ThrowAsync<InvalidOperationException>(() => shop.Prepare([], [new Subscription("shop.New", ["artflow.auction-settled"])], Ct));
        wrong.Message.ShouldContain("shop.New");
        wrong.Message.ShouldContain("role artflow");
        wrong.InnerException.ShouldBeOfType<PostgresException>().SqlState.ShouldBe("42501");
        Should.Throw<ArgumentException>(() => NpgsqlBusSchema.RowLevelSecurityScript(schema, ["shop'"]));
    }

    [Fact]
    public async Task The_script_runs_beside_publishers_and_consumers_without_a_deadlock()
    {
        var schema = Postgres.NewSchema();
        await Bus(schema).EnsureSchema(Ct);
        await using var artflowDb = await Role("artflow");
        await using var billingDb = await Role("billing");
        await postgres.Execute(Beta4(schema, "artflow", "billing"));
        var options = new NpgsqlBusOptions { Schema = schema, EnsureSchema = false, PollInterval = TimeSpan.FromMilliseconds(1) };
        var artflow = new NpgsqlBus(artflowDb, TimeProvider.System, options);
        var billing = new NpgsqlBus(billingDb, TimeProvider.System, options);
        var subscription = new Subscription("artflow.RecordPayment", ["billing.invoice-paid"]) { Concurrency = 3 };
        await artflow.Prepare([], [subscription], Ct);
        using var publishing = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var consuming = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var sent = new ConcurrentQueue<Guid>();
        var seen = new ConcurrentQueue<Guid>();
        var consumer = artflow.Consume(subscription, (incoming, _) =>
        {
            seen.Enqueue(incoming.Message!.Id);
            return new ValueTask<Handled>(new Handled(Ack.Ack));
        }, consuming.Token);
        var publishers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!publishing.IsCancellationRequested)
            {
                var message = Raw("billing.invoice-paid");
                await billing.Publish(message, Ct);
                sent.Enqueue(message.Id);
            }
        }, Ct)).ToArray();

        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(50, Ct);
            await postgres.Execute(NpgsqlBusSchema.RowLevelSecurityScript(schema) + NpgsqlBusSchema.GrantScript("artflow", schema) + NpgsqlBusSchema.GrantScript("billing", schema));
        }

        await publishing.CancelAsync();
        await Task.WhenAll(publishers);                                                            // no publisher was the victim of a deadlock
        var clock = Stopwatch.StartNew();
        while (seen.Count < sent.Count && !consumer.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(30))
            await Task.Delay(20, Ct);
        await consuming.CancelAsync();
        await consumer;                                                                            // nor a consumer
        seen.Order().ShouldBe(sent.Order());
    }

    [Fact]
    public async Task GrantScript_alone_takes_the_publisher_column_back()
    {
        var schema = Postgres.NewSchema();
        await Bus(schema).EnsureSchema(Ct);
        await using var evil = await Role("evil");
        await postgres.Execute($"GRANT USAGE ON SCHEMA {schema} TO evil; GRANT SELECT, INSERT ON {schema}.messages TO evil");
        (await As(evil, Forge(schema, "source, publisher", "'evil', 'billing'"))).ShouldBe(1);           // what earlier versions granted

        await postgres.Execute(NpgsqlBusSchema.GrantScript("evil", schema));

        (await Should.ThrowAsync<PostgresException>(() => As(evil, Forge(schema, "source, publisher", "'evil', 'billing'")))).SqlState.ShouldBe("42501");
        (await As(evil, Forge(schema, "source", "'evil'"))).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mapped_roles_without_the_current_policies_are_a_warning(bool secured)
    {
        var schema = Postgres.NewSchema();
        await Bus(schema).EnsureSchema(Ct);
        await postgres.Execute(secured ? NpgsqlBusSchema.RowLevelSecurityScript(schema) : Beta4(schema));
        var log = new EventLog();

        await new NpgsqlBus(postgres.DataSource, TimeProvider.System, new NpgsqlBusOptions { Schema = schema, Roles = new Dictionary<string, string>() }, log)
            .Prepare([], [new Subscription("artflow.One", ["t.one"])], Ct);

        log.Events.Count(e => e == 11104).ShouldBe(secured ? 0 : 1);
    }

    private sealed class EventLog : Microsoft.Extensions.Logging.ILogger
    {
        public ConcurrentQueue<int> Events { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Events.Enqueue(eventId.Id);
    }

    [Fact]
    public async Task A_delivery_that_outlives_its_lease_is_claimed_again_and_the_late_answer_changes_nothing()
    {
        var schema = Postgres.NewSchema();
        var bus = Bus(schema);
        var subscription = new Subscription("t.Slow", ["t.slow"]) { Concurrency = 2, Lease = TimeSpan.FromMilliseconds(300) };
        await bus.Prepare([], [subscription], Ct);
        await bus.Publish(Raw("t.slow"), Ct);

        var seen = await Collect(bus, subscription, 2, async incoming =>
        {
            if (incoming.Attempt == 1)
                await Task.Delay(1500);                                                           // the lease runs out meanwhile
            return new Handled(Ack.Ack);
        });
        await Task.Delay(1700, Ct);                                                             // the first answer arrives late

        seen.Select(i => i.Attempt).Order().ShouldBe([1, 2]);
        (await bus.Pending("t.Slow", Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_batch_that_outlived_half_its_lease_hands_its_tail_back_so_nothing_runs_twice()
    {
        var schema = Postgres.NewSchema();
        var bus = Bus(schema);
        var subscription = new Subscription("t.Batch", ["t.batch"]) { Concurrency = 2, Lease = TimeSpan.FromSeconds(4) };
        await bus.Prepare([], [subscription], Ct);
        for (var i = 0; i < 3; i++)
            await bus.Publish(Raw("t.batch"), Ct);                                              // one loop claims all three

        // each delivery takes more than half the lease: without handing the tail back, the second loop claims it again
        // once the lease ran out and runs it alongside
        var seen = await Collect(bus, subscription, 3, static async _ =>
        {
            await Task.Delay(2500);
            return new Handled(Ack.Ack);
        });

        seen.Select(i => i.Attempt).ShouldBe([1, 1, 1]);                                        // released claims are not counted
        seen.Select(i => i.Message!.Id).Distinct().Count().ShouldBe(3);
        (await bus.Pending("t.Batch", Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_retry_presents_its_claim_and_counts_the_attempt()
    {
        var schema = Postgres.NewSchema();
        var bus = Bus(schema);
        var subscription = new Subscription("t.Retry", ["t.retry"]);
        await bus.Prepare([], [subscription], Ct);
        await bus.Publish(Raw("t.retry"), Ct);

        var seen = await Collect(bus, subscription, 3, static i => Task.FromResult(i.Attempt < 3 ? new Handled(Ack.Retry, TimeSpan.FromMilliseconds(30)) : new Handled(Ack.Ack)));

        seen.Select(i => i.Attempt).ShouldBe([1, 2, 3]);
        (await bus.Pending("t.Retry", Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_claim_into_reused_free_space_keeps_the_publish_order()
    {
        // §5 item 6: a subscription's deliveries split across the heap (the second half lands in space freed by another
        // subscription); UPDATE … RETURNING follows the heap, the claim orders after it
        var schema = Postgres.NewSchema();
        var bus = Bus(schema, new NpgsqlBusOptions { Batch = 64 });
        var subscription = new Subscription("t.Ordered", ["t.n"]);
        await bus.Prepare([], [subscription, new Subscription("t.Other", ["t.o"])], Ct);
        await postgres.Execute($"""
            INSERT INTO {schema}.messages (id, type, version, source, headers, data, published_at)
              SELECT gen_random_uuid(), 't.o', 1, 't', jsonb_build_object(), '', now() FROM generate_series(1, 2000);
            INSERT INTO {schema}.deliveries (subscription, message_id, type, version, due_at)
              SELECT 't.Other', id, type, version, now() FROM {schema}.messages ORDER BY random();
            """);
        for (var n = 1; n <= 150; n++)
            await bus.Publish(Raw("t.n", "{\"n\":" + n + "}"), Ct);
        await postgres.Execute($"DELETE FROM {schema}.deliveries WHERE subscription = 't.Other' AND id < 900");
        await postgres.Execute($"VACUUM {schema}.deliveries");
        for (var n = 151; n <= 300; n++)
            await bus.Publish(Raw("t.n", "{\"n\":" + n + "}"), Ct);
        await postgres.Execute($"ANALYZE {schema}.deliveries; ANALYZE {schema}.messages");

        var seen = await Collect(bus, subscription, 300);

        seen.Select(i => int.Parse(System.Text.Encoding.UTF8.GetString(i.Raw.Span)[5..^1], System.Globalization.CultureInfo.InvariantCulture)).ShouldBe(Enumerable.Range(1, 300));
    }

    [Fact]
    public async Task The_schema_is_created_once_by_many_at_once_and_an_incompatible_newer_version_is_refused()
    {
        var schema = Postgres.NewSchema();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Bus(schema).EnsureSchema(Ct)));

        (await postgres.Scalar($"SELECT count(*) FROM {schema}.schema_version")).ShouldBe(1L);
        (await postgres.Scalar($"SELECT compatible_from FROM {schema}.schema_version")).ShouldBe(1);
        await postgres.Execute($"UPDATE {schema}.schema_version SET version = 99");
        (await Bus(schema).EnsureSchema(SchemaMode.Upgrade, Ct)).ShouldBe(new SchemaState(99, 1, 0));        // newer, still compatible
        await postgres.Execute($"UPDATE {schema}.schema_version SET compatible_from = 99");
        (await Should.ThrowAsync<InvalidOperationException>(() => Bus(schema).EnsureSchema(Ct))).Message.ShouldContain("version 99, compatible from version 99");
        Should.Throw<ArgumentException>(() => Bus("Bad-Schema"));
    }

    [Fact]
    public async Task A_bus_schema_of_step_14_gains_compatible_from_and_VerifyOnly_checks_without_changing()
    {
        var schema = Postgres.NewSchema();
        var verify = await Should.ThrowAsync<InvalidOperationException>(() => Bus(schema).EnsureSchema(SchemaMode.VerifyOnly, Ct));
        verify.Message.ShouldContain("needs version 1");
        await postgres.Execute(NpgsqlBusSchema.Script(schema));                                              // what steps 11–14 created
        (await Bus(schema).EnsureSchema(SchemaMode.Upgrade, Ct)).ShouldBe(new SchemaState(1, 1, 0));
        (await Bus(schema).EnsureSchema(SchemaMode.VerifyOnly, Ct)).ShouldBe(new SchemaState(1, 1, 0));
        NpgsqlBusSchema.UpgradeScript(schema, 0).ShouldContain($"CREATE TABLE IF NOT EXISTS {schema}.deliveries");
        NpgsqlBusSchema.UpgradeScript(schema, 1).ShouldBeEmpty();
    }

    [Fact]
    public async Task Dead_letters_of_step_14_are_upgraded_next_to_the_store_and_keep_their_rows()
    {
        var schema = Postgres.NewSchema();
        await postgres.Execute(NpgsqlBusSchema.DeadLettersScript(schema));                                    // unversioned, as steps 11–14 left it
        var dead = new NpgsqlMessageDeadLetters(postgres.DataSource, TimeProvider.System, schema);
        var message = Raw("billing.invoice-paid", "{\"x\":1}");
        await dead.Add("artflow.RecordPayment", new Incoming(message, 3, "billing", message.Data, message.Type), "Error NotFound", Ct);

        // the store and messages_dead share the schema and upgrade at once: one advisory lock per schema serializes them
        var store = new NpgsqlAggregateStore(postgres.DataSource, new EventCodec(new System.Text.Json.JsonSerializerOptions(ContractJson.Default.Options)), TimeProvider.System,
            new NpgsqlStoreOptions { Schema = schema });
        var results = await Task.WhenAll(
            dead.EnsureSchema(SchemaMode.Upgrade, Ct), new NpgsqlMessageDeadLetters(postgres.DataSource, TimeProvider.System, schema).EnsureSchema(SchemaMode.Upgrade, Ct),
            store.EnsureSchema(SchemaMode.Upgrade, Ct), store.EnsureSchema(SchemaMode.Upgrade, Ct));

        results[0].Version.ShouldBe(NpgsqlBusSchema.DeadLettersVersion);
        (results[0].StepsRun + results[1].StepsRun).ShouldBe(NpgsqlBusSchema.DeadLettersSteps(schema).Count);
        results[2].Version.ShouldBe(NpgsqlSchema.Version);
        (await postgres.Scalar($"SELECT version FROM {schema}.messages_dead_version")).ShouldBe(2);
        (await postgres.Scalar($"SELECT indisvalid FROM pg_index WHERE indexrelid = '{schema}.messages_dead_at'::regclass")).ShouldBe(true);
        (await postgres.Scalar($"SELECT count(*) FROM {schema}.operations_audit")).ShouldBe(0L);
        (await dead.List(10, Ct)).ShouldHaveSingleItem().Reason.ShouldBe("Error NotFound");
        (await dead.EnsureSchema(SchemaMode.VerifyOnly, Ct)).ShouldBe(new SchemaState(2, 1, 0));
        NpgsqlBusSchema.DeadLettersUpgradeScript(schema, 1).ShouldContain($"messages_dead_at ON {schema}.messages_dead (dead_at)");
    }

    [Fact]
    public async Task Purging_keeps_messages_a_subscription_still_has_to_receive()
    {
        var schema = Postgres.NewSchema();
        var bus = Bus(schema);
        var subscription = new Subscription("t.Purge", ["t.purge"]);
        await bus.Prepare([], [subscription], Ct);
        await bus.Publish(Raw("t.purge"), Ct);
        _ = await Collect(bus, subscription, 1);                                                      // acknowledged
        await bus.Publish(Raw("t.purge"), Ct);                                                       // still waiting

        (await bus.PurgeMessages(TimeProvider.System.GetUtcNow().AddMinutes(1), 100, Ct)).ShouldBe(1);
        (await postgres.Scalar($"SELECT count(*) FROM {schema}.messages")).ShouldBe(1L);
    }

    [Fact]
    public async Task The_bus_retention_is_a_maintenance_task_a_job_host_runs_hourly()
    {
        var schema = Postgres.NewSchema();
        var services = new ServiceCollection();
        services.AddTarol(ContractJson.Default, codec => codec.Add<Auction>().Add<Invoice>().Add<Ledger>().Add<NoteLog>())
            .AddMessaging("billing", m => m.UseNpgsqlBus(postgres.ConnectionString, new NpgsqlBusOptions { Schema = schema, Retention = TimeSpan.FromDays(2), PurgeBatch = 1 }));
        await using var provider = services.BuildServiceProvider();
        var bus = (NpgsqlBus)provider.GetRequiredService<IMessageTransport>();
        await bus.EnsureSchema(Ct);
        await bus.Publish(Raw("t.retention"), Ct);
        await bus.Publish(Raw("t.retention"), Ct);

        var task = provider.GetServices<MaintenanceTask>().ShouldHaveSingleItem();

        (task.Name, task.Every).ShouldBe((NpgsqlMessagingBuilderExtensions.PurgeMessagesJob, TimeSpan.FromHours(1)));
        (await task.Run(provider, TimeProvider.System.GetUtcNow().AddDays(1), Ct)).ShouldBe(0);            // within the retention
        (await task.Run(provider, TimeProvider.System.GetUtcNow().AddDays(3), Ct)).ShouldBe(2);            // in batches of one
        (await postgres.Scalar($"SELECT count(*) FROM {schema}.messages")).ShouldBe(0L);
        Should.Throw<ArgumentOutOfRangeException>(() => new ServiceCollection().AddTarol(ContractJson.Default, codec => codec.Add<Auction>())
            .AddMessaging("billing", m => m.UseNpgsqlBus(postgres.ConnectionString, new NpgsqlBusOptions { Retention = TimeSpan.Zero })));
    }

    [Fact]
    public async Task UseNpgsqlBus_without_a_connection_string_shares_the_registered_data_source()
    {
        // Tatalu FB-INT3-3: a pool of the bus's own next to the store's pool helped exhaust max_connections
        var schema = Postgres.NewSchema();
        var name = $"shared-{Guid.NewGuid():N}";
        await using var shared = new NpgsqlSlimDataSourceBuilder(postgres.ConnectionString + $";Application Name={name}").Build();
        var services = new ServiceCollection().AddSingleton(shared);
        services.AddTarol(ContractJson.Default, codec => codec.Add<Auction>().Add<Invoice>().Add<Ledger>().Add<NoteLog>())
            .AddMessaging("billing", m => m.UseNpgsqlBus(new NpgsqlBusOptions { Schema = schema }));
        await using (var provider = services.BuildServiceProvider())
        {
            var bus = (NpgsqlBus)provider.GetRequiredService<IMessageTransport>();
            await bus.EnsureSchema(Ct);
            await bus.Publish(Raw("t.shared"), Ct);

            (await postgres.Scalar($"SELECT count(*) FROM {schema}.messages")).ShouldBe(1L);
            (await postgres.Scalar($"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{name}'")).ShouldBeOfType<long>().ShouldBeGreaterThan(0L);
        }
        await using var after = await shared.OpenConnectionAsync(Ct);                         // the bus did not dispose it
    }

    [Fact]
    public async Task Dead_letters_keep_headers_and_bytes_and_are_taken_once()
    {
        var schema = Postgres.NewSchema();
        var dead = new NpgsqlMessageDeadLetters(postgres.DataSource, TimeProvider.System, schema);
        await dead.EnsureSchema(Ct);
        await dead.EnsureSchema(Ct);
        var message = Raw("billing.invoice-paid", "{\"x\":1}");

        await dead.Add("artflow.RecordPayment", new Incoming(message, 3, "billing", message.Data, message.Type), "Error NotFound", Ct);
        await dead.Add("artflow.RecordPayment", new Incoming(null, 1, null, "poison"u8.ToArray(), "billing.invoice-paid"), "Messaging.Malformed", Ct);

        var listed = await dead.List(10, Ct);
        listed.Count.ShouldBe(2);
        listed[0].MessageId.ShouldBe(message.Id);
        listed[0].Headers["ce-type"].ShouldBe("billing.invoice-paid");
        listed[0].Attempts.ShouldBe(3);
        System.Text.Encoding.UTF8.GetString(listed[0].Data.Span).ShouldBe("{\"x\":1}");
        listed[1].MessageId.ShouldBeNull();
        listed[1].Headers.ShouldBeEmpty();
        (await dead.Take(listed[0].Id, Ct))!.Reason.ShouldBe("Error NotFound");
        (await dead.Take(listed[0].Id, Ct)).ShouldBeNull();
        (await dead.List(10, Ct)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_reason_with_a_character_PostgreSQL_refuses_is_kept_cleaned()
    {
        var dead = new NpgsqlMessageDeadLetters(postgres.DataSource, TimeProvider.System, Postgres.NewSchema());
        await dead.EnsureSchema(Ct);
        var message = Raw("billing.invoice-paid", "{}");

        await dead.Add("artflow.RecordPayment", new Incoming(message, 3, "billing", message.Data, message.Type), "FormatException: 'a\0b'", Ct);

        (await dead.List(10, Ct)).ShouldHaveSingleItem().Reason.ShouldBe("FormatException: 'a\uFFFDb'");
    }

    [Fact]
    public async Task A_dead_letter_with_text_the_database_cannot_store_is_kept_with_its_bytes()
    {
        var schema = Postgres.NewSchema();
        var dead = new NpgsqlMessageDeadLetters(postgres.DataSource, TimeProvider.System, schema);
        await dead.EnsureSchema(Ct);
        var message = Raw("billing.invoice-paid", "{\"x\":1}") with { Subject = "a\0b", Actor = "User:\ud800" };

        await dead.Add("artflow.RecordPayment", new Incoming(message, 3, "billing", message.Data, "billing.\0"), "Error \0 \ud800", Ct);

        var kept = (await dead.List(10, Ct)).ShouldHaveSingleItem();
        (kept.Headers["ce-subject"], kept.Topic, kept.Reason).ShouldBe(("a\uFFFDb", "billing.\uFFFD", "Error \uFFFD \uFFFD"));
        System.Text.Encoding.UTF8.GetString(kept.Data.Span).ShouldBe("{\"x\":1}");
    }

    [Fact]
    public async Task A_dead_letter_with_characters_outside_the_databases_encoding_is_kept()
    {
        await postgres.Execute("CREATE DATABASE latin ENCODING 'LATIN1' LC_COLLATE 'C' LC_CTYPE 'C' TEMPLATE template0");
        await using var latin = new NpgsqlSlimDataSourceBuilder(new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "latin" }.ConnectionString).Build();
        var dead = new NpgsqlMessageDeadLetters(latin, TimeProvider.System);
        await dead.EnsureSchema(Ct);
        var message = Raw("billing.invoice-paid") with { Actor = "User:\u674e" };

        await dead.Add("artflow.RecordPayment", new Incoming(message, 3, "billing", message.Data, message.Type), "Messaging.SourceMismatch: \u674e", Ct);

        var kept = (await dead.List(10, Ct)).ShouldHaveSingleItem();
        (kept.MessageId, kept.Headers["ce-actor"], kept.Reason).ShouldBe((message.Id, "User:?", "Messaging.SourceMismatch: ?"));
    }

    [Fact]
    public async Task Dead_messages_page_filter_and_are_taken_or_discarded_with_an_audit_row()
    {
        var schema = Postgres.NewSchema();
        var dead = new NpgsqlMessageDeadLetters(postgres.DataSource, TimeProvider.System, schema);
        await dead.EnsureSchema(Ct);
        var tenant = Guid.NewGuid();
        for (var i = 0; i < 5; i++)
        {
            var message = Raw("billing.invoice-paid", "{}") with { Tenant = i < 3 ? (Tarol.StronglyTypedId.Id<ITenant>)tenant : Tarol.Options.Option.None };
            await dead.Add(i % 2 == 0 ? "artflow.A" : "artflow.B", new Incoming(message, 3, "billing", message.Data, message.Type), "Error NotFound", Ct);
        }

        var first = await dead.List(new DeadLetterQuery { Limit = 2 }, Ct);
        var next = await dead.List(new DeadLetterQuery { Limit = 2, After = first[^1].Id }, Ct);
        var last = await dead.List(new DeadLetterQuery { Limit = 2, After = next[^1].Id }, Ct);
        (first.Count, next.Count, last.Count).ShouldBe((2, 2, 1));
        (await dead.List(new DeadLetterQuery { Tenant = (Tarol.StronglyTypedId.Id<ITenant>)tenant }, Ct)).Count.ShouldBe(3);
        (await dead.List(new DeadLetterQuery { Name = "artflow.A" }, Ct)).Count.ShouldBe(3);
        (await dead.Count(Ct)).ShouldBe(5);

        (await dead.Take(first[0].Id, "ops-alice", Ct))!.Id.ShouldBe(first[0].Id);
        (await dead.Discard(first[1].Id, "ops-bob", Ct)).ShouldBeTrue();
        (await dead.Discard(first[1].Id, "ops-bob", Ct)).ShouldBeFalse();
        (await dead.Discard(next[0].Id, Ct)).ShouldBeTrue();                                           // unaudited (the port)

        await using var audit = postgres.DataSource.CreateCommand($"SELECT actor || ':' || action || ':' || target FROM {schema}.operations_audit ORDER BY id");
        var rows = new List<string>();
        await using (var reader = await audit.ExecuteReaderAsync(Ct))
            while (await reader.ReadAsync(Ct))
                rows.Add(reader.GetString(0));
        rows.ShouldBe([$"ops-alice:redrive:messages:{first[0].Id}", $"ops-bob:discard:messages:{first[1].Id}"]);
        (await dead.Count(Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task The_backlog_counts_the_deliveries_of_the_applications_subscriptions()
    {
        var schema = Postgres.NewSchema();
        var bus = Bus(schema);
        await bus.Prepare([], [new Subscription("artflow.One", ["t.one"]), new Subscription("artflow.Two", ["t.one", "t.two"]), new Subscription("artflowx.Other", ["t.one"])], Ct);
        await bus.Publish(Raw("t.one"), Ct);
        await bus.Publish(Raw("t.one"), Ct);
        await bus.Publish(Raw("t.two"), Ct);

        (await bus.Backlog("artflow", Ct)).ShouldBe([("artflow.One", 2L), ("artflow.Two", 3L)]);           // not artflowx.*
    }

    [Fact]
    public async Task A_hosted_system_publishes_through_its_outbox_and_consumes_on_the_bus()
    {
        var storeSchema = "s" + Guid.NewGuid().ToString("N")[..12];
        var busSchema = Postgres.NewSchema();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddTarol(ContractJson.Default, codec => codec.Add<Auction>().Add<Invoice>().Add<Ledger>().Add<NoteLog>())
            .UseNpgsqlStore(postgres.ConnectionString, new NpgsqlStoreOptions { Schema = storeSchema })
            .AddReactionWorker(o => o.PollInterval = TimeSpan.FromMilliseconds(20))
            .AddMessaging("billing", m => m
                .Consume(GeneratedConsumers.Set)
                .Publish(GeneratedPublications.Set)
                .Trust("artflow", t => t.AnyTenant())
                .UseNpgsqlBus(postgres.ConnectionString, new NpgsqlBusOptions { Schema = busSchema, Notify = true })
                .UseNpgsqlDeadLetters(storeSchema));
        using var host = builder.Build();
        await host.StartAsync(Ct);
        var store = host.Services.GetRequiredService<IAggregateStore>();
        var auction = Auction.Open(Guid.CreateVersion7());
        var alice = OperationContext.Start(Actor.User("alice"), Option.None, TimeProvider.System);
        (await store.Append(auction, 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        Primitives.AggregateChanges.Committed(auction);
        _ = auction.Settle();
        var settled = await store.Append(auction, 1, alice, Option.None, Ct);
        settled.TryGetValue(out GlobalPosition committed).ShouldBeTrue();          // the change answer's Tarol-Position

        var clock = Stopwatch.StartNew();
        while ((long)(await postgres.Scalar($"SELECT count(*) FROM {storeSchema}.events"))! < 4 && clock.Elapsed < TimeSpan.FromSeconds(30))
            await Task.Delay(50, Ct);
        await host.StopAsync(Ct);

        (await postgres.Scalar($"SELECT count(*) FROM {storeSchema}.events WHERE actor_id = 'Consumers.IssueInvoice' AND on_behalf_of = 'alice'")).ShouldBe(1L);
        (await postgres.Scalar($"SELECT count(*) FROM {storeSchema}.events WHERE actor_id = 'Consumers.Sales'")).ShouldBe(1L);
        (await postgres.Scalar($"SELECT count(*) FROM {busSchema}.messages WHERE type = 'artflow.auction-settled'")).ShouldBe(1L);
        (await postgres.Scalar($"SELECT headers->>'ce-streamversion' FROM {busSchema}.messages WHERE type = 'artflow.auction-settled'")).ShouldBe("2");
        (await postgres.Scalar($"SELECT headers->>'ce-position' FROM {busSchema}.messages WHERE type = 'artflow.auction-settled'"))
            .ShouldBe($"{committed.Transaction}.{committed.Position}");                          // BC-23: the client's Tarol-Read-After
        (await postgres.Scalar($"SELECT count(*) FROM {busSchema}.deliveries")).ShouldBe(0L);
        (await postgres.Scalar($"SELECT count(*) FROM {storeSchema}.outbox")).ShouldBe(0L);
        (await postgres.Scalar($"SELECT count(*) FROM {storeSchema}.messages_dead")).ShouldBe(0L);
    }
}

/// <summary>Messages the bus tests share with the contract.</summary>
internal static class TransportContractMessages
{
    public static Message Settled() => new()
    {
        Id = Guid.CreateVersion7(),
        Source = "artflow",
        Type = "artflow.auction-settled",
        Version = 1,
        Time = TimeProvider.System.GetUtcNow(),
        Tenant = TransportContract.TenantA,
        Correlation = Id<ICorrelation>.New(),
        Data = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new AuctionSettledV1(Guid.NewGuid(), 150m), ContractJson.Default.AuctionSettledV1),
    };
}
