using Tarol.Options;
using Tarol.Persistence;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

/// <summary>A max or min within a hierarchy of the row's own projection (Within, Tarol Atlas suggestion 45, queries.md §27), in memory.</summary>
public sealed class WithinTests
{
    private static readonly DateOnly Day = new(2027, 3, 1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Zones and their needs hosted over one store.</summary>
    private sealed class Site
    {
        public Site(ProjectionOptions? options = null, InMemoryAggregateStore? store = null)
        {
            Store = store ?? new InMemoryAggregateStore(TimeProvider.System);
            Zones = new ProjectionHost<ZoneRow>(Store, Models.Store<ZoneRow>(), options);
            Wards = new ProjectionHost<WardRow>(Store, Models.Store<WardRow>(), options);
        }

        public InMemoryAggregateStore Store { get; }

        public InMemoryReadModels Models { get; } = new();

        public ProjectionHost<ZoneRow> Zones { get; }

        public ProjectionHost<WardRow> Wards { get; }

        public Site Given<T>(params T[] aggregates)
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

        public async Task CatchUp()
        {
            while (await Wards.CatchUp(Ct) + await Zones.CatchUp(Ct) > 0)
            {
            }
        }

        public ZoneRow Row(Zone zone) => Models.Store<ZoneRow>().Rows.Single(r => r.Key.Id == zone.Id.Value).Row;

        public string Shown(Zone zone) => WithinTests.Shown(Row(zone));
    }

    /// <summary>campus ⊃ hall ⊃ floor ⊃ room, and annex ⊃ shed beside the campus.</summary>
    private sealed record Tree(Zone Campus, Zone Hall, Zone Floor, Zone Room, Zone Annex, Zone Shed)
    {
        public static Tree Create()
        {
            var campus = Zone.Create("campus");
            var hall = Zone.Create("hall", campus.Id.Value);
            var floor = Zone.Create("floor", hall.Id.Value);
            var room = Zone.Create("room", floor.Id.Value);
            var annex = Zone.Create("annex");
            var shed = Zone.Create("shed", annex.Id.Value);
            return new Tree(campus, hall, floor, room, annex, shed);
        }

        public Zone[] All => [Campus, Hall, Floor, Room, Annex, Shed];
    }

    [Fact]
    public void The_generated_descriptors_name_the_hierarchy()
    {
        var rollups = RollupsOf<ZoneRow>();

        rollups.Select(r => (r.Member, r.Within, r.WithinWhere, r.WithinColumn?.Name, r.WithinWhereColumn?.Name)).ShouldBe([
            ("Level", "Parent", "IsActive", "parent", "is_active"),
            ("Own", null, null, null, null),
            ("NextDue", "Parent", null, "parent", null),
            ("Shared", "Parent", "IsActive", "parent", "is_active"),
        ]);
        ProjectionRollups<ZoneRow>.Hierarchies.Select(h => (h.Within.Name, h.Where?.Name)).ShouldBe([("parent", "is_active"), ("parent", null)]);
    }

    [Fact]
    public async Task A_zone_earns_the_highest_level_of_the_zones_inside_it_to_any_depth()
    {
        var site = new Site();
        var tree = Tree.Create();
        site.Given(tree.All)
            .Given(Ward.Create(tree.Room.Id.Value, Clearance.Restricted, Day), Ward.Create(tree.Hall.Id.Value, Clearance.Internal, Day.AddDays(5)));
        await site.CatchUp();

        site.Shown(tree.Campus).ShouldBe("campus: level=Restricted own=null due=2027-03-01 shared=null");
        site.Shown(tree.Hall).ShouldBe("hall: level=Restricted own=Internal due=2027-03-01 shared=null");
        site.Shown(tree.Floor).ShouldBe("floor: level=Restricted own=null due=2027-03-01 shared=null");
        site.Shown(tree.Room).ShouldBe("room: level=Restricted own=Restricted due=2027-03-01 shared=null");
        site.Shown(tree.Annex).ShouldBe("annex: level=null own=null due=null shared=null");
    }

    [Fact]
    public async Task A_need_rerated_moved_or_closed_deep_down_recomputes_every_zone_above()
    {
        var site = new Site();
        var tree = Tree.Create();
        var need = Ward.Create(tree.Room.Id.Value, Clearance.Internal, Day);
        site.Given(tree.All).Given(need);
        await site.CatchUp();
        site.Row(tree.Campus).Level.ShouldBe(Clearance.Internal);

        need.Rate(Clearance.HighSecurity).IsSuccess.ShouldBeTrue();
        site.Given(need);
        await site.CatchUp();
        tree.All.Take(4).Select(z => site.Row(z).Level).ShouldAllBe(l => l == Clearance.HighSecurity);

        need.Move(tree.Shed.Id.Value).IsSuccess.ShouldBeTrue();                                     // to the other branch
        site.Given(need);
        await site.CatchUp();
        tree.All.Take(4).Select(z => site.Row(z).Level).ShouldAllBe(l => l == null);
        site.Row(tree.Annex).Level.ShouldBe(Clearance.HighSecurity);
        site.Row(tree.Shed).Level.ShouldBe(Clearance.HighSecurity);

        need.Close().IsSuccess.ShouldBeTrue();                                                      // stops matching Where
        site.Given(need);
        await site.CatchUp();
        site.Row(tree.Annex).Level.ShouldBeNull();
        site.Row(tree.Annex).NextDue.ShouldBe(Day);                                                 // NextDue has no Where
    }

    [Fact]
    public async Task Moving_a_zone_recomputes_its_old_and_its_new_chain()
    {
        var site = new Site();
        var tree = Tree.Create();
        site.Given(tree.All).Given(Ward.Create(tree.Room.Id.Value, Clearance.Restricted, Day));
        await site.CatchUp();

        tree.Floor.Move(tree.Shed.Id.Value).IsSuccess.ShouldBeTrue();                               // the floor and its room
        site.Given(tree.Floor);
        await site.CatchUp();
        site.Row(tree.Campus).Level.ShouldBeNull();
        site.Row(tree.Hall).Level.ShouldBeNull();
        site.Row(tree.Shed).Level.ShouldBe(Clearance.Restricted);
        site.Row(tree.Annex).Level.ShouldBe(Clearance.Restricted);
        site.Row(tree.Annex).NextDue.ShouldBe(Day);

        tree.Floor.Move(null).IsSuccess.ShouldBeTrue();                                             // to the top
        site.Given(tree.Floor);
        await site.CatchUp();
        site.Row(tree.Annex).Level.ShouldBeNull();
        site.Row(tree.Annex).NextDue.ShouldBeNull();
        site.Row(tree.Floor).Level.ShouldBe(Clearance.Restricted);
    }

    [Fact]
    public async Task A_retired_zone_no_longer_lends_its_level_but_keeps_its_own_and_its_below()
    {
        var site = new Site();
        var tree = Tree.Create();
        site.Given(tree.All).Given(Ward.Create(tree.Room.Id.Value, Clearance.Restricted, Day));
        await site.CatchUp();

        tree.Floor.Retire().IsSuccess.ShouldBeTrue();
        site.Given(tree.Floor);
        await site.CatchUp();

        site.Row(tree.Hall).Level.ShouldBeNull();                                                   // WithinWhere: the floor is not entered
        site.Row(tree.Campus).Level.ShouldBeNull();
        site.Row(tree.Campus).NextDue.ShouldBe(Day);                                                // NextDue has no WithinWhere
        site.Row(tree.Floor).Level.ShouldBe(Clearance.Restricted);                                  // the row itself always counts
    }

    [Fact]
    public async Task A_loop_in_the_hierarchy_ends_and_every_zone_on_it_earns_the_loop()
    {
        var site = new Site();
        var (a, b) = (Zone.Create("a"), Zone.Create("b"));
        var self = Zone.Create("self");
        site.Given(a, b, self).Given(Ward.Create(a.Id.Value, Clearance.Internal, Day), Ward.Create(b.Id.Value, Clearance.Restricted, Day));
        await site.CatchUp();
        a.Move(b.Id.Value).IsSuccess.ShouldBeTrue();
        b.Move(a.Id.Value).IsSuccess.ShouldBeTrue();                                                // the model has no cycle check
        self.Move(self.Id.Value).IsSuccess.ShouldBeTrue();
        site.Given(a, b, self);
        await site.CatchUp();

        site.Row(a).Level.ShouldBe(Clearance.Restricted);
        site.Row(b).Level.ShouldBe(Clearance.Restricted);
        site.Row(self).Level.ShouldBeNull();

        b.Move(null).IsSuccess.ShouldBeTrue();                                                      // the loop broken: a is inside b
        site.Given(b);
        await site.CatchUp();
        site.Row(a).Level.ShouldBe(Clearance.Internal);
        site.Row(b).Level.ShouldBe(Clearance.Restricted);
    }

    [Fact]
    public async Task A_zone_inside_one_not_written_yet_is_earned_once_the_outer_row_is_written()
    {
        var site = new Site();
        var outer = Zone.Create("outer");
        var inner = Zone.Create("inner", outer.Id.Value);
        site.Given(inner).Given(Ward.Create(inner.Id.Value, Clearance.HighSecurity, Day));
        await site.CatchUp();

        site.Given(outer);
        await site.CatchUp();

        site.Row(outer).Level.ShouldBe(Clearance.HighSecurity);
    }

    [Fact]
    public async Task A_list_reference_is_followed_below_too()
    {
        var site = new Site();
        var tree = Tree.Create();
        var need = Ward.Create(tree.Annex.Id.Value, Clearance.Internal, Day, tree.Room.Id.Value, tree.Shed.Id.Value);
        site.Given(tree.All).Given(need);
        await site.CatchUp();

        site.Row(tree.Campus).Shared.ShouldBe(Clearance.Internal);
        site.Row(tree.Annex).Shared.ShouldBe(Clearance.Internal);
        site.Row(tree.Hall).Shared.ShouldBe(Clearance.Internal);
    }

    [Fact]
    public async Task Removing_a_zone_row_recomputes_the_zones_above_it()
    {
        var site = new Site();
        var tree = Tree.Create();
        site.Given(tree.All).Given(Ward.Create(tree.Room.Id.Value, Clearance.Restricted, Day));
        await site.CatchUp();

        (await site.Models.Store<ZoneRow>().Remove([new RowKey(TenantA.Value, tree.Floor.Id.Value)], Ct)).ShouldBe(1);   // retention

        site.Row(tree.Hall).Level.ShouldBeNull();
        site.Row(tree.Campus).Level.ShouldBeNull();
        site.Row(tree.Room).Level.ShouldBe(Clearance.Restricted);
    }

    [Fact]
    public async Task The_level_within_filters_and_ranges_like_any_other_column()
    {
        var test = ProjectionTest<ZoneRow>.Create();
        var tree = Tree.Create();
        foreach (var zone in tree.All)
            test.Given(zone, A);
        test.Given(Ward.Create(tree.Room.Id.Value, Clearance.Restricted, Day), A).Given(Ward.Create(tree.Shed.Id.Value, Clearance.Internal, Day), A);
        await test.CatchUp();

        var restricted = (await test.Search(Query(A) with { Filters = [new ColumnFilter("level", Clearance.Restricted)], Sort = "name" })).GetValueOrThrow().Items;
        var atLeast = (await test.Search(Query(A) with { Ranges = [new RangeFilter("level", RangeBound.AtLeast, Clearance.Internal)], Sort = "name" })).GetValueOrThrow().Items;

        restricted.Select(r => r.Name).ShouldBe(["campus", "floor", "hall", "room"]);
        atLeast.Select(r => r.Name).ShouldBe(["annex", "campus", "floor", "hall", "room", "shed"]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task Rebuilding_the_zones_alone_gives_the_rows_of_the_incremental_updates(int batch)
    {
        var site = await History();

        var rebuild = new Site(new ProjectionOptions { Batch = batch }, site.Store);
        while (await rebuild.Wards.CatchUp(Ct) > 0)
        {
        }
        while (await rebuild.Zones.CatchUp(Ct) > 0)
        {
        }

        Rows(rebuild.Models.Store<ZoneRow>()).ShouldBe(Rows(site.Models.Store<ZoneRow>()));
        site.Models.Store<ZoneRow>().Rows.Count(r => r.Row.Level != r.Row.Own).ShouldBeGreaterThan(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task Rebuilding_the_needs_alone_gives_the_rows_of_the_incremental_updates(int batch)
    {
        var site = await History();

        var rebuild = new Site(new ProjectionOptions { Batch = batch }, site.Store);
        while (await rebuild.Zones.CatchUp(Ct) > 0)
        {
        }
        rebuild.Models.Store<ZoneRow>().Rows.ShouldAllBe(r => r.Row.Level == null);
        await rebuild.CatchUp();

        Rows(rebuild.Models.Store<ZoneRow>()).ShouldBe(Rows(site.Models.Store<ZoneRow>()));
    }

    /// <summary>A tree with needs, then a zone moved, one retired, a loop made and needs moved and closed: every host current, small batches.</summary>
    private static async Task<Site> History()
    {
        var site = new Site(new ProjectionOptions { Batch = 2 });
        var tree = Tree.Create();
        var needs = new[] { (tree.Room, Clearance.Restricted), (tree.Hall, Clearance.Internal), (tree.Shed, Clearance.HighSecurity), (tree.Floor, Clearance.Public) }
            .Select((n, i) => Ward.Create(n.Item1.Id.Value, n.Item2, Day.AddDays(i), tree.Annex.Id.Value)).ToArray();
        site.Given(needs[0]).Given(tree.Room, tree.Shed).Given(tree.All.Except([tree.Room, tree.Shed]).ToArray()).Given(needs.Skip(1).ToArray());
        await site.CatchUp();
        tree.Floor.Move(tree.Shed.Id.Value).IsSuccess.ShouldBeTrue();
        tree.Hall.Retire().IsSuccess.ShouldBeTrue();
        tree.Annex.Move(tree.Floor.Id.Value).IsSuccess.ShouldBeTrue();                              // annex ⊃ shed ⊃ floor ⊃ annex
        needs[2].Move(tree.Campus.Id.Value).IsSuccess.ShouldBeTrue();
        needs[3].Close().IsSuccess.ShouldBeTrue();
        site.Given(tree.Floor, tree.Hall, tree.Annex).Given(needs[2], needs[3]);
        await site.CatchUp();
        return site;
    }

    private static IReadOnlyList<ProjectionRollup<TRow>> RollupsOf<TRow>()
        where TRow : class, IProjection<TRow>
        => TRow.Rollups;

    internal static string Shown(ZoneRow row)
        => $"{row.Name}: level={Text(row.Level)} own={Text(row.Own)} due={row.NextDue?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "null"} shared={Text(row.Shared)}";

    private static List<string> Rows<TRow>(InMemoryReadModelStore<TRow> store)
        where TRow : class, IProjection<TRow>
        => [.. store.Rows.OrderBy(r => r.Key.Id).Select(r => $"{r.Key} v{r.Version}: " + string.Join("; ", TRow.Columns.Select(c => $"{c.Name}={Text(c.Value(r.Row))}")))];

    private static string Text(object? value) => value is IFormattable f ? f.ToString(null, System.Globalization.CultureInfo.InvariantCulture) : value?.ToString() ?? "null";
}
