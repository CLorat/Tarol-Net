using Tarol.Options;
using Tarol.Persistence;
using Tarol.Queries.Tests.Match;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

/// <summary>
/// A rollup matched by the row's own columns, and a rollup over a rollup (Tarol Atlas suggestion 55, queries.md §29), in memory.
/// </summary>
public sealed class MatchTests
{
    private static readonly Guid Cold = Guid.Parse("0196f000-0000-7000-8000-0000000000c1");
    private static readonly Guid Hall = Guid.Parse("0196f000-0000-7000-8000-0000000000c2");
    private static readonly Guid Hamburg = Guid.Parse("0196f000-0000-7000-8000-0000000000d1");
    private static readonly Guid Berlin = Guid.Parse("0196f000-0000-7000-8000-0000000000d2");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every projection of the match domain hosted over one store.</summary>
    private sealed class World
    {
        private readonly ProjectionHost[] _hosts;

        public World(ProjectionOptions? options = null, InMemoryAggregateStore? store = null)
        {
            Store = store ?? new InMemoryAggregateStore(TimeProvider.System);
            Errands = new ProjectionHost<ErrandRow>(Store, Models.Store<ErrandRow>(), options);
            Needs = new ProjectionHost<CellNeedRow>(Store, Models.Store<CellNeedRow>(), options);
            Cells = new ProjectionHost<CellRow>(Store, Models.Store<CellRow>(), options);
            UnitNeeds = new ProjectionHost<UnitNeedRow>(Store, Models.Store<UnitNeedRow>(), options);
            Applets = new ProjectionHost<AppletRow>(Store, Models.Store<AppletRow>(), options);
            Units = new ProjectionHost<UnitRow>(Store, Models.Store<UnitRow>(), options);
            Machines = new ProjectionHost<MachineRow>(Store, Models.Store<MachineRow>(), options);
            _hosts = [Errands, Needs, Cells, UnitNeeds, Applets, Units, Machines];
        }

        public InMemoryAggregateStore Store { get; }

        public InMemoryReadModels Models { get; } = new();

        public ProjectionHost<ErrandRow> Errands { get; }

        public ProjectionHost<CellNeedRow> Needs { get; }

        public ProjectionHost<CellRow> Cells { get; }

        public ProjectionHost<UnitNeedRow> UnitNeeds { get; }

        public ProjectionHost<AppletRow> Applets { get; }

        public ProjectionHost<UnitRow> Units { get; }

        public ProjectionHost<MachineRow> Machines { get; }

        public World Given<T>(params T[] aggregates)
            where T : Tarol.Primitives.AggregateRoot<T>, Tarol.Primitives.IAggregateRoot<T>
        {
            foreach (var aggregate in aggregates)
            {
                var expected = aggregate.Version - aggregate.UncommittedChanges.Length;
                Store.Append(aggregate, expected, Context(A), Option.None, CancellationToken.None).AsTask().GetAwaiter().GetResult().IsSuccess.ShouldBeTrue();
                Tarol.Primitives.AggregateChanges.Committed(aggregate);
            }
            return this;
        }

        public async Task CatchUp(params ProjectionHost[] hosts)
        {
            var running = hosts.Length == 0 ? _hosts : hosts;
            while (true)
            {
                var handled = 0L;
                foreach (var host in running)
                    handled += await host.CatchUp(Ct);
                if (handled == 0)
                    return;
            }
        }

        public CellRow Cell(Cell cell) => Models.Store<CellRow>().Rows.Single(r => r.Key.Id == cell.Id.Value).Row;

        public MachineRow Machine(Machine machine) => Models.Store<MachineRow>().Rows.Single(r => r.Key.Id == machine.Id.Value).Row;

        public UnitRow Unit(Unit unit) => Models.Store<UnitRow>().Rows.Single(r => r.Key.Id == unit.Id.Value).Row;

        public string Shown(Cell cell) => Show(Cell(cell));
    }

    /// <summary>A hall at Hamburg holding a cold room, a cold room in Berlin, and a hall in Berlin holding nothing.</summary>
    private sealed record Rooms(Cell HamburgHall, Cell HamburgCold, Cell BerlinCold, Cell BerlinHall)
    {
        public static Rooms Create()
        {
            var hall = Match.Cell.Create("hamburg-hall", Hall, Hamburg);
            return new Rooms(hall, Match.Cell.Create("hamburg-cold", Cold, Hamburg, hall.Id.Value), Match.Cell.Create("berlin-cold", Cold, Berlin),
                Match.Cell.Create("berlin-hall", Hall, Berlin));
        }

        public Cell[] All => [HamburgHall, HamburgCold, BerlinCold, BerlinHall];
    }

    [Fact]
    public void The_generated_descriptors_name_the_matched_columns_and_the_rollups_they_read()
    {
        RollupsOf<CellRow>().Select(r => (r.Member, r.On, r.AndReference, r.AndOn, r.OnColumn?.Name, r.AndOnColumn?.Name, r.AndReferenceColumn, r.AndReferenceIsArray, r.ReadsRollup))
            .ShouldBe([
                ("Earned", "Kind", "Sites", "Site", "kind", "site", "sites", true, true),
                ("Own", "Kind", "Sites", "Site", "kind", "site", "sites", true, true),
                ("Needs", "Kind", null, null, "kind", null, null, false, false),
            ]);
        var sites = RollupsOf<CellNeedRow>().ShouldHaveSingleItem();
        (sites.Reference, sites.ReferenceColumn, sites.On, sites.Matched, sites.ReadsRollup).ShouldBe(("Id", "id", "Errand", true, false));
        RollupsOf<MachineRow>().ShouldHaveSingleItem().ReadsRollup.ShouldBeTrue();
        RollupsOf<UnitRow>().ShouldAllBe(r => !r.ReadsRollup && !r.Matched);
        ProjectionRollups<MachineRow>.Sources.ShouldBe([("units", 1), ("unit-needs", 1), ("applets", 1)]);
        ProjectionRollups<CellRow>.Sources.ShouldBe([("cell-needs", 1), ("errands", 1)]);
    }

    [Fact]
    public async Task A_cell_earns_the_tier_its_kind_is_needed_at_by_an_active_errand_at_its_site_and_so_do_the_cells_around_it()
    {
        var world = new World();
        var rooms = Rooms.Create();
        var errand = Errand.Create(Hamburg);
        world.Given(rooms.All).Given(errand).Given(CellNeed.Create(errand.Id.Value, Cold, Tier.High));
        await world.CatchUp();

        world.Shown(rooms.HamburgCold).ShouldBe("hamburg-cold: earned=High own=High needs=1");
        world.Shown(rooms.HamburgHall).ShouldBe("hamburg-hall: earned=High own=null needs=0");             // the cold room inside it
        world.Shown(rooms.BerlinCold).ShouldBe("berlin-cold: earned=null own=null needs=1");               // its kind, not at the errand's site
        world.Shown(rooms.BerlinHall).ShouldBe("berlin-hall: earned=null own=null needs=0");
        world.Cell(rooms.HamburgHall).Highest.ShouldBe(Tier.High);                                     // a computed column over two rollups
        var high = await world.Models.Store<CellRow>().Search(Query(A) with { Filters = [new ColumnFilter("highest", Tier.High)], Sort = "name" }, Ct);
        high.GetValueOrThrow().Items.Select(r => r.Name).ShouldBe(["hamburg-cold", "hamburg-hall"]);
    }

    [Fact]
    public async Task A_need_rerated_retyped_or_dropped_recomputes_the_cells_of_its_old_and_new_kind()
    {
        var world = new World();
        var rooms = Rooms.Create();
        var errand = Errand.Create(Hamburg, Berlin);
        var need = CellNeed.Create(errand.Id.Value, Cold, Tier.Mid);
        world.Given(rooms.All).Given(errand).Given(need);
        await world.CatchUp();
        world.Cell(rooms.BerlinCold).Earned.ShouldBe(Tier.Mid);

        need.Rate(Tier.Top).IsSuccess.ShouldBeTrue();
        world.Given(need);
        await world.CatchUp();
        rooms.All.Take(3).Select(c => world.Cell(c).Earned).ShouldAllBe(t => t == Tier.Top);

        need.Retype(Hall).IsSuccess.ShouldBeTrue();                                                    // the halls now, no cold room
        world.Given(need);
        await world.CatchUp();
        world.Shown(rooms.HamburgCold).ShouldBe("hamburg-cold: earned=null own=null needs=0");
        world.Shown(rooms.BerlinCold).ShouldBe("berlin-cold: earned=null own=null needs=0");
        world.Shown(rooms.HamburgHall).ShouldBe("hamburg-hall: earned=Top own=Top needs=1");
        world.Shown(rooms.BerlinHall).ShouldBe("berlin-hall: earned=Top own=Top needs=1");

        need.Drop().IsSuccess.ShouldBeTrue();
        world.Given(need);
        await world.CatchUp();
        rooms.All.Select(c => world.Cell(c).Earned).ShouldAllBe(t => t == null);
    }

    [Fact]
    public async Task A_cell_retyped_relocated_or_moved_is_matched_by_its_new_values_and_its_old_and_new_ancestors_recomputed()
    {
        var world = new World();
        var rooms = Rooms.Create();
        var errand = Errand.Create(Berlin);
        world.Given(rooms.All).Given(errand).Given(CellNeed.Create(errand.Id.Value, Cold, Tier.High));
        await world.CatchUp();
        world.Cell(rooms.HamburgCold).Earned.ShouldBeNull();

        rooms.HamburgCold.Relocate(Berlin).IsSuccess.ShouldBeTrue();                                   // its own site, its hall above it
        world.Given(rooms.HamburgCold);
        await world.CatchUp();
        world.Shown(rooms.HamburgCold).ShouldBe("hamburg-cold: earned=High own=High needs=1");
        world.Cell(rooms.HamburgHall).Earned.ShouldBe(Tier.High);

        rooms.HamburgCold.Retype(Hall).IsSuccess.ShouldBeTrue();
        world.Given(rooms.HamburgCold);
        await world.CatchUp();
        world.Shown(rooms.HamburgCold).ShouldBe("hamburg-cold: earned=null own=null needs=0");
        world.Cell(rooms.HamburgHall).Earned.ShouldBeNull();

        rooms.BerlinCold.Move(rooms.BerlinHall.Id.Value).IsSuccess.ShouldBeTrue();                     // into the Berlin hall
        world.Given(rooms.BerlinCold);
        await world.CatchUp();
        world.Cell(rooms.BerlinHall).Earned.ShouldBe(Tier.High);
        rooms.BerlinCold.Retire().IsSuccess.ShouldBeTrue();                                            // no longer entered
        world.Given(rooms.BerlinCold);
        await world.CatchUp();
        world.Cell(rooms.BerlinHall).Earned.ShouldBeNull();
        world.Cell(rooms.BerlinCold).Earned.ShouldBe(Tier.High);                                       // the row itself still counts
    }

    [Fact]
    public async Task An_errand_placed_elsewhere_or_stopped_reaches_the_cells_through_the_needs_collected_sites()
    {
        var world = new World();
        var rooms = Rooms.Create();
        var errand = Errand.Create(Hamburg);
        var need = CellNeed.Create(errand.Id.Value, Cold, Tier.High);
        world.Given(rooms.All).Given(errand).Given(need);
        await world.CatchUp();
        world.Models.Store<CellNeedRow>().Rows.Single().Row.Sites.ShouldBe([Hamburg]);

        errand.Place(Berlin).IsSuccess.ShouldBeTrue();
        world.Given(errand);
        await world.CatchUp(world.Errands);                                                            // only the errands' host: the chain does the rest
        world.Models.Store<CellNeedRow>().Rows.Single().Row.Sites.ShouldBe([Berlin]);
        world.Cell(rooms.BerlinCold).Earned.ShouldBe(Tier.High);
        world.Cell(rooms.HamburgCold).Earned.ShouldBeNull();
        world.Cell(rooms.HamburgHall).Earned.ShouldBeNull();

        errand.Stop().IsSuccess.ShouldBeTrue();
        world.Given(errand);
        await world.CatchUp(world.Errands);
        world.Models.Store<CellNeedRow>().Rows.Single().Row.Sites.ShouldBeEmpty();
        rooms.All.Select(c => world.Cell(c).Earned).ShouldAllBe(t => t == null);
    }

    [Fact]
    public async Task A_machine_earns_the_tier_of_the_units_on_it_and_of_the_machines_running_on_it_through_a_rollup_over_a_rollup()
    {
        var world = new World();
        var server = Machine.Create("server");
        var vm = Machine.Create("vm", server.Id.Value);
        var other = Machine.Create("other");
        var erp = Unit.Create("erp");
        var ledger = Unit.Create("ledger", erp.Id.Value);
        var app = Applet.Create(erp.Id.Value, vm.Id.Value);
        var need = UnitNeed.Create(ledger.Id.Value, Tier.Mid);
        world.Given(server, vm, other).Given(erp, ledger).Given(app).Given(need);
        await world.CatchUp();

        world.Unit(erp).Tier.ShouldBe(Tier.Mid);                                                       // its part's need
        world.Unit(erp).Machines.ShouldBe([vm.Id.Value]);
        world.Machine(vm).Tier.ShouldBe(Tier.Mid);
        world.Machine(server).Tier.ShouldBe(Tier.Mid);                                                 // the vm runs on it
        world.Machine(other).Tier.ShouldBeNull();

        need.Rate(Tier.Top).IsSuccess.ShouldBeTrue();                                                  // a need two rollups away
        world.Given(need);
        await world.CatchUp(world.UnitNeeds);
        world.Machine(server).Tier.ShouldBe(Tier.Top);

        app.Host(other.Id.Value).IsSuccess.ShouldBeTrue();                                             // moved to another machine
        world.Given(app);
        await world.CatchUp(world.Applets);
        world.Machine(vm).Tier.ShouldBeNull();
        world.Machine(server).Tier.ShouldBeNull();
        world.Machine(other).Tier.ShouldBe(Tier.Top);

        ledger.Move(null).IsSuccess.ShouldBeTrue();                                                    // the part leaves its whole
        world.Given(ledger);
        await world.CatchUp(world.Units);
        world.Unit(erp).Tier.ShouldBeNull();
        world.Machine(other).Tier.ShouldBeNull();

        other.Move(server.Id.Value).IsSuccess.ShouldBeTrue();                                          // a machine within another
        ledger.Move(erp.Id.Value).IsSuccess.ShouldBeTrue();
        world.Given(other).Given(ledger);
        await world.CatchUp();
        world.Machine(server).Tier.ShouldBe(Tier.Top);
        other.Retire().IsSuccess.ShouldBeTrue();
        world.Given(other);
        await world.CatchUp();
        world.Machine(server).Tier.ShouldBeNull();
    }

    [Fact]
    public void A_cycle_of_rollups_over_rollups_is_refused_when_registered()
        => Should.Throw<InvalidOperationException>(ProjectionRollups<LoopARow>.Register).Message.ShouldContain("loop-a → loop-b → loop-a");

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task Rebuilding_the_cells_alone_gives_the_rows_of_the_incremental_updates(int batch)
    {
        var world = await History();

        var rebuild = new World(new ProjectionOptions { Batch = batch }, world.Store);
        await rebuild.CatchUp(rebuild.Errands, rebuild.Needs, rebuild.UnitNeeds, rebuild.Applets, rebuild.Units);
        await rebuild.CatchUp(rebuild.Cells, rebuild.Machines);

        Rows(rebuild.Models.Store<CellRow>()).ShouldBe(Rows(world.Models.Store<CellRow>()));
        Rows(rebuild.Models.Store<MachineRow>()).ShouldBe(Rows(world.Models.Store<MachineRow>()));
        world.Models.Store<CellRow>().Rows.Count(r => r.Row.Earned != null).ShouldBeGreaterThan(1);
        world.Models.Store<MachineRow>().Rows.Count(r => r.Row.Tier != null).ShouldBeGreaterThan(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task Rebuilding_the_sources_alone_gives_the_rows_of_the_incremental_updates(int batch)
    {
        var world = await History();

        var rebuild = new World(new ProjectionOptions { Batch = batch }, world.Store);
        await rebuild.CatchUp(rebuild.Cells, rebuild.Machines);
        rebuild.Models.Store<CellRow>().Rows.ShouldAllBe(r => r.Row.Earned == null);
        await rebuild.CatchUp(rebuild.Errands, rebuild.Needs, rebuild.UnitNeeds, rebuild.Applets, rebuild.Units);

        Rows(rebuild.Models.Store<CellRow>()).ShouldBe(Rows(world.Models.Store<CellRow>()));
        Rows(rebuild.Models.Store<MachineRow>()).ShouldBe(Rows(world.Models.Store<MachineRow>()));
    }

    /// <summary>Cells, needs and errands, units, applets and machines, then changes on every side: small batches.</summary>
    private static async Task<World> History()
    {
        var world = new World(new ProjectionOptions { Batch = 2 });
        var rooms = Rooms.Create();
        var errand = Errand.Create(Hamburg);
        var other = Errand.Create(Berlin);
        var needs = new[] { CellNeed.Create(errand.Id.Value, Cold, Tier.Mid), CellNeed.Create(other.Id.Value, Hall, Tier.High), CellNeed.Create(other.Id.Value, Cold, Tier.Low) };
        var server = Machine.Create("server");
        var vm = Machine.Create("vm", server.Id.Value);
        var erp = Unit.Create("erp");
        var ledger = Unit.Create("ledger", erp.Id.Value);
        var app = Applet.Create(erp.Id.Value, vm.Id.Value);
        world.Given(needs).Given(rooms.All).Given(errand, other).Given(app).Given(server, vm).Given(UnitNeed.Create(ledger.Id.Value, Tier.Top)).Given(erp, ledger);
        await world.CatchUp();
        errand.Place(Hamburg, Berlin).IsSuccess.ShouldBeTrue();
        needs[2].Rate(Tier.Top).IsSuccess.ShouldBeTrue();
        rooms.BerlinCold.Move(rooms.BerlinHall.Id.Value).IsSuccess.ShouldBeTrue();
        rooms.HamburgCold.Relocate(Berlin).IsSuccess.ShouldBeTrue();
        var spare = Machine.Create("spare");
        app.Host(vm.Id.Value, spare.Id.Value).IsSuccess.ShouldBeTrue();
        world.Given(errand).Given(needs[2]).Given(rooms.BerlinCold, rooms.HamburgCold).Given(spare).Given(app);
        await world.CatchUp();
        return world;
    }

    private static IReadOnlyList<ProjectionRollup<TRow>> RollupsOf<TRow>()
        where TRow : class, IProjection<TRow>
        => TRow.Rollups;

    private static string Show(CellRow row) => $"{row.Name}: earned={Text(row.Earned)} own={Text(row.Own)} needs={row.Needs}";

    private static List<string> Rows<TRow>(InMemoryReadModelStore<TRow> store)
        where TRow : class, IProjection<TRow>
        => [.. store.Rows.OrderBy(r => r.Key.Id).Select(r => $"{r.Key} v{r.Version}: " + string.Join("; ", TRow.Columns.Select(c => $"{c.Name}={Text(c.Value(r.Row))}")))];

    private static string Text(object? value) => value switch
    {
        null => "null",
        Guid[] ids => string.Join(",", ids),
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "null",
    };
}
