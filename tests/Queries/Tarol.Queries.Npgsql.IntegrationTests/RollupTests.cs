using Microsoft.Extensions.DependencyInjection;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Queries.Npgsql.IntegrationTests.Setup;

namespace Tarol.Queries.Npgsql.IntegrationTests;

// Tarol Atlas 07 in PostgreSQL: vendors, the estates (systems) that list them, the modules (components) of an estate and the
// cables (links) between modules. Types of their own: the rollup registry is per row type.

/// <summary>A vendor that supplies or supports estates.</summary>
public partial class Vendor : AggregateRoot<Vendor>
{
    public static Vendor Create(string name)
    {
        var vendor = new Vendor(Id<Vendor>.New(Postgres.Now));
        vendor.Raise(new Created(name));
        return vendor;
    }

    public sealed record Created(string Name) : Event;

#pragma warning disable CA1822 // the vendor decides nothing; its event still needs its On handler
    private void On(Created e) { }
#pragma warning restore CA1822
}

/// <summary>A system supported by a list of vendors (a list-of-ids reference).</summary>
public partial class Estate : AggregateRoot<Estate>
{
    public static Estate Create(string name, params Guid[] supportedBy)
    {
        var estate = new Estate(Id<Estate>.New(Postgres.Now));
        estate.Raise(new Created(name, supportedBy));
        return estate;
    }

    public Result Support(params Guid[] supportedBy) => Raise(new SupportChanged(supportedBy));

    public sealed record Created(string Name, Guid[] SupportedBy) : Event;

    public sealed record SupportChanged(Guid[] SupportedBy) : Event;

#pragma warning disable CA1822 // the estate decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(SupportChanged e) { }
#pragma warning restore CA1822
}

/// <summary>A component of an estate: it moves, and it is decommissioned.</summary>
public partial class Service : AggregateRoot<Service>
{
    public static Service Add(string name, Guid estate, params string[] frameworks)
    {
        var module = new Service(Id<Service>.New(Postgres.Now));
        module.Raise(new Added(name, estate, frameworks));
        return module;
    }

    public Result Move(Guid estate) => Raise(new Moved(estate));

    public Result Decommission() => Raise(new Decommissioned());

    public sealed record Added(string Name, Guid Estate, string[] Frameworks) : Event;

    public sealed record Moved(Guid Estate) : Event;

    public sealed record Decommissioned : Event;

#pragma warning disable CA1822 // the module decides nothing; its events still need their On handlers
    private void On(Added e) { }

    private void On(Moved e) { }

    private void On(Decommissioned e) { }
#pragma warning restore CA1822
}

/// <summary>A link from a module that needs another one.</summary>
public partial class Cable : AggregateRoot<Cable>
{
    public static Cable Connect(Guid source, Guid target)
    {
        var cable = new Cable(Id<Cable>.New(Postgres.Now));
        cable.Raise(new Connected(source, target));
        return cable;
    }

    public Result Retarget(Guid target) => Raise(new Retargeted(target));

    public Result Remove() => Raise(new Removed());

    public sealed record Connected(Guid Source, Guid Target) : Event;

    public sealed record Retargeted(Guid Target) : Event;

    public sealed record Removed : Event;

#pragma warning disable CA1822 // the cable decides nothing; its events still need their On handlers
    private void On(Connected e) { }

    private void On(Retargeted e) { }

    private void On(Removed e) { }
#pragma warning restore CA1822
}

/// <summary>Vendors: the estates that list them, counted and collected.</summary>
[Projection("vendors")]
public sealed partial record VendorRow(Guid Id, [Sort] string Name)
{
    [Count<EstateRow>(nameof(EstateRow.SupportedBy))]
    [Sort] public int Supports { get; init; }

    [Collect<EstateRow>(nameof(EstateRow.SupportedBy), nameof(EstateRow.Id))]
    public IReadOnlyList<Guid> Estates { get; init; } = [];

    public static VendorRow When(Vendor.Created e, RecordedEvent r) => new(r.StreamId, e.Name);
}

/// <summary>Estates: their active modules counted, the frameworks of those modules collected.</summary>
[Projection("estates")]
public sealed partial record EstateRow(Guid Id, [Sort] string Name, IReadOnlyList<Guid> SupportedBy)
{
    [Count<ModuleRow>(nameof(ModuleRow.Estate), Where = nameof(ModuleRow.IsActive))]
    [Sort] public int Modules { get; init; }

    [Collect<ModuleRow>(nameof(ModuleRow.Estate), nameof(ModuleRow.Frameworks), Where = nameof(ModuleRow.IsActive))]
    public IReadOnlyList<string> Frameworks { get; init; } = [];

    public static EstateRow When(Estate.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.SupportedBy);

    public EstateRow When(Estate.SupportChanged e) => this with { SupportedBy = e.SupportedBy };
}

/// <summary>Modules: a copy of their estate's name next to the cables' rollups.</summary>
[Projection("modules")]
public sealed partial record ModuleRow(Guid Id, [Sort] string Name, Guid Estate, string[] Frameworks, bool IsActive)
{
    [From<EstateRow>(nameof(Estate), nameof(EstateRow.Name))]
    public string EstateName { get; init; } = "";

    [Collect<CableRow>(nameof(CableRow.Target), nameof(CableRow.Source), Where = nameof(CableRow.IsActive))]
    public IReadOnlyList<Guid> NeededBy { get; init; } = [];

    [Collect<CableRow>(nameof(CableRow.Source), nameof(CableRow.Target), Where = nameof(CableRow.IsActive))]
    public Guid[] Needs { get; init; } = [];

    public static ModuleRow When(Service.Added e, RecordedEvent r) => new(r.StreamId, e.Name, e.Estate, e.Frameworks, true);

    public ModuleRow When(Service.Moved e) => this with { Estate = e.Estate };

    public ModuleRow When(Service.Decommissioned e) => this with { IsActive = false };
}

[Projection("cables")]
public sealed partial record CableRow(Guid Id, Guid Source, Guid Target, bool IsActive)
{
    public static CableRow When(Cable.Connected e, RecordedEvent r) => new(r.StreamId, e.Source, e.Target, true);

    public CableRow When(Cable.Retargeted e) => this with { Target = e.Target };

    public CableRow When(Cable.Removed e) => this with { IsActive = false };
}

/// <summary>Rollups computed in PostgreSQL (Tarol Atlas 07, queries.md §23): the same cases as the in-memory tests.</summary>
[Trait("Category", "Integration")]
public sealed class RollupTests(Postgres postgres)
{
    private static readonly string[] Names = ["a", "b", "c", "d"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The four hosts over one store and one set of read models.</summary>
    private sealed class Catalogue(Setup setup, NpgsqlReadModels models, ProjectionOptions? options = null)
    {
        public Setup Setup { get; } = setup;

        public NpgsqlReadModels Models { get; } = models;

        public ProjectionHost<EstateRow> Estates { get; } = new(setup.Store, models.Store<EstateRow>(), options);

        public ProjectionHost<ModuleRow> Modules { get; } = new(setup.Store, models.Store<ModuleRow>(), options);

        public ProjectionHost<CableRow> Cables { get; } = new(setup.Store, models.Store<CableRow>(), options);

        public ProjectionHost<VendorRow> Vendors { get; } = new(setup.Store, models.Store<VendorRow>(), options);

        public async Task<Catalogue> Given<T>(T aggregate)
            where T : AggregateRoot<T>, IAggregateRoot<T>
        {
            await Setup.Commit(aggregate, TenantA);
            return this;
        }

        /// <summary>Every host past the last commit, in rounds (the modules' copy waits for the estates).</summary>
        public async Task CatchUp()
        {
            for (var round = 0; round < 3; round++)
                foreach (var host in new ProjectionHost[] { Estates, Modules, Cables, Vendors })
                    await Setup.CatchUp(host);
        }

        public async Task<EstateRow> Estate(Estate estate) => await Row(Models.Store<EstateRow>(), estate.Id.Value);

        public async Task<ModuleRow> Service(Service module) => await Row(Models.Store<ModuleRow>(), module.Id.Value);

        public async Task<VendorRow> Vendor(Vendor vendor) => await Row(Models.Store<VendorRow>(), vendor.Id.Value);

        private static async Task<TRow> Row<TRow>(IReadModelStore<TRow> store, Guid id)
            where TRow : class, IProjection<TRow>
            => (await store.Find(new RowKey(TenantA.Value, id), Ct)).ShouldNotBeNull().Row;
    }

    [Fact]
    public async Task Adding_decommissioning_and_moving_modules_change_the_count_and_the_list()
    {
        var setup = await postgres.Create();
        var catalogue = new Catalogue(setup, setup.ReadModels);
        var shop = Estate.Create("Webshop");
        var crm = Estate.Create("CRM");
        await catalogue.Given(shop);
        await catalogue.Given(crm);
        var api = Service.Add("shop-api", shop.Id.Value, "dotnet 8", "postgres 17");
        var ui = Service.Add("shop-ui", shop.Id.Value, "svelte 5", "dotnet 8");
        await catalogue.Given(api);
        await catalogue.Given(ui);
        await catalogue.CatchUp();

        Shown(await catalogue.Estate(shop)).ShouldBe("Webshop 2 [dotnet 8, postgres 17, svelte 5]");
        Shown(await catalogue.Estate(crm)).ShouldBe("CRM 0 []");
        var table = $"{setup.Schema}.rm_estates_v1";
        (await postgres.Scalar($"SELECT count(*) FROM {table} WHERE modules = 2 AND frameworks = ARRAY['dotnet 8','postgres 17','svelte 5'] AND (doc->>'modules')::int = 2"))
            .ShouldBe(1L);                                                                         // column and document agree
        (await postgres.Scalar($"SELECT indexdef FROM pg_indexes WHERE schemaname = '{setup.Schema}' AND indexname = 'rm_modules_v1_ref_estate'"))
            .ShouldBe($"CREATE INDEX rm_modules_v1_ref_estate ON {setup.Schema}.rm_modules_v1 USING btree (tenant, estate)");

        ui.Decommission().IsSuccess.ShouldBeTrue();
        await catalogue.Given(ui);
        await catalogue.CatchUp();
        Shown(await catalogue.Estate(shop)).ShouldBe("Webshop 1 [dotnet 8, postgres 17]");

        api.Move(crm.Id.Value).IsSuccess.ShouldBeTrue();
        await catalogue.Given(api);
        await catalogue.CatchUp();
        Shown(await catalogue.Estate(shop)).ShouldBe("Webshop 0 []");
        Shown(await catalogue.Estate(crm)).ShouldBe("CRM 1 [dotnet 8, postgres 17]");
        (await catalogue.Service(api)).EstateName.ShouldBe("CRM");
    }

    [Fact]
    public async Task A_module_added_before_its_estate_is_counted_once_the_estate_row_is_written()
    {
        var setup = await postgres.Create();
        var catalogue = new Catalogue(setup, setup.ReadModels);
        var crm = Estate.Create("CRM");
        var api = Service.Add("crm-api", crm.Id.Value, "java 21");
        await catalogue.Given(api);
        await catalogue.CatchUp();

        await catalogue.Given(crm);
        await catalogue.CatchUp();

        Shown(await catalogue.Estate(crm)).ShouldBe("CRM 1 [java 21]");
    }

    [Fact]
    public async Task Erasing_a_module_removes_it_from_its_estates_rollups()
    {
        var setup = await postgres.Create();
        var catalogue = new Catalogue(setup, setup.ReadModels);
        var shop = Estate.Create("Webshop");
        var api = Service.Add("api", shop.Id.Value, "go 1");
        var ui = Service.Add("ui", shop.Id.Value, "elm 0");
        await catalogue.Given(shop);
        await catalogue.Given(api);
        await catalogue.Given(ui);
        await catalogue.CatchUp();
        var services = new ServiceCollection()
            .AddSingleton<IReadModels>(setup.ReadModels)
            .AddSingleton<IDataProtectionStore>(setup.Store)
            .BuildServiceProvider();
        var eraser = new ProjectionEraser<ModuleRow>(services);

        await eraser.Deleted([new StreamRef(TenantA.Value, Projections.StreamTypeOf<Service>(), ui.Id.Value)], Ct);
        Shown(await catalogue.Estate(shop)).ShouldBe("Webshop 1 [go 1]");

        await eraser.Forget(TenantA.Value, Guid.NewGuid(), [new StreamRef(TenantA.Value, Projections.StreamTypeOf<Service>(), api.Id.Value)], Ct);
        Shown(await catalogue.Estate(shop)).ShouldBe("Webshop 1 [go 1]");
    }

    [Fact]
    public async Task A_cable_whose_target_changes_moves_between_the_modules_lists()
    {
        var setup = await postgres.Create();
        var catalogue = new Catalogue(setup, setup.ReadModels);
        var shop = Estate.Create("Webshop");
        var api = Service.Add("api", shop.Id.Value);
        var crm = Service.Add("crm", shop.Id.Value);
        var erp = Service.Add("erp", shop.Id.Value);
        var cable = Cable.Connect(api.Id.Value, crm.Id.Value);
        foreach (var module in new[] { api, crm, erp })
            await catalogue.Given(module);
        await catalogue.Given(shop);
        await catalogue.Given(cable);
        await catalogue.CatchUp();
        (await catalogue.Service(crm)).NeededBy.ShouldBe([api.Id.Value]);
        (await catalogue.Service(api)).Needs.ShouldBe([crm.Id.Value]);

        cable.Retarget(erp.Id.Value).IsSuccess.ShouldBeTrue();
        await catalogue.Given(cable);
        await catalogue.CatchUp();
        (await catalogue.Service(crm)).NeededBy.ShouldBeEmpty();
        (await catalogue.Service(erp)).NeededBy.ShouldBe([api.Id.Value]);
        (await catalogue.Service(api)).Needs.ShouldBe([erp.Id.Value]);

        cable.Remove().IsSuccess.ShouldBeTrue();
        await catalogue.Given(cable);
        await catalogue.CatchUp();
        (await catalogue.Service(erp)).NeededBy.ShouldBeEmpty();
        (await catalogue.Service(api)).Needs.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_list_of_ids_that_drops_an_id_leaves_that_vendors_rollups()
    {
        var setup = await postgres.Create();
        var catalogue = new Catalogue(setup, setup.ReadModels);
        var acme = Vendor.Create("Acme");
        var initech = Vendor.Create("Initech");
        await catalogue.Given(acme);
        await catalogue.Given(initech);
        var shop = Estate.Create("Webshop", acme.Id.Value, initech.Id.Value, acme.Id.Value);           // listed twice: counted once
        var crm = Estate.Create("CRM", acme.Id.Value);
        await catalogue.Given(shop);
        await catalogue.Given(crm);
        await catalogue.CatchUp();
        (await catalogue.Vendor(acme)).Supports.ShouldBe(2);
        (await catalogue.Vendor(acme)).Estates.ShouldBe(Sorted(shop.Id.Value, crm.Id.Value));
        (await catalogue.Vendor(initech)).Estates.ShouldBe([shop.Id.Value]);

        shop.Support(initech.Id.Value).IsSuccess.ShouldBeTrue();
        await catalogue.Given(shop);
        await catalogue.CatchUp();

        (await catalogue.Vendor(acme)).Supports.ShouldBe(1);
        (await catalogue.Vendor(acme)).Estates.ShouldBe([crm.Id.Value]);
        (await catalogue.Vendor(initech)).Supports.ShouldBe(1);
    }

    [Fact]
    public async Task Hosts_that_prepare_the_same_rollups_at_the_same_time_all_succeed()
    {
        // CREATE INDEX IF NOT EXISTS does not see another session's uncommitted index and then fails on the catalog (23505). The
        // event trigger keeps each index of this schema uncommitted for a moment, so without a lock the hosts always collide.
        var setup = await postgres.Create();
        var schema = setup.Schema;
        await setup.ReadModels.Store<ModuleRow>().Prepare(Ct);
        await postgres.Execute($"""
            CREATE FUNCTION {schema}.slow_index() RETURNS event_trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF EXISTS (SELECT FROM pg_event_trigger_ddl_commands() WHERE schema_name = '{schema}') THEN PERFORM pg_sleep(0.2); END IF;
            END $$;
            CREATE EVENT TRIGGER {schema}_slow_index ON ddl_command_end WHEN TAG IN ('CREATE INDEX') EXECUTE FUNCTION {schema}.slow_index();
            """);
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () => await setup.ReadModels.Store<EstateRow>().Prepare(Ct), Ct)));
        }
        finally
        {
            await postgres.Execute($"DROP EVENT TRIGGER {schema}_slow_index");
        }
    }

    [Fact]
    public async Task Both_sides_written_at_the_same_time_end_with_the_rollups_of_the_final_rows()
    {
        // the estates' writes read the modules table while the modules' writes recompute the estates: the advisory lock orders them
        var setup = await postgres.Create();
        var catalogue = new Catalogue(setup, setup.ReadModels, new ProjectionOptions { Batch = 1 });
        var estates = Enumerable.Range(0, 4).Select(i => Estate.Create($"e{i}")).ToList();
        var modules = new List<Service>();
        for (var i = 0; i < 40; i++)
        {
            if (i < estates.Count)
                await catalogue.Given(estates[i]);
            var module = Service.Add($"m{i}", estates[i % estates.Count].Id.Value, $"f{i % 3}");
            modules.Add(module);
            await catalogue.Given(module);
            if (i % 5 == 4)
            {
                modules[i - 2].Move(estates[(i + 1) % estates.Count].Id.Value).IsSuccess.ShouldBeTrue();
                await catalogue.Given(modules[i - 2]);
                estates[i % estates.Count].Support(Guid.NewGuid()).IsSuccess.ShouldBeTrue();
                await catalogue.Given(estates[i % estates.Count]);
            }
        }

        await Task.WhenAll(Task.Run(() => setup.CatchUp(catalogue.Estates), Ct), Task.Run(() => setup.CatchUp(catalogue.Modules), Ct));
        await catalogue.CatchUp();

        var rows = await setup.ReadModels.Store<ModuleRow>().All(Query(TenantA));
        foreach (var estate in estates)
        {
            var mine = rows.Where(r => r.Estate == estate.Id.Value).ToList();
            var row = await catalogue.Estate(estate);
            row.Modules.ShouldBe(mine.Count, row.Name);
            row.Frameworks.ShouldBe([.. mine.SelectMany(r => r.Frameworks).Distinct().Order(StringComparer.Ordinal)], row.Name);
        }
    }

    [Fact]
    public async Task An_estate_written_while_a_module_write_is_uncommitted_waits_for_it()
    {
        // the window of a lost update: the module's transaction has recomputed (no estate row yet) but not committed, and the
        // estate's write computes its count now, without the uncommitted module. The rollup lock makes the estate's write wait.
        var setup = await postgres.Create();
        var catalogue = new Catalogue(setup, setup.ReadModels);
        var shop = Estate.Create("Webshop");
        await catalogue.Given(Service.Add("api", shop.Id.Value));
        await setup.CatchUp(catalogue.Estates);                                                   // past the module: its copy may read it
        await setup.ReadModels.Store<ModuleRow>().Prepare(Ct);
        await catalogue.Given(shop);
        var key = Random.Shared.Next(1, int.MaxValue);
        await postgres.Execute($"""
            CREATE FUNCTION {setup.Schema}.hold() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_advisory_lock({key}); PERFORM pg_advisory_unlock({key}); RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER hold AFTER INSERT ON {setup.Schema}.rm_modules_v1
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {setup.Schema}.hold();
            """);
        await using var holder = await postgres.DataSource.OpenConnectionAsync(Ct);
        await using (var hold = new global::Npgsql.NpgsqlCommand($"SELECT pg_advisory_lock({key})", holder))
            await hold.ExecuteScalarAsync(Ct);

        var modules = Task.Run(() => catalogue.Modules.RunOnce(Ct), Ct);                       // blocks at its commit
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while ((long)(await postgres.Scalar($"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND classid = 0 AND objid = {key} AND NOT granted"))! == 0)
        {
            waited.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
            await Task.Delay(10, Ct);
        }
        var estates = Task.Run(() => setup.CatchUp(catalogue.Estates), Ct);
        await Task.WhenAny(estates, Task.Delay(500, Ct));
        await using (var release = new global::Npgsql.NpgsqlCommand($"SELECT pg_advisory_unlock({key})", holder))
            await release.ExecuteScalarAsync(Ct);
        (await modules).ShouldBe(1);
        await estates;

        Shown(await catalogue.Estate(shop)).ShouldBe("Webshop 1 []");
    }

    [Fact]
    public async Task A_rollup_column_filters_and_sorts_in_SQL_like_the_in_memory_store()
    {
        var setup = await postgres.Create();
        var catalogue = new Catalogue(setup, setup.ReadModels);
        var estates = Names.Select(n => Estate.Create(n)).ToList();
        foreach (var estate in estates)
            await catalogue.Given(estate);
        foreach (var (estate, count) in estates.Zip([2, 0, 3, 0]))
            for (var i = 0; i < count; i++)
                await catalogue.Given(Service.Add($"{estate.Id.Value}-{i}", estate.Id.Value, i == 0 ? "go 1" : "rust 1"));
        await catalogue.CatchUp();
        var memory = ProjectionTest<EstateRow>.Over(setup.Store);
        await memory.CatchUp();
        var store = setup.ReadModels.Store<EstateRow>();
        ListQuery[] queries =
        [
            Query(TenantA) with { Filters = [new ColumnFilter("modules", 0)], Sort = "name" },
            Query(TenantA) with { Sort = "modules", Descending = true, Limit = 2 },
            Query(TenantA) with { Sort = "modules", Limit = 3 },
            Query(TenantA) with { Ranges = [new RangeFilter("modules", RangeBound.AtLeast, 1)], Sort = "name" },
            Query(TenantA) with { Sets = [SetFilter.Of("frameworks", ["rust 1"])], Sort = "name" },
        ];

        foreach (var query in queries)
            Shown(await store.All(query)).ShouldBe(Shown(await memory.ReadModels.All(query)), query.ToString());
        (await store.All(queries[0])).Select(r => r.Name).ShouldBe(["b", "d"]);
        (await store.All(queries[1])).Select(r => r.Modules).ShouldBe([3, 2, 0, 0]);
        (await store.All(queries[4])).Select(r => r.Name).ShouldBe(["a", "c"]);
    }

    [Fact]
    public async Task Rebuilding_the_referenced_projection_while_the_referencing_one_is_current_gives_the_same_rows()
    {
        var setup = await postgres.Create();
        var catalogue = await History(setup);

        // a second set of read models over the same events: estates and cables current, then the modules rebuilt alone
        var rebuild = new Catalogue(setup, new NpgsqlReadModels(postgres.DataSource, Postgres.Json, setup.Schema + "_r"), new ProjectionOptions { Batch = 2 });
        await setup.CatchUp(rebuild.Estates);
        await setup.CatchUp(rebuild.Cables);
        var (erp, api) = (await IdOf(setup.ReadModels, "erp"), await IdOf(setup.ReadModels, "api"));
        var first = true;
        while (await rebuild.Modules.RunOnce(Ct) > 0)
        {
            if (!first)
                continue;
            first = false;
            await catalogue.Given(Cable.Connect(erp, api));                                         // a cable written in the middle of the rebuild
            await setup.CatchUp(rebuild.Cables);
            await setup.CatchUp(rebuild.Estates);
        }
        await catalogue.CatchUp();
        await rebuild.CatchUp();

        (await Rows<ModuleRow>(rebuild.Models)).ShouldBe(await Rows<ModuleRow>(setup.ReadModels));
        (await Rows<EstateRow>(rebuild.Models)).ShouldBe(await Rows<EstateRow>(setup.ReadModels));
        (await setup.ReadModels.Store<ModuleRow>().Find(new RowKey(TenantA.Value, api), Ct)).ShouldNotBeNull().Row.NeededBy.ShouldBe([erp]);
    }

    [Fact]
    public async Task Rebuilding_the_referencing_projection_while_the_referenced_one_is_current_gives_the_same_rows()
    {
        var setup = await postgres.Create();
        await History(setup);

        var rebuild = new Catalogue(setup, new NpgsqlReadModels(postgres.DataSource, Postgres.Json, setup.Schema + "_r"), new ProjectionOptions { Batch = 2 });
        await setup.CatchUp(rebuild.Estates);
        await setup.CatchUp(rebuild.Modules);
        (await rebuild.Models.Store<ModuleRow>().All(Query(TenantA))).ShouldAllBe(r => r.NeededBy.Count == 0);
        await setup.CatchUp(rebuild.Cables);

        (await Rows<ModuleRow>(rebuild.Models)).ShouldBe(await Rows<ModuleRow>(setup.ReadModels));
        (await setup.ReadModels.Store<ModuleRow>().All(Query(TenantA))).ShouldContain(r => r.NeededBy.Count > 0);
    }

    [Fact]
    public async Task A_referencing_projection_that_becomes_current_recomputes_every_rollup_over_it()
    {
        var setup = await postgres.Create();
        await History(setup);
        var models = new NpgsqlReadModels(postgres.DataSource, Postgres.Json, setup.Schema + "_r");
        var rebuild = new Catalogue(setup, models);
        await setup.CatchUp(rebuild.Estates);
        await setup.CatchUp(rebuild.Modules);

        // one batch of exactly every event stays building; its writes leave the modules stale (as an old writer's would) ...
        var events = 0;
        await foreach (var _ in setup.Store.ReadAll(GlobalPosition.Start, 10_000, Ct))
            events++;
        var store = models.Typed<CableRow>();
        var cables = new ProjectionHost<CableRow>(setup.Store, store, new ProjectionOptions { Batch = events });
        store.SkipDependents = true;
        (await cables.RunOnce(Ct)).ShouldBe(events);
        cables.State.ShouldBe(ProjectionState.Building);
        store.SkipDependents = false;
        (await Rows<ModuleRow>(models)).ShouldNotBe(await Rows<ModuleRow>(setup.ReadModels));

        // ... and the batch that makes the cables current recomputes every module's rollups
        (await cables.RunOnce(Ct)).ShouldBe(0);
        cables.State.ShouldBe(ProjectionState.Current);
        (await Rows<ModuleRow>(models)).ShouldBe(await Rows<ModuleRow>(setup.ReadModels));
    }

    [Fact]
    public async Task Without_the_recompute_the_rollups_go_stale()
    {
        var setup = await postgres.Create();
        var catalogue = new Catalogue(setup, setup.ReadModels);
        var shop = Estate.Create("Webshop");
        var api = Service.Add("api", shop.Id.Value);
        await catalogue.Given(shop);
        await catalogue.Given(api);
        await catalogue.CatchUp();
        (await catalogue.Estate(shop)).Modules.ShouldBe(1);
        setup.ReadModels.Typed<ModuleRow>().SkipDependents = true;

        api.Decommission().IsSuccess.ShouldBeTrue();
        await catalogue.Given(api);
        await catalogue.CatchUp();

        (await catalogue.Estate(shop)).Modules.ShouldBe(1);
    }

    [Fact]
    public async Task A_list_with_rollups_is_building_while_the_referencing_projection_builds()
    {
        var setup = await postgres.Create();
        var catalogue = new Catalogue(setup, setup.ReadModels);
        var shop = Estate.Create("Webshop");
        await catalogue.Given(shop);
        await catalogue.Given(Service.Add("api", shop.Id.Value));
        await setup.CatchUp(catalogue.Estates);
        await setup.ReadModels.Store<ModuleRow>().Prepare(Ct);                                    // the table and its checkpoint (building)

        await using (var positions = new NpgsqlProjectionPositions(postgres.DataSource, setup.Schema))
        {
            (await setup.ReadModels.Store<EstateRow>().Checkpoint(Ct)).State.ShouldBe(ProjectionState.Current);
            (await positions.Checkpoint<EstateRow>(Ct)).State.ShouldBe(ProjectionState.Building);
        }

        await catalogue.CatchUp();
        await using (var positions = new NpgsqlProjectionPositions(postgres.DataSource, setup.Schema))
        {
            (await positions.Checkpoint<EstateRow>(Ct)).State.ShouldBe(ProjectionState.Current);
            (await positions.Checkpoint<CableRow>(Ct)).State.ShouldBe(ProjectionState.Current);
        }
    }

    /// <summary>Modules moved and decommissioned, cables retargeted and removed: every host current.</summary>
    private static async Task<Catalogue> History(Setup setup)
    {
        var catalogue = new Catalogue(setup, setup.ReadModels, new ProjectionOptions { Batch = 2 });
        var shop = Estate.Create("Webshop");
        var crm = Estate.Create("CRM");
        var modules = new[] { ("api", shop, "dotnet 8"), ("ui", shop, "svelte 5"), ("crm", crm, "java 21"), ("erp", crm, "java 17") }
            .Select(p => Service.Add(p.Item1, p.Item2.Id.Value, p.Item3)).ToList();
        var early = Cable.Connect(modules[0].Id.Value, modules[2].Id.Value);
        await catalogue.Given(early);
        await catalogue.Given(shop);
        await catalogue.Given(crm);
        foreach (var module in modules)
            await catalogue.Given(module);
        var other = Cable.Connect(modules[1].Id.Value, modules[0].Id.Value);
        await catalogue.Given(other);
        await catalogue.CatchUp();
        modules[1].Move(crm.Id.Value).IsSuccess.ShouldBeTrue();
        modules[3].Decommission().IsSuccess.ShouldBeTrue();
        early.Retarget(modules[3].Id.Value).IsSuccess.ShouldBeTrue();
        other.Remove().IsSuccess.ShouldBeTrue();
        await catalogue.Given(modules[1]);
        await catalogue.Given(early);
        await catalogue.Given(modules[3]);
        await catalogue.Given(other);
        await catalogue.Given(Cable.Connect(modules[2].Id.Value, modules[1].Id.Value));
        await catalogue.CatchUp();
        return catalogue;
    }

    private static Guid[] Sorted(params Guid[] ids) => [.. ids.Order(Comparer<Guid>.Create(ColumnValues.CompareIds))];

    private static async Task<Guid> IdOf(NpgsqlReadModels models, string name)
        => (await models.Store<ModuleRow>().All(Query(TenantA))).Single(r => r.Name == name).Id;

    private static string Shown(EstateRow row) => $"{row.Name} {row.Modules} [{string.Join(", ", row.Frameworks)}]";

    private static List<string> Shown(List<EstateRow> rows) => [.. rows.Select(Shown)];

    /// <summary>Every row of the tenant with its column values (the records hold lists, so their equality is by reference).</summary>
    private static async Task<List<string>> Rows<TRow>(NpgsqlReadModels models)
        where TRow : class, IProjection<TRow>
    {
        var store = models.Store<TRow>();
        var rows = new List<string>();
        foreach (var row in await store.All(Query(TenantA)))
            rows.Add(string.Join("; ", TRow.Columns.Select(c => $"{c.Name}={Text(c.Value(row))}")));
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private static string Text(object? value) => value is System.Collections.IEnumerable items and not string
        ? "[" + string.Join(", ", items.Cast<object>()) + "]"
        : value?.ToString() ?? "null";
}
