using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using static Tarol.Queries.Npgsql.IntegrationTests.Setup;

namespace Tarol.Queries.Npgsql.IntegrationTests;

/// <summary>
/// One stream whose data the read table refuses for good, or whose event cannot be decoded, does not stop a shared projection
/// for the other tenants (docs/migration/queries.md §31).
/// </summary>
[Trait("Category", "Integration")]
public sealed class QuarantineTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Text PostgreSQL cannot compress below the 2,704 bytes of an index row.</summary>
    internal static string Oversized(int length = 3500)
    {
        var random = new Random(7);
        return string.Create(length, random, static (chars, r) =>
        {
            foreach (ref var c in chars)
                c = (char)r.Next('!', '~');
        });
    }

    /// <summary>A process as an application builds it, its hosts running until disposed.</summary>
    private async Task<App> Start(Setup setup, Action<ProjectionsBuilder>? projections = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(postgres.DataSource);
        new TarolBuilder(services, Postgres.Json, new EventCodec(Postgres.Json).Add<SoftwareSystem>().Add<Component>().Add<Link>())
            .UseNpgsqlStore(static provider => provider.GetRequiredService<NpgsqlDataSource>(), new NpgsqlStoreOptions { Schema = setup.Schema, SchemaMode = SchemaMode.VerifyOnly })
            .UseNpgsqlReadModels()
            .AddProjections(projections ?? (static p => p.Add<SystemRow>()));
        var app = new App(services.BuildServiceProvider());
        foreach (var service in app.Hosted)
            await service.StartAsync(Ct);
        return app;
    }

    private sealed class App(ServiceProvider provider) : IAsyncDisposable
    {
        public IReadOnlyList<IHostedService> Hosted { get; } = [.. provider.GetServices<IHostedService>()];

        public IServiceProvider Provider => provider;

        public T Get<T>() where T : notnull => provider.GetRequiredService<T>();

        public Task<bool> Passes<TRow>(GlobalPosition position, int seconds = 15)
            where TRow : class, IProjection<TRow>
            => Get<ProjectionHost<TRow>>().WaitFor(position, TimeSpan.FromSeconds(seconds), Ct);

        public async Task<IReadOnlyList<string>> Names(Tarol.StronglyTypedId.Id<Tarol.Kernel.ITenant> tenant)
            => [.. (await Get<IReadModels>().Store<SystemRow>().All(Query(tenant))).Select(static r => r.Name).Order(StringComparer.Ordinal)];

        public async ValueTask DisposeAsync()
        {
            foreach (var service in Hosted)
                await service.StopAsync(CancellationToken.None);
            await provider.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_index_row_too_large_in_one_tenant_does_not_stop_the_list_of_another()
    {
        var setup = await postgres.Create();
        await setup.Commit(SoftwareSystem.Create("before"), TenantB);
        await setup.Commit(SoftwareSystem.Create(Oversized()), TenantA);
        var after = await setup.Commit(SoftwareSystem.Create("after"), TenantB);
        await using var app = await Start(setup);

        (await app.Passes<SystemRow>(after)).ShouldBeTrue("the projection stopped at another tenant's event");

        (await app.Names(TenantB)).ShouldBe(["after", "before"]);
        (await app.Names(TenantA)).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_event_that_cannot_be_decoded_in_one_tenant_does_not_stop_the_list_of_another()
    {
        var setup = await postgres.Create();
        await setup.Commit(SoftwareSystem.Create("before"), TenantB);
        var broken = SoftwareSystem.Create("broken");
        await setup.Commit(broken, TenantA);
        await postgres.Execute($$"""UPDATE {{setup.Schema}}.events SET payload = '{"name": 5}' WHERE stream_id = '{{broken.Id.Value}}'""");
        var after = await setup.Commit(SoftwareSystem.Create("after"), TenantB);
        await using var app = await Start(setup);

        (await app.Passes<SystemRow>(after)).ShouldBeTrue("the projection stopped at another tenant's event");

        (await app.Names(TenantB)).ShouldBe(["after", "before"]);
    }

    [Fact]
    public async Task A_quarantined_stream_is_reported_and_comes_back_with_its_copies_once_its_data_fits()
    {
        var setup = await postgres.Create();
        await setup.Commit(SoftwareSystem.Create("before"), TenantB);
        var system = SoftwareSystem.Create(Oversized());
        await setup.Commit(system, TenantA);
        var component = Component.Add("api", system.Id.Value);
        await setup.Commit(component, TenantA);
        await using var app = await Start(setup, static p => p.Add<SystemRow>().Add<ComponentRow>());
        (await app.Passes<ComponentRow>(setup.Last)).ShouldBeTrue();

        var letters = app.Get<IEnumerable<IDeadLetterSource>>().Single(static s => s.Kind == DeadLetterKinds.Projections);
        var item = (await letters.List(new DeadLetterQuery { Tenant = TenantA, Name = "systems v1" }, Ct)).Items.ShouldHaveSingleItem();
        item.Subject.ShouldStartWith(SoftwareSystem.StreamType + "/" + system.Id.Value);
        item.Error.GetValueOrDefault("").ShouldContain("54000");
        item.Error.GetValueOrDefault("").ShouldNotContain(Oversized()[..20]);
        (await letters.List(new DeadLetterQuery { Tenant = TenantB }, Ct)).Items.ShouldBeEmpty();
        var signal = app.Get<IEnumerable<OperationsSignal>>().Single(static s => s.Name == OperationsSignals.ProjectionsQuarantined);
        var values = await signal.Read(app.Provider, Ct);
        values.Single(static v => v.TagValue == "systems").Value.ShouldBe(1);
        values.Single(static v => v.TagValue == "components").Value.ShouldBe(0);
        (await letters.Redrive(item.Id, "ops-alice", Ct)).ShouldBeTrue();
        (await postgres.Scalar($"SELECT actor || ' ' || action FROM {setup.Schema}.operations_audit WHERE target = 'projections:{item.Id}'")).ShouldBe("ops-alice redrive");

        system.Rename("short").IsSuccess.ShouldBeTrue();
        var renamed = await setup.Commit(system, TenantA);
        (await app.Passes<ComponentRow>(renamed)).ShouldBeTrue();

        await Eventually(async () => (await app.Names(TenantA)).SequenceEqual(["short"]));
        await Eventually(async () => (await app.Get<IReadModels>().Store<ComponentRow>().All(Query(TenantA))).Single().SystemName == "short");
        await Eventually(async () => await postgres.Scalar($"SELECT count(*) FROM {setup.Schema}.projection_quarantine") is 0L);
    }

    [Fact]
    public async Task An_erasure_removes_the_outdated_row_of_a_quarantined_stream_and_a_deletion_releases_it()
    {
        var setup = await postgres.Create();
        await setup.Commit(SoftwareSystem.Create("before"), TenantB);
        var system = SoftwareSystem.Create("personal");
        await setup.Commit(system, TenantA);
        system.Rename(Oversized()).IsSuccess.ShouldBeTrue();
        var renamed = await setup.Commit(system, TenantA);
        await using var app = await Start(setup);
        (await app.Passes<SystemRow>(renamed)).ShouldBeTrue();
        await Eventually(async () => (await app.Names(TenantA)).SequenceEqual(["personal"]));       // the last row that could be written
        var stream = new StreamRef(TenantA.Value, SoftwareSystem.StreamType, system.Id.Value);
        var eraser = app.Get<IEnumerable<ErasureParticipant>>().Single(static p => p.Name == "projection:systems:v1");

        await eraser.Forget(TenantA.Value, Guid.NewGuid(), [stream], Ct);

        (await app.Names(TenantA)).ShouldNotContain("personal");
        await Eventually(async () => await postgres.Scalar($"SELECT attempts FROM {setup.Schema}.projection_quarantine WHERE NOT retry") is > 1);
        (await app.Names(TenantA)).ShouldBeEmpty();

        await postgres.Execute($"DELETE FROM {setup.Schema}.events WHERE stream_id = '{system.Id.Value}'");
        await eraser.Deleted([stream], Ct);
        await Eventually(async () => await postgres.Scalar($"SELECT count(*) FROM {setup.Schema}.projection_quarantine") is 0L);
    }

    [Fact]
    public async Task A_missing_column_and_a_column_every_row_violates_stop_the_projection_and_set_nothing_aside()
    {
        var setup = await postgres.Create();
        ProjectionHost<SystemRow> Host() => new(setup.Store, setup.ReadModels.Store<SystemRow>()) { Quarantine = Quarantine(setup) };
        var host = Host();
        await host.CatchUp(Ct);
        await postgres.Execute($"ALTER TABLE {setup.Schema}.rm_systems_v1 RENAME COLUMN name TO other");
        for (var i = 0; i < 20; i++)
            await setup.Commit(SoftwareSystem.Create($"System {i}"), TenantA);
        async Task Stops(string state)
        {
            for (var attempt = 0; attempt < 3; attempt++)
                (await Should.ThrowAsync<PostgresException>(() => setup.CatchUp(host))).SqlState.ShouldBe(state);
            host.Position.ShouldBe(GlobalPosition.Start);
            (await Quarantine(setup).Load("systems", 1, Ct)).ShouldBeEmpty();
        }

        await Stops("42703");
        await postgres.Execute($"ALTER TABLE {setup.Schema}.rm_systems_v1 ADD COLUMN name text NOT NULL");
        host = Host();
        await Stops("23502");                                                          // a data error by its code, but no stream passes

        await postgres.Execute($"ALTER TABLE {setup.Schema}.rm_systems_v1 DROP COLUMN other");
        await setup.CatchUp(host);
        (await setup.ReadModels.Store<SystemRow>().All(Query(TenantA))).Count.ShouldBe(20);
    }

    /// <summary>Totals whose writes for one seller are refused after they were made.</summary>
    private sealed class RefusingTotals(ISqlProjection inner) : ISqlProjection
    {
        public bool Broken { get; set; } = true;

        public string Name => inner.Name;

        public int Version => inner.Version;

        public IReadOnlyCollection<string>? StreamTypes => inner.StreamTypes;

        public ValueTask Prepare(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken) => inner.Prepare(connection, transaction, cancellationToken);

        public async ValueTask<int> Apply(IReadOnlyList<PositionedEvent> events, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            var rows = await inner.Apply(events, connection, transaction, cancellationToken);
            return Broken && events.Any(static e => e.Event.Event.Event is Auction.Opened { Seller: "refused" }) ? throw new ProjectionDataException("refused") : rows;
        }
    }

    [Fact]
    public async Task A_sql_projection_counts_every_event_once_through_probe_split_quarantine_and_replay_with_two_runners()
    {
        var setup = await postgres.Create();
        var bad = Auction.Open("refused", "Lot", Postgres.Now.AddDays(1), Postgres.Now);
        await setup.Commit(bad, TenantA);                                              // the first event: only a probe can tell that others work
        await setup.Seed(25, TenantA);
        await setup.Seed(10, TenantB);
        var projection = new RefusingTotals(new HostingTests.SellerTotals(setup.Schema));
        SqlProjectionHost Host() => new(projection, setup.Store, setup.ReadModels, new ProjectionOptions { Batch = 9 }) { Quarantine = Quarantine(setup) };
        var (one, two) = (Host(), Host());

        await Task.WhenAll(Task.Run(() => setup.CatchUp(one), Ct), Task.Run(() => setup.CatchUp(two), Ct));
        (await postgres.Scalar($"SELECT sum(auctions) FROM {setup.Schema}.seller_totals")).ShouldBe(35L);
        (await Quarantine(setup).Load("seller-totals", 1, Ct)).ShouldHaveSingleItem().Stream.Id.ShouldBe(bad.Id.Value);

        projection.Broken = false;
        IDeadLetterSource letters = Quarantine(setup);
        (await letters.Redrive((await letters.List(new DeadLetterQuery(), Ct)).Items.ShouldHaveSingleItem().Id, "ops", Ct)).ShouldBeTrue();
        (one, two) = (Host(), Host());                                                 // both know the request
        await Task.WhenAll(Task.Run(() => setup.CatchUp(one), Ct), Task.Run(() => setup.CatchUp(two), Ct));

        (await postgres.Scalar($"SELECT auctions FROM {setup.Schema}.seller_totals WHERE seller = 'refused'")).ShouldBe(1);
        (await postgres.Scalar($"SELECT sum(auctions) FROM {setup.Schema}.seller_totals")).ShouldBe(36L);
        (await Quarantine(setup).Load("seller-totals", 1, Ct)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_worker_without_the_new_master_key_waits_and_the_next_one_builds_every_row(bool wrongKey)
    {
        var setup = await postgres.Create();
        byte[] Key(byte value) => [value, .. new byte[31]];
        Setup Process(IKeyEncryptionKey master) => setup with
        {
            Store = new NpgsqlAggregateStore(postgres.DataSource, new EventCodec(Postgres.Json).Add<Person>(), TimeProvider.System, new NpgsqlStoreOptions
            {
                Schema = setup.Schema,
                Keys = new NpgsqlKeyStore(postgres.DataSource, master, TimeProvider.System, new NpgsqlKeyStoreOptions { Schema = setup.Schema }),
            }),
        };
        // the documented rotation: the web process has the new key already, the worker does not, or has another one under its id
        var old = Process(new ConfiguredKeyEncryptionKey("k1", Key(1), wrongKey ? [new("k2", Key(9))] : null));
        var next = Process(new ConfiguredKeyEncryptionKey("k2", Key(2), [new("k1", Key(1))]));
        ProjectionHost<PersonRow> Runner(Setup process) => new(process.Store, setup.ReadModels.Store<PersonRow>()) { Quarantine = Quarantine(setup) };
        await old.Commit(Person.Register("a1"), TenantA);
        var runner = Runner(old);
        await old.CatchUp(runner);
        for (var i = 0; i < 5; i++)
            await next.Commit(Person.Register($"b{i}"), TenantB);
        var last = await next.Commit(Person.Register("a2"), TenantA);

        await Eventually(async () =>
        {
            try
            {
                await runner.CatchUp(Ct);
                return runner.Position >= last;                                        // it passed what it cannot read
            }
            catch (MasterKeyException)
            {
                return true;
            }
        });
        (await Quarantine(setup).Load("persons", 1, Ct)).ShouldBeEmpty();
        runner = Runner(next);
        await Eventually(async () => await runner.CatchUp(Ct) >= 0 && runner.Position >= last);

        (await setup.ReadModels.Store<PersonRow>().All(Query(TenantA))).Count.ShouldBe(2);
        (await setup.ReadModels.Store<PersonRow>().All(Query(TenantB))).Select(static r => r.Name).Order().ShouldBe(["b0", "b1", "b2", "b3", "b4"]);
    }

    [Fact]
    public async Task A_new_process_applies_what_an_older_one_set_aside_without_a_redrive()
    {
        var setup = await postgres.Create();
        await setup.Commit(SoftwareSystem.Create("before"), TenantB);
        var system = SoftwareSystem.Create("later");
        await setup.Commit(system, TenantA);
        await postgres.Execute($$"""UPDATE {{setup.Schema}}.events SET payload = '{"name": 5}' WHERE stream_id = '{{system.Id.Value}}'""");
        ProjectionHost<SystemRow> Host() => new(setup.Store, setup.ReadModels.Store<SystemRow>()) { Quarantine = Quarantine(setup) };
        await setup.CatchUp(Host());
        (await Quarantine(setup).Load("systems", 1, Ct)).ShouldHaveSingleItem();
        await postgres.Execute($$"""UPDATE {{setup.Schema}}.events SET payload = '{"name": "later"}' WHERE stream_id = '{{system.Id.Value}}'""");

        await Host().CatchUp(Ct);

        (await setup.ReadModels.Store<SystemRow>().All(Query(TenantA))).ShouldHaveSingleItem().Name.ShouldBe("later");
        (await Quarantine(setup).Load("systems", 1, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_quarantined_stream_counts_without_a_checkpoint_in_the_schema()
    {
        // search keeps its checkpoint in its own schema or in an engine
        var setup = await postgres.Create();
        await setup.Host<SystemRow>().CatchUp(Ct);
        await Quarantine(setup).Save(new QuarantineEntry("search", 1, new StreamRef(TenantA.Value, SoftwareSystem.StreamType, Guid.NewGuid()), new GlobalPosition(1, 1),
            Guid.NewGuid(), 1, "x", Postgres.Now), Ct);

        (await Quarantine(setup).Count(Ct)).Select(static v => (v.TagValue, v.Value)).ShouldBe([("search", 1), ("systems", 0)]);
    }

    [Fact]
    public async Task Dropping_a_projection_version_drops_its_quarantine()
    {
        var setup = await postgres.Create();
        await setup.Host<SystemRow>().CatchUp(Ct);
        var quarantine = Quarantine(setup);
        QuarantineEntry Entry(int version) => new("old-list", version, new StreamRef(TenantA.Value, SoftwareSystem.StreamType, Guid.NewGuid()), new GlobalPosition(1, 1), Guid.NewGuid(), 1, "x", Postgres.Now);
        await quarantine.Save(Entry(1), Ct);
        await quarantine.Save(Entry(2), Ct);

        await setup.ReadModels.DropVersion("old-list", 1, Ct);

        (await quarantine.Load("old-list", 1, Ct)).ShouldBeEmpty();
        (await quarantine.Load("old-list", 2, Ct)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Quarantines_and_read_tables_that_create_the_checkpoint_table_at_the_same_time_all_succeed()
    {
        var schema = $"quarantine_race_{Environment.ProcessId}";
        await postgres.Execute($"CREATE SCHEMA {schema}");
        await SlowTables(schema, async () =>
        {
            var quarantine = new NpgsqlProjectionQuarantine(postgres.DataSource, schema);
            var saves = Enumerable.Range(0, 3).Select(i => Task.Run(async () => await quarantine.Save(new QuarantineEntry("search", 1,
                new StreamRef(TenantA.Value, SoftwareSystem.StreamType, Guid.NewGuid()), new GlobalPosition(1, 1), Guid.NewGuid(), 1, "x", Postgres.Now), Ct), Ct));

            await Task.WhenAll([.. saves, Task.Run(async () => await new NpgsqlReadModelStore<SystemRow>(postgres.DataSource, Postgres.Json, schema).Prepare(Ct), Ct)]);

            (await quarantine.Load("search", 1, Ct)).Count.ShouldBe(3);
        });
    }

    [Fact]
    public async Task An_erasure_that_creates_the_quarantine_while_a_read_table_is_prepared_succeeds()
    {
        // a database prepared before the table existed, with a version this process does not run
        var setup = await postgres.Create();
        await setup.ReadModels.Store<AuctionRow>().Prepare(Ct);
        await postgres.Execute($"DROP TABLE {setup.Schema}.projection_quarantine");

        await SlowTables(setup.Schema, () => Task.WhenAll(
            Task.Run(async () => await setup.ReadModels.RemoveStreams("auction-list", [2], Auction.StreamType, [new StreamRef(TenantA.Value, Auction.StreamType, Guid.NewGuid())], [], Ct), Ct),
            Task.Run(async () => await setup.ReadModels.Store<DogRow>().Prepare(Ct), Ct)));

        (await postgres.Scalar($"SELECT to_regclass('{setup.Schema}.projection_quarantine') IS NOT NULL")).ShouldBe(true);
    }

    // CREATE TABLE IF NOT EXISTS does not see another session's uncommitted table and then fails on the catalog (23505). The event
    // trigger keeps each table of the schema uncommitted for a moment, so without a lock the sessions always collide.
    private async Task SlowTables(string schema, Func<Task> run)
    {
        await postgres.Execute($"""
            CREATE FUNCTION {schema}.slow_table() RETURNS event_trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF EXISTS (SELECT FROM pg_event_trigger_ddl_commands() WHERE schema_name = '{schema}') THEN PERFORM pg_sleep(0.2); END IF;
            END $$;
            CREATE EVENT TRIGGER {schema}_slow_table ON ddl_command_end WHEN TAG IN ('CREATE TABLE') EXECUTE FUNCTION {schema}.slow_table();
            """);
        try
        {
            await run();
        }
        finally
        {
            await postgres.Execute($"DROP EVENT TRIGGER {schema}_slow_table");
        }
    }

    [Fact]
    public async Task The_quarantine_creates_its_table_when_no_host_did()
    {
        var quarantine = new NpgsqlProjectionQuarantine(postgres.DataSource, $"quarantine_{Environment.ProcessId}");
        (await quarantine.Load("search", 1, Ct)).ShouldBeEmpty();
        (await quarantine.Count(Ct)).ShouldBeEmpty();
        var entry = new QuarantineEntry("search", 1, new StreamRef(TenantA.Value, SoftwareSystem.StreamType, Guid.NewGuid()), new GlobalPosition(7, 8), Guid.NewGuid(), 1, "x", Postgres.Now);

        await quarantine.Save(entry, Ct);
        await quarantine.Save(entry with { From = new GlobalPosition(9, 9), Attempts = 2 }, Ct);

        (await quarantine.Load("search", 1, Ct)).ShouldHaveSingleItem().ShouldBe(entry with { Attempts = 2 });      // the first position stays
        IDeadLetterSource letters = quarantine;
        var id = (await letters.List(new DeadLetterQuery(), Ct)).Items.ShouldHaveSingleItem().Id;
        (await letters.Discard(id, "ops", Ct)).ShouldBeTrue();                         // creates the audit table of a schema without a store
        (await letters.Discard(id, "ops", Ct)).ShouldBeFalse();
        (await letters.List(new DeadLetterQuery(), Ct)).Items.ShouldBeEmpty();
        (await quarantine.Load("search", 1, Ct)).ShouldHaveSingleItem();
        (await quarantine.Release(entry, null, Ct)).ShouldBeTrue();
        (await quarantine.Release(entry, null, Ct)).ShouldBeFalse();
    }

    private static NpgsqlProjectionQuarantine Quarantine(Setup setup) => new(setup.ReadModels.DataSource, setup.Schema);

    private static async Task Eventually(Func<Task<bool>> done)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!await done())
        {
            waited.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
            await Task.Delay(50, Ct);
        }
    }
}
