using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Tarol.Audit.Tests;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.Primitives;
using Tarol.Queries;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Audit.Npgsql.IntegrationTests;

/// <summary>The change log in PostgreSQL (TN-64 AU-B), fed from the Npgsql event store with sealing.</summary>
[Trait("Category", "Integration")]
[Collection(nameof(Postgres))] // not beside NpgsqlItemTests: an open transaction hides the commits of the other one
public sealed class NpgsqlAuditTests(Postgres postgres)
{
    private static readonly DateTimeOffset Start = new(2026, 11, 26, 8, 0, 0, TimeSpan.Zero);
    private static readonly Id<ITenant> TenantA = Id<ITenant>.From(Guid.Parse("0196f000-0000-7000-8000-0000000000aa"));
    private static readonly Id<ITenant> TenantB = Id<ITenant>.From(Guid.Parse("0196f000-0000-7000-8000-0000000000bb"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Setup
    {
        public required string Schema { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required InMemoryKeyStore Keys { get; init; }
        public required EventCodec Codec { get; init; }
        public required NpgsqlAggregateStore Events { get; init; }
        public required NpgsqlAuditStore Store { get; init; }
        public required AuditHost Host { get; init; }
        public required IAuditLog Log { get; init; }

        public OperationContext As(string user, Id<ITenant>? tenant = null) => OperationContext.Start(Actor.User(user), tenant ?? TenantA, Time);

        public async Task Commit(Child child, string user = "anna", Id<ITenant>? tenant = null, string? client = null)
        {
            (await Events.Append(child, child.Version - child.UncommittedChanges.Length, As(user, tenant) with { Client = client }, Option.None, Ct)).IsSuccess.ShouldBeTrue();
            AggregateChanges.Committed(child);
            Time.Advance(TimeSpan.FromMinutes(1));
        }

        public async Task<List<AuditEntry>> All(AuditQuery? query = null, Id<ITenant>? tenant = null)
        {
            await Host.CatchUp(Ct);
            var rows = new List<AuditEntry>();
            for (var q = query ?? new AuditQuery(); ;)
            {
                var page = (await Log.Query(q, As("reader", tenant), Ct)).GetValueOrThrow();
                rows.AddRange(page.Items);
                if (page.Next is null)
                    return rows;
                q = q with { After = page.Next };
            }
        }
    }

    private async Task<Setup> Create(int version = 1, Setup? over = null)
    {
        var time = over?.Time ?? new FakeTimeProvider(Start);
        var schema = over?.Schema ?? postgres.Schema();
        var keys = over?.Keys ?? InMemoryKeyStore.Create(time);
        var codec = over?.Codec ?? new EventCodec(AuditJson.Default.Options).Add<Child>();
        var events = over?.Events ?? new NpgsqlAggregateStore(postgres.DataSource, codec, time, new NpgsqlStoreOptions { Schema = schema, Keys = keys });
        if (over is null)
            await events.EnsureSchema(Ct);
        var store = new NpgsqlAuditStore(postgres.DataSource, schema);
        var host = new AuditHost(new AuditRegistry { Version = version }.Add<Child>(), store, events, codec, keys, time);
        return new Setup { Schema = schema, Time = time, Keys = keys, Codec = codec, Events = events, Store = store, Host = host, Log = AuditLogs.Over(host, keys) };
    }

    [Fact]
    public async Task Rows_hold_before_and_after_sealed_values_open_until_the_subject_is_erased()
    {
        var s = await Create();
        var child = Child.Register(Id<Child>.New(s.Time), "Mia", "Bären");
        await s.Commit(child);
        child.Rename("Mila").ShouldBe(Result.Success());
        child.Move("Bären", Start).ShouldBe(Result.Success());
        await s.Commit(child, "ben");

        var rows = await s.All();
        var stored = await postgres.Scalar($"SELECT string_agg(after, ' ') FROM {s.Schema}.audit_rows_v1 WHERE field = 'firstName'");
        await s.Keys.EraseSubject(TenantA.Value, child.Id.Value, Ct);
        var erased = await s.All(new AuditQuery { Field = "firstName" });

        rows.Select(r => (r.Kind, r.Field, r.Before, r.After, r.Actor.Id)).ShouldBe([
            (AuditKind.Changed, "firstName", "\"Mia\"", "\"Mila\"", "ben"),
            (AuditKind.Changed, null, null, null, "ben"),                                       // moved to the same group
            (AuditKind.Created, "group", null, "\"Bären\"", "anna"),
            (AuditKind.Created, "firstName", null, "\"Mia\"", "anna"),
        ], ignoreOrder: true);
        stored.ShouldBeOfType<string>().ShouldContain("tdp1.");
        stored.ShouldBeOfType<string>().ShouldNotContain("\"Mi");
        erased.Select(r => (r.Before, r.After)).ShouldBe([(null, null), (null, null)]);
    }

    [Fact]
    public async Task Entities_removal_paging_filters_and_tenants_answer_like_the_in_memory_store()
    {
        var s = await Create();
        var child = Child.Register(Id<Child>.New(s.Time), "Mia", "Bären");
        var allergy = child.Note("Nüsse");
        await s.Commit(child);
        allergy.Drop();
        child.Leave().ShouldBe(Result.Success());
        await s.Commit(child);
        for (var i = 0; i < 4; i++)
            await s.Commit(Child.Register(Id<Child>.New(s.Time), $"K{i}", "Füchse"), i % 2 == 0 ? "anna" : "ben");
        await s.Commit(Child.Register(Id<Child>.New(s.Time), "Other", "Wölfe"), tenant: TenantB);

        var all = await s.All(new AuditQuery { Limit = 3 });
        var allergyRows = await s.All(new AuditQuery { Target = allergy.Id.Value });
        var ben = await s.All(new AuditQuery { Actor = "ben", Field = "firstName" });
        var removed = await s.All(new AuditQuery { Kind = AuditKind.Removed });
        var b = await s.All(tenant: TenantB);

        all.Count.ShouldBe(3 + 2 + 8);
        all.Select(r => r.Id).Distinct().Count().ShouldBe(all.Count);
        allergyRows.Select(r => (r.Kind, r.Field, r.After)).ShouldBe([(AuditKind.Removed, null, null), (AuditKind.Created, "substance", "\"Nüsse\"")]);
        ben.Select(r => r.After).ShouldBe(["\"K3\"", "\"K1\""]);
        removed.Select(r => r.Target).ShouldBe([allergy.Id.Value, child.Id.Value], ignoreOrder: true);
        b.Count.ShouldBe(2);
        (await postgres.Scalar($"SELECT count(*) FROM {s.Schema}.audit_values_v1 WHERE target = '{child.Id.Value}'")).ShouldBe(0L);
    }

    [Fact]
    public async Task An_event_without_members_is_one_row_and_a_rebuild_writes_it_again()
    {
        var s = await Create();
        var child = Child.Register(Id<Child>.New(s.Time), "Mia", "Bären");
        await s.Commit(child);
        child.Sleep().ShouldBe(Result.Success());
        await s.Commit(child, "ben");

        var row = (await s.All(new AuditQuery { Actor = "ben" })).ShouldHaveSingleItem();
        (row.Kind, row.Field, row.Before, row.After, row.Event, row.Target).ShouldBe((AuditKind.Changed, null, null, null, "child.fell_asleep", child.Id.Value));

        var rebuilt = await Create(version: 2, over: s);
        (await rebuilt.All(new AuditQuery { Actor = "ben" })).ShouldHaveSingleItem().ShouldBe(row);
    }

    [Fact]
    public async Task Several_targets_paged_give_the_rows_of_the_separate_queries_merged()
    {
        var s = await Create();
        var children = new List<Child>();
        for (var i = 0; i < 3; i++)
        {
            var child = Child.Register(Id<Child>.New(s.Time), $"K{i}", "Bären");
            await s.Commit(child);
            children.Add(child);
        }
        children[0].Rename("Kim").ShouldBe(Result.Success());
        await s.Commit(children[0]);
        Guid[] wanted = [children[0].Id.Value, children[2].Id.Value];

        var together = await s.All(new AuditQuery { Targets = wanted, Limit = 2 });
        var separate = (await s.All(new AuditQuery { Target = wanted[0] })).Concat(await s.All(new AuditQuery { Target = wanted[1] }))
            .OrderByDescending(r => r.At).ThenByDescending(r => r.Id).ToList();

        together.Count.ShouldBe(5);
        together.Select(r => r.Id).ShouldBe(separate.Select(r => r.Id));
        together.ShouldNotContain(r => r.Target == children[1].Id.Value);
    }

    [Fact]
    public async Task Hosts_that_create_the_audit_tables_at_the_same_time_all_succeed()
    {
        // CREATE TABLE IF NOT EXISTS does not see another session's uncommitted table and then fails on the catalog (23505). The
        // event trigger keeps each table of this schema uncommitted for a moment, so without a lock the hosts always collide.
        var schema = postgres.Schema();
        await postgres.Execute($"""
            CREATE SCHEMA {schema};
            CREATE FUNCTION {schema}.slow_table() RETURNS event_trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF EXISTS (SELECT FROM pg_event_trigger_ddl_commands() WHERE schema_name = '{schema}') THEN PERFORM pg_sleep(0.1); END IF;
            END $$;
            CREATE EVENT TRIGGER {schema}_slow_table ON ddl_command_end WHEN TAG IN ('CREATE TABLE') EXECUTE FUNCTION {schema}.slow_table();
            """);
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () => await new NpgsqlAuditStore(postgres.DataSource, schema).Prepare(1, Ct), Ct)));
        }
        finally
        {
            await postgres.Execute($"DROP EVENT TRIGGER {schema}_slow_table");
        }
    }

    [Fact]
    public async Task A_host_that_waited_while_another_one_created_the_schema_succeeds()
    {
        // a session keeps "there is no such schema" in its catalog cache, and waiting for an advisory lock does not refresh it (23505)
        var schema = postgres.Schema();
        await using var db = new NpgsqlSlimDataSourceBuilder(postgres.ConnectionString + ";Maximum Pool Size=1").EnableArrays().Build();
        await new NpgsqlAuditStore(db, schema + "_warm").Prepare(1, Ct);
        await using var pid = db.CreateCommand("SELECT pg_backend_pid()");
        var session = (int)(await pid.ExecuteScalarAsync(Ct))!;
        await using var first = await postgres.DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await first.BeginTransactionAsync(Ct);
        await using (var create = new NpgsqlCommand($"SELECT pg_advisory_xact_lock(hashtext('tarol.read-models:{schema}')); CREATE SCHEMA {schema}", first, transaction))
            await create.ExecuteNonQueryAsync(Ct);

        var second = Task.Run(async () => await new NpgsqlAuditStore(db, schema).Prepare(1, Ct), Ct);
        while (!second.IsCompleted && (long)(await postgres.Scalar($"SELECT count(*) FROM pg_locks WHERE pid = {session} AND locktype = 'advisory' AND NOT granted"))! == 0)
            await Task.Delay(10, Ct);
        second.IsCompleted.ShouldBeFalse();                                                    // it waits for the lock
        await transaction.CommitAsync(Ct);

        await second;
        (await postgres.Scalar($"SELECT to_regclass('{schema}.audit_rows_v1') IS NOT NULL")).ShouldBe(true);
    }

    [Theory]
    [InlineData("client", "item")]
    [InlineData("item")]                                                                      // tables of 0.8.0-beta.15
    public async Task Hosts_that_add_the_later_columns_at_the_same_time_all_succeed(params string[] missing)
    {
        // tables of before the columns: CREATE INDEX IF NOT EXISTS takes a SHARE lock, which every host gets, and ALTER TABLE then waits
        // for the others' (40P01) unless one host at a time prepares
        var schema = postgres.Schema();
        await new NpgsqlAuditStore(postgres.DataSource, schema).Prepare(1, Ct);
        var drop = string.Join(", ", missing.Select(static c => $"DROP COLUMN {c}"));
        await postgres.Execute($"ALTER TABLE {schema}.audit_rows_v1 {drop}; ALTER TABLE {schema}.audit_access {drop}");
        await using var writer = await postgres.DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await writer.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand($"LOCK TABLE {schema}.audit_rows_v1 IN ROW EXCLUSIVE MODE", writer, transaction))
            await hold.ExecuteNonQueryAsync(Ct);

        var hosts = Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(async () => await new NpgsqlAuditStore(postgres.DataSource, schema).Prepare(1, Ct), Ct)));
        while (!hosts.IsCompleted && (long)(await postgres.Scalar($"""
            SELECT count(*) FROM pg_locks WHERE NOT granted
            AND (relation = '{schema}.audit_rows_v1'::regclass OR (locktype = 'advisory' AND objid::bigint = (hashtext('tarol.audit:{schema}')::bigint & 4294967295)))
            """))! < 3)
            await Task.Delay(10, Ct);
        await transaction.RollbackAsync(Ct);                                                   // until here all three wait, so they go on together

        await hosts;
        (await postgres.Scalar($"SELECT count(*) FROM pg_attribute WHERE attrelid IN ('{schema}.audit_rows_v1'::regclass, '{schema}.audit_access'::regclass) AND attname IN ('client', 'item')")).ShouldBe(4L);
    }

    [Fact]
    public async Task A_prepared_change_log_does_not_wait_for_a_read_tables_upgrade()
    {
        // the preparation of a read table holds its lock while it fills a new column from every row
        var schema = postgres.Schema();
        await new NpgsqlAuditStore(postgres.DataSource, schema).Prepare(1, Ct);
        await using var upgrade = await postgres.DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await upgrade.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock(hashtext('tarol.read-models:{schema}')), pg_advisory_xact_lock(hashtext('tarol.audit:{schema}'))", upgrade, transaction))
            await hold.ExecuteNonQueryAsync(Ct);

        await new NpgsqlAuditStore(postgres.DataSource, schema).Prepare(1, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // what is missing is created under the lock
        await postgres.Execute($"DROP INDEX {schema}.audit_access_purge");
        var waits = Task.Run(async () => await new NpgsqlAuditStore(postgres.DataSource, schema).Prepare(1, Ct), Ct);
        (await Task.WhenAny(waits, Task.Delay(500, Ct))).ShouldNotBe(waits);
        await transaction.RollbackAsync(Ct);
        await waits;
        (await postgres.Scalar($"SELECT to_regclass('{schema}.audit_access_purge') IS NOT NULL")).ShouldBe(true);
    }

    [Fact]
    public async Task Several_kinds_give_the_changes_without_reads_and_refusals()
    {
        var s = await Create();
        var child = Child.Register(Id<Child>.New(s.Time), "Mia", "Bären");
        await s.Commit(child);
        child.Rename("Mila").ShouldBe(Result.Success());
        await s.Commit(child);
        await s.Host.CatchUp(Ct);                                                              // creates the tables
        foreach (var kind in new[] { AuditKind.Read, AuditKind.Denied, AuditKind.Denied })
            await s.Store.Record(new AuditEntry(Guid.CreateVersion7(), TenantA.Value, s.Time.GetUtcNow(), kind, Actor.User("nobody"), "Child", child.Id.Value, null, null, null), Ct);

        var changes = await s.All(new AuditQuery { Target = child.Id.Value, Kinds = [AuditKind.Created, AuditKind.Changed, AuditKind.Removed], Limit = 1 });
        var access = await s.All(new AuditQuery { Kinds = [AuditKind.Read, AuditKind.Denied] });
        var none = await s.All(new AuditQuery { Kinds = [AuditKind.Read], Kind = AuditKind.Denied });
        var nul = await s.Log.Query(new AuditQuery { Actor = "a\0" }, s.As("reader"), Ct);

        changes.Select(r => r.Kind).ShouldBe([AuditKind.Changed, AuditKind.Created, AuditKind.Created]);
        access.Count.ShouldBe(3);
        none.ShouldBeEmpty();                                                                  // both must hold
        nul.IsFailure.ShouldBeTrue();                                                          // not a PostgresException (22021)
    }

    [Fact]
    public async Task A_new_version_rebuilds_the_same_rows_and_a_second_runner_cannot_write_a_moved_batch()
    {
        var s = await Create();
        var child = Child.Register(Id<Child>.New(s.Time), "Mia", "Bären");
        await s.Commit(child);
        child.Rename("Mila").ShouldBe(Result.Success());
        await s.Commit(child);
        var first = await s.All();

        var rebuilt = await Create(version: 2, over: s);
        var second = await rebuilt.All();
        var moved = await s.Store.Write(1, new AuditBatch([], new Dictionary<AuditValueKey, string?>(), [], GlobalPosition.Start, GlobalPosition.Start, ProjectionState.Current), Ct);

        second.Select(r => (r.Id, r.Field, r.Before, r.After)).ShouldBe(first.Select(r => (r.Id, r.Field, r.Before, r.After)));
        moved.ShouldBeFalse();                                                                 // the checkpoint is past the start
    }

    [Fact]
    public async Task Reads_and_denials_share_the_list_and_retention_and_tenant_erasure_delete_rows()
    {
        var s = await Create();
        await s.Commit(Child.Register(Id<Child>.New(s.Time), "Mia", "Bären"));
        await s.Host.CatchUp(Ct);
        var old = new AuditEntry(Guid.CreateVersion7(), TenantA.Value, Start.AddDays(-40), AuditKind.Read, Actor.User("anna"), "Child", Guid.CreateVersion7(), null, null, null) { View = "ChildHealth" };
        var denied = old with { Id = Guid.CreateVersion7(), At = Start.AddMinutes(5), Kind = AuditKind.Denied, Code = "Auth.Forbidden", Actor = Actor.User("ben") };
        await s.Store.Record(old, Ct);
        await s.Store.Record(denied, Ct);

        var listed = await s.All();
        var purged = await s.Store.Purge(Start.AddDays(-30), 100, Ct);
        var afterPurge = (await s.All()).Count;
        var forgotten = await s.Store.ForgetTenant(TenantA.Value, Ct);

        listed.First().Kind.ShouldBe(AuditKind.Denied);
        listed.Last().Kind.ShouldBe(AuditKind.Read);
        listed.Count.ShouldBe(4);
        (purged, afterPurge, forgotten).ShouldBe((1, 3, 3));
        (await s.All()).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_current_log_is_not_taken_back_to_building()
    {
        var store = (await Create()).Store;
        await store.Prepare(1, Ct);

        (await store.Write(1, Batch(ProjectionState.Current), Ct)).ShouldBeTrue();
        (await store.Write(1, Batch(ProjectionState.Building), Ct)).ShouldBeFalse();                   // another runner that still builds (queries.md §35)

        (await store.Checkpoint(1, Ct)).State.ShouldBe(ProjectionState.Current);

        static AuditBatch Batch(ProjectionState state) => new([], new Dictionary<AuditValueKey, string?>(), [], GlobalPosition.Start, GlobalPosition.Start, state);
    }

    [Fact]
    public async Task The_application_is_a_column_and_tables_of_before_it_get_it_once()
    {
        var s = await Create();
        var child = Child.Register(Id<Child>.New(s.Time), "Mia", "Bären");
        await s.Commit(child);
        (await s.All()).ShouldAllBe(r => r.Client == null);
        await using (var before = postgres.DataSource.CreateCommand(                      // the tables as a version before the column left them
            $"ALTER TABLE {s.Schema}.audit_rows_v1 DROP COLUMN client; ALTER TABLE {s.Schema}.audit_access DROP COLUMN client"))
            await before.ExecuteNonQueryAsync(Ct);

        var after = await Create(over: s);
        child.Rename("Mila").ShouldBe(Result.Success());
        await after.Commit(child, client: "assistant");

        var rows = await after.All();
        rows.Single(r => r.Kind == AuditKind.Changed).Client.ShouldBe("assistant");
        rows.Where(r => r.Kind == AuditKind.Created).ShouldAllBe(r => r.Client == null);   // the rows of before stay
        await after.Store.Prepare(1, Ct);                                                  // every start prepares again

        // the tables of the release that had the application, but not the item
        await postgres.Execute($"ALTER TABLE {s.Schema}.audit_rows_v1 DROP COLUMN item; ALTER TABLE {s.Schema}.audit_access DROP COLUMN item");
        child.Rename("Milena").ShouldBe(Result.Success());
        await (await Create(over: s)).Commit(child);
        (await (await Create(over: s)).All()).ShouldAllBe(r => r.Item == null);
    }
}
