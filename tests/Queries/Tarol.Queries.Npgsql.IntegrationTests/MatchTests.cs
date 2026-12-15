using System.Globalization;
using Tarol.Primitives;
using Tarol.Queries.Tests.Match;
using static Tarol.Queries.Npgsql.IntegrationTests.Setup;

namespace Tarol.Queries.Npgsql.IntegrationTests;

/// <summary>
/// A rollup matched by the row's own columns and a rollup over a rollup computed in PostgreSQL (Tarol Atlas suggestion 55,
/// queries.md §29): the cases of the in-memory MatchTests, and rebuilds against incremental updates.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MatchTests(Postgres postgres)
{
    private static readonly Guid Cold = Guid.Parse("0196f000-0000-7000-8000-0000000000c1");
    private static readonly Guid Hall = Guid.Parse("0196f000-0000-7000-8000-0000000000c2");
    private static readonly Guid Hamburg = Guid.Parse("0196f000-0000-7000-8000-0000000000d1");
    private static readonly Guid Berlin = Guid.Parse("0196f000-0000-7000-8000-0000000000d2");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class World(Setup setup, NpgsqlReadModels models, ProjectionOptions? options = null)
    {
        public Setup Setup { get; } = setup;

        public NpgsqlReadModels Models { get; } = models;

        public ProjectionHost<ErrandRow> Errands { get; } = new(setup.Store, models.Store<ErrandRow>(), options);

        public ProjectionHost<CellNeedRow> Needs { get; } = new(setup.Store, models.Store<CellNeedRow>(), options);

        public ProjectionHost<CellRow> Cells { get; } = new(setup.Store, models.Store<CellRow>(), options);

        public ProjectionHost<UnitNeedRow> UnitNeeds { get; } = new(setup.Store, models.Store<UnitNeedRow>(), options);

        public ProjectionHost<AppletRow> Applets { get; } = new(setup.Store, models.Store<AppletRow>(), options);

        public ProjectionHost<UnitRow> Units { get; } = new(setup.Store, models.Store<UnitRow>(), options);

        public ProjectionHost<MachineRow> Machines { get; } = new(setup.Store, models.Store<MachineRow>(), options);

        public ProjectionHost[] All => [Errands, Needs, Cells, UnitNeeds, Applets, Units, Machines];

        public async Task<World> Given<T>(params T[] aggregates)
            where T : AggregateRoot<T>, IAggregateRoot<T>
        {
            foreach (var aggregate in aggregates)
                await Setup.Commit(aggregate, TenantA);
            return this;
        }

        public async Task CatchUp(params ProjectionHost[] hosts)
        {
            var running = hosts.Length == 0 ? All : hosts;
            for (var round = 0; round < 2; round++)
                foreach (var host in running)
                    await Setup.CatchUp(host);
        }

        public async Task<CellRow> Cell(Cell cell) => (await Models.Store<CellRow>().Find(new RowKey(TenantA.Value, cell.Id.Value), Ct)).ShouldNotBeNull().Row;

        public async Task<MachineRow> Machine(Machine machine) => (await Models.Store<MachineRow>().Find(new RowKey(TenantA.Value, machine.Id.Value), Ct)).ShouldNotBeNull().Row;

        public async Task<UnitRow> Unit(Unit unit) => (await Models.Store<UnitRow>().Find(new RowKey(TenantA.Value, unit.Id.Value), Ct)).ShouldNotBeNull().Row;

        public async Task<CellNeedRow> Need(CellNeed need) => (await Models.Store<CellNeedRow>().Find(new RowKey(TenantA.Value, need.Id.Value), Ct)).ShouldNotBeNull().Row;

        public async Task<string> Shown(Cell cell) => Show(await Cell(cell));
    }

    /// <summary>A hall at Hamburg holding a cold room, a cold room in Berlin, and a hall in Berlin holding nothing.</summary>
    private sealed record Rooms(Cell HamburgHall, Cell HamburgCold, Cell BerlinCold, Cell BerlinHall)
    {
        public static Rooms Create()
        {
            var hall = Tarol.Queries.Tests.Match.Cell.Create("hamburg-hall", Hall, Hamburg);
            return new Rooms(hall, Tarol.Queries.Tests.Match.Cell.Create("hamburg-cold", Cold, Hamburg, hall.Id.Value),
                Tarol.Queries.Tests.Match.Cell.Create("berlin-cold", Cold, Berlin), Tarol.Queries.Tests.Match.Cell.Create("berlin-hall", Hall, Berlin));
        }

        public Cell[] All => [HamburgHall, HamburgCold, BerlinCold, BerlinHall];
    }

    [Fact]
    public async Task A_cell_earns_the_tier_its_kind_is_needed_at_by_an_active_errand_at_its_site_in_SQL()
    {
        var setup = await postgres.Create();
        var world = new World(setup, setup.ReadModels);
        var rooms = Rooms.Create();
        var errand = Errand.Create(Hamburg);
        await world.Given(rooms.All);
        await world.Given(errand);
        await world.Given(CellNeed.Create(errand.Id.Value, Cold, Tier.High));
        await world.CatchUp();

        (await world.Shown(rooms.HamburgCold)).ShouldBe("hamburg-cold: earned=High own=High needs=1");
        (await world.Shown(rooms.HamburgHall)).ShouldBe("hamburg-hall: earned=High own=null needs=0");
        (await world.Shown(rooms.BerlinCold)).ShouldBe("berlin-cold: earned=null own=null needs=1");
        (await world.Shown(rooms.BerlinHall)).ShouldBe("berlin-hall: earned=null own=null needs=0");
        (await world.Models.Store<CellRow>().All(Query(TenantA) with { Filters = [new ColumnFilter("highest", Tier.High)], Sort = "name" }))
            .Select(r => r.Name).ShouldBe(["hamburg-cold", "hamburg-hall"]);                         // a computed column over two rollups, filtered in SQL
        var table = $"{setup.Schema}.rm_cells_v1";
        (await postgres.Scalar($"SELECT count(*) FROM {table} WHERE earned = 2 AND (doc->>'earned') = '2' AND name = 'hamburg-hall'")).ShouldBe(1L);   // column and document agree
        (await postgres.Scalar($"SELECT count(*) FROM pg_indexes WHERE schemaname = '{setup.Schema}' AND indexname = 'rm_cells_v1_on_kind'")).ShouldBe(1L);
        (await postgres.Scalar($"SELECT count(*) FROM pg_indexes WHERE schemaname = '{setup.Schema}' AND indexname = 'rm_cell_needs_v1_on_errand'")).ShouldBe(1L);
    }

    [Fact]
    public async Task A_need_rerated_retyped_or_dropped_recomputes_the_cells_of_its_old_and_new_kind_in_SQL()
    {
        var setup = await postgres.Create();
        var world = new World(setup, setup.ReadModels);
        var rooms = Rooms.Create();
        var errand = Errand.Create(Hamburg, Berlin);
        var need = CellNeed.Create(errand.Id.Value, Cold, Tier.Mid);
        await world.Given(rooms.All);
        await world.Given(errand);
        await world.Given(need);
        await world.CatchUp();
        (await world.Cell(rooms.BerlinCold)).Earned.ShouldBe(Tier.Mid);

        need.Rate(Tier.Top).IsSuccess.ShouldBeTrue();
        await world.Given(need);
        await world.CatchUp();
        foreach (var cell in rooms.All.Take(3))
            (await world.Cell(cell)).Earned.ShouldBe(Tier.Top);

        need.Retype(Hall).IsSuccess.ShouldBeTrue();
        await world.Given(need);
        await world.CatchUp();
        (await world.Shown(rooms.HamburgCold)).ShouldBe("hamburg-cold: earned=null own=null needs=0");
        (await world.Shown(rooms.BerlinCold)).ShouldBe("berlin-cold: earned=null own=null needs=0");
        (await world.Shown(rooms.HamburgHall)).ShouldBe("hamburg-hall: earned=Top own=Top needs=1");
        (await world.Shown(rooms.BerlinHall)).ShouldBe("berlin-hall: earned=Top own=Top needs=1");

        need.Drop().IsSuccess.ShouldBeTrue();
        await world.Given(need);
        await world.CatchUp();
        foreach (var cell in rooms.All)
            (await world.Cell(cell)).Earned.ShouldBeNull();
    }

    [Fact]
    public async Task A_cell_retyped_relocated_or_moved_is_matched_by_its_new_values_in_SQL()
    {
        var setup = await postgres.Create();
        var world = new World(setup, setup.ReadModels);
        var rooms = Rooms.Create();
        var errand = Errand.Create(Berlin);
        await world.Given(rooms.All);
        await world.Given(errand);
        await world.Given(CellNeed.Create(errand.Id.Value, Cold, Tier.High));
        await world.CatchUp();
        (await world.Cell(rooms.HamburgCold)).Earned.ShouldBeNull();

        rooms.HamburgCold.Relocate(Berlin).IsSuccess.ShouldBeTrue();
        await world.Given(rooms.HamburgCold);
        await world.CatchUp();
        (await world.Shown(rooms.HamburgCold)).ShouldBe("hamburg-cold: earned=High own=High needs=1");
        (await world.Cell(rooms.HamburgHall)).Earned.ShouldBe(Tier.High);

        rooms.HamburgCold.Retype(Hall).IsSuccess.ShouldBeTrue();
        await world.Given(rooms.HamburgCold);
        await world.CatchUp();
        (await world.Shown(rooms.HamburgCold)).ShouldBe("hamburg-cold: earned=null own=null needs=0");
        (await world.Cell(rooms.HamburgHall)).Earned.ShouldBeNull();

        rooms.BerlinCold.Move(rooms.BerlinHall.Id.Value).IsSuccess.ShouldBeTrue();
        await world.Given(rooms.BerlinCold);
        await world.CatchUp();
        (await world.Cell(rooms.BerlinHall)).Earned.ShouldBe(Tier.High);
        rooms.BerlinCold.Retire().IsSuccess.ShouldBeTrue();
        await world.Given(rooms.BerlinCold);
        await world.CatchUp();
        (await world.Cell(rooms.BerlinHall)).Earned.ShouldBeNull();
        (await world.Cell(rooms.BerlinCold)).Earned.ShouldBe(Tier.High);
    }

    [Fact]
    public async Task An_errand_placed_elsewhere_or_stopped_reaches_the_cells_through_the_needs_collected_sites_in_SQL()
    {
        var setup = await postgres.Create();
        var world = new World(setup, setup.ReadModels);
        var rooms = Rooms.Create();
        var errand = Errand.Create(Hamburg);
        var need = CellNeed.Create(errand.Id.Value, Cold, Tier.High);
        await world.Given(rooms.All);
        await world.Given(errand);
        await world.Given(need);
        await world.CatchUp();
        (await world.Need(need)).Sites.ShouldBe([Hamburg]);

        errand.Place(Berlin).IsSuccess.ShouldBeTrue();
        await world.Given(errand);
        await world.CatchUp(world.Errands);                                                         // the chain does the rest, in its transaction
        (await world.Need(need)).Sites.ShouldBe([Berlin]);
        (await world.Cell(rooms.BerlinCold)).Earned.ShouldBe(Tier.High);
        (await world.Cell(rooms.HamburgCold)).Earned.ShouldBeNull();
        (await world.Cell(rooms.HamburgHall)).Earned.ShouldBeNull();

        errand.Stop().IsSuccess.ShouldBeTrue();
        await world.Given(errand);
        await world.CatchUp(world.Errands);
        (await world.Need(need)).Sites.ShouldBeEmpty();
        foreach (var cell in rooms.All)
            (await world.Cell(cell)).Earned.ShouldBeNull();
    }

    [Fact]
    public async Task A_machine_earns_through_a_rollup_over_a_rollup_in_SQL()
    {
        var setup = await postgres.Create();
        var world = new World(setup, setup.ReadModels);
        var server = Tarol.Queries.Tests.Match.Machine.Create("server");
        var vm = Tarol.Queries.Tests.Match.Machine.Create("vm", server.Id.Value);
        var other = Tarol.Queries.Tests.Match.Machine.Create("other");
        var erp = Tarol.Queries.Tests.Match.Unit.Create("erp");
        var ledger = Tarol.Queries.Tests.Match.Unit.Create("ledger", erp.Id.Value);
        var app = Applet.Create(erp.Id.Value, vm.Id.Value);
        var need = UnitNeed.Create(ledger.Id.Value, Tier.Mid);
        await world.Given(server, vm, other);
        await world.Given(erp, ledger);
        await world.Given(app);
        await world.Given(need);
        await world.CatchUp();
        (await world.Unit(erp)).Machines.ShouldBe([vm.Id.Value]);
        (await world.Machine(vm)).Tier.ShouldBe(Tier.Mid);
        (await world.Machine(server)).Tier.ShouldBe(Tier.Mid);
        (await world.Machine(other)).Tier.ShouldBeNull();

        need.Rate(Tier.Top).IsSuccess.ShouldBeTrue();
        await world.Given(need);
        await world.CatchUp(world.UnitNeeds);
        (await world.Machine(server)).Tier.ShouldBe(Tier.Top);

        app.Host(other.Id.Value).IsSuccess.ShouldBeTrue();
        await world.Given(app);
        await world.CatchUp(world.Applets);
        (await world.Machine(vm)).Tier.ShouldBeNull();
        (await world.Machine(server)).Tier.ShouldBeNull();
        (await world.Machine(other)).Tier.ShouldBe(Tier.Top);

        ledger.Move(null).IsSuccess.ShouldBeTrue();
        await world.Given(ledger);
        await world.CatchUp(world.Units);
        (await world.Unit(erp)).Tier.ShouldBeNull();
        (await world.Machine(other)).Tier.ShouldBeNull();

        other.Move(server.Id.Value).IsSuccess.ShouldBeTrue();
        ledger.Move(erp.Id.Value).IsSuccess.ShouldBeTrue();
        await world.Given(other);
        await world.Given(ledger);
        await world.CatchUp();
        (await world.Machine(server)).Tier.ShouldBe(Tier.Top);
        other.Retire().IsSuccess.ShouldBeTrue();
        await world.Given(other);
        await world.CatchUp();
        (await world.Machine(server)).Tier.ShouldBeNull();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task Rebuilding_the_cells_and_machines_alone_gives_the_rows_of_the_incremental_updates_in_SQL(int batch)
    {
        var setup = await postgres.Create();
        await History(setup);

        var rebuild = new World(setup, new NpgsqlReadModels(postgres.DataSource, Postgres.Json, setup.Schema + "_r"), new ProjectionOptions { Batch = batch });
        await rebuild.CatchUp(rebuild.Errands, rebuild.Needs, rebuild.UnitNeeds, rebuild.Applets, rebuild.Units);
        await rebuild.CatchUp(rebuild.Cells, rebuild.Machines);

        (await Rows<CellRow>(rebuild.Models)).ShouldBe(await Rows<CellRow>(setup.ReadModels));
        (await Rows<MachineRow>(rebuild.Models)).ShouldBe(await Rows<MachineRow>(setup.ReadModels));
        (await setup.ReadModels.Store<CellRow>().All(Query(TenantA))).Count(r => r.Earned != null).ShouldBeGreaterThan(1);
        (await setup.ReadModels.Store<MachineRow>().All(Query(TenantA))).Count(r => r.Tier != null).ShouldBeGreaterThan(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task Rebuilding_the_sources_alone_gives_the_rows_of_the_incremental_updates_in_SQL(int batch)
    {
        var setup = await postgres.Create();
        await History(setup);

        var rebuild = new World(setup, new NpgsqlReadModels(postgres.DataSource, Postgres.Json, setup.Schema + "_r"), new ProjectionOptions { Batch = batch });
        await rebuild.CatchUp(rebuild.Cells, rebuild.Machines);
        (await rebuild.Models.Store<CellRow>().All(Query(TenantA))).ShouldAllBe(r => r.Earned == null);
        await rebuild.CatchUp(rebuild.Errands, rebuild.Needs, rebuild.UnitNeeds, rebuild.Applets, rebuild.Units);

        (await Rows<CellRow>(rebuild.Models)).ShouldBe(await Rows<CellRow>(setup.ReadModels));
        (await Rows<MachineRow>(rebuild.Models)).ShouldBe(await Rows<MachineRow>(setup.ReadModels));
    }

    /// <summary>Cells, needs and errands, units, applets and machines, then changes on every side: small batches.</summary>
    private static async Task History(Setup setup)
    {
        var world = new World(setup, setup.ReadModels, new ProjectionOptions { Batch = 2 });
        var rooms = Rooms.Create();
        var errand = Errand.Create(Hamburg);
        var other = Errand.Create(Berlin);
        var needs = new[] { CellNeed.Create(errand.Id.Value, Cold, Tier.Mid), CellNeed.Create(other.Id.Value, Hall, Tier.High), CellNeed.Create(other.Id.Value, Cold, Tier.Low) };
        var server = Tarol.Queries.Tests.Match.Machine.Create("server");
        var vm = Tarol.Queries.Tests.Match.Machine.Create("vm", server.Id.Value);
        var erp = Tarol.Queries.Tests.Match.Unit.Create("erp");
        var ledger = Tarol.Queries.Tests.Match.Unit.Create("ledger", erp.Id.Value);
        var app = Applet.Create(erp.Id.Value, vm.Id.Value);
        await world.Given(needs);
        await world.Given(rooms.All);
        await world.Given(errand, other);
        await world.Given(app);
        await world.Given(server, vm);
        await world.Given(UnitNeed.Create(ledger.Id.Value, Tier.Top));
        await world.Given(erp, ledger);
        await world.CatchUp();
        errand.Place(Hamburg, Berlin).IsSuccess.ShouldBeTrue();
        needs[2].Rate(Tier.Top).IsSuccess.ShouldBeTrue();
        rooms.BerlinCold.Move(rooms.BerlinHall.Id.Value).IsSuccess.ShouldBeTrue();
        rooms.HamburgCold.Relocate(Berlin).IsSuccess.ShouldBeTrue();
        var spare = Tarol.Queries.Tests.Match.Machine.Create("spare");
        app.Host(vm.Id.Value, spare.Id.Value).IsSuccess.ShouldBeTrue();
        await world.Given(errand);
        await world.Given(needs[2]);
        await world.Given(rooms.BerlinCold, rooms.HamburgCold);
        await world.Given(spare);
        await world.Given(app);
        await world.CatchUp();
    }

    private static string Show(CellRow row) => $"{row.Name}: earned={Text(row.Earned)} own={Text(row.Own)} needs={row.Needs}";

    private static async Task<List<string>> Rows<TRow>(NpgsqlReadModels models)
        where TRow : class, IProjection<TRow>
    {
        var rows = new List<string>();
        foreach (var row in await models.Store<TRow>().All(Query(TenantA)))
            rows.Add(string.Join("; ", TRow.Columns.Select(c => $"{c.Name}={Text(c.Value(row))}")));
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private static string Text(object? value) => value switch
    {
        null => "null",
        Guid[] ids => string.Join(",", ids),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "null",
    };
}
