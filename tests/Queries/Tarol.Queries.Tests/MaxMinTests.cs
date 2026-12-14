using Microsoft.Extensions.DependencyInjection;
using Tarol.Options;
using Tarol.Persistence;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

/// <summary>[Max] and [Min] rollups (Tarol Atlas D-21, queries.md §26), in memory.</summary>
public sealed class MaxMinTests
{
    private static readonly string[] Letters = ["a", "b", "c", "d"];
    private static readonly string[] Places = ["lab", "office", "hall"];
    private static readonly DateOnly Day = new(2027, 3, 1);
    private static readonly DateTimeOffset Instant = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Processes, rooms and needs hosted over one store.</summary>
    private sealed class Site
    {
        public Site(ProjectionOptions? options = null, InMemoryAggregateStore? store = null)
        {
            Store = store ?? new InMemoryAggregateStore(TimeProvider.System);
            Duties = new ProjectionHost<DutyRow>(Store, Models.Store<DutyRow>(), options);
            Rooms = new ProjectionHost<RoomRow>(Store, Models.Store<RoomRow>(), options);
            Demands = new ProjectionHost<DemandRow>(Store, Models.Store<DemandRow>(), options);
        }

        public InMemoryAggregateStore Store { get; }

        public InMemoryReadModels Models { get; } = new();

        public ProjectionHost<DutyRow> Duties { get; }

        public ProjectionHost<RoomRow> Rooms { get; }

        public ProjectionHost<DemandRow> Demands { get; }

        public Site Given<T>(T aggregate)
            where T : Tarol.Primitives.AggregateRoot<T>, Tarol.Primitives.IAggregateRoot<T>
        {
            var expected = aggregate.Version - aggregate.UncommittedChanges.Length;
            Store.Append(aggregate, expected, Context(A), Option.None, CancellationToken.None).AsTask().GetAwaiter().GetResult().IsSuccess.ShouldBeTrue();
            Tarol.Primitives.AggregateChanges.Committed(aggregate);
            return this;
        }

        public async Task CatchUp()
        {
            while (await Duties.CatchUp(Ct) + await Demands.CatchUp(Ct) + await Rooms.CatchUp(Ct) > 0)
            {
            }
        }

        public RoomRow Room(Room room) => Models.Store<RoomRow>().Rows.Single(r => r.Key.Id == room.Id.Value).Row;
    }

    [Fact]
    public void The_generated_descriptors_name_the_kind_and_the_columns()
    {
        var rollups = RollupsOf<RoomRow>();

        rollups.Select(r => (r.Member, r.Kind, r.FromName, r.ReferenceColumn, r.OfColumn, r.WhereColumn)).ShouldBe([
            ("Clearance", RollupKind.Max, "demands", "room", "duty_clearance", "counts"),
            ("LowestClearance", RollupKind.Min, "demands", "room", "duty_clearance", "counts"),
            ("Recovery", RollupKind.Min, "demands", "room", "duty_recovery", "counts"),
            ("Cost", RollupKind.Max, "demands", "room", "duty_cost", null),
            ("NextReview", RollupKind.Min, "demands", "room", "review", "is_open"),
            ("Latest", RollupKind.Max, "demands", "room", "since", "is_open"),
            ("LastCode", RollupKind.Max, "demands", "room", "code", "is_open"),
        ]);
        rollups.Select(r => (r.Column.Type, r.Column.Nullable)).ShouldBe([
            (ColumnType.Int4, true), (ColumnType.Int4, true), (ColumnType.Int4, true), (ColumnType.Numeric, true),
            (ColumnType.Date, true), (ColumnType.TimestampTz, true), (ColumnType.Text, true),
        ]);
        rollups.ShouldAllBe(r => !r.OfIsArray);
    }

    [Fact]
    public async Task A_room_nothing_needs_has_no_value_never_a_default_member()
    {
        var site = new Site();
        var empty = global::Tarol.Queries.Tests.Room.Create("empty");
        site.Given(empty);
        await site.CatchUp();

        Shown(site.Room(empty)).ShouldBe("empty: null..null rto=null cost=null review=null latest=null code=null");
    }

    [Fact]
    public async Task Adding_rerating_retiring_and_moving_needs_keep_the_highest_and_lowest_in_step()
    {
        var site = new Site();
        var (lab, office) = (global::Tarol.Queries.Tests.Room.Create("lab"), global::Tarol.Queries.Tests.Room.Create("office"));
        var payroll = Duty.Create("payroll", Clearance.Restricted, 24, 10m);
        var intranet = Duty.Create("intranet", Clearance.Internal, 72, 2.5m);
        site.Given(lab).Given(office).Given(payroll).Given(intranet);
        var a = Demand.Create(payroll.Id.Value, lab.Id.Value, "P-1", Day, Instant);
        var b = Demand.Create(intranet.Id.Value, lab.Id.Value, "I-1", Day.AddDays(-3), Instant.AddHours(1));
        site.Given(a).Given(b);
        await site.CatchUp();
        Shown(site.Room(lab)).ShouldBe("lab: Internal..Restricted rto=24 cost=10 review=2027-02-26 latest=2026-12-01T10:00 code=P-1");   // add two

        payroll.Rate(Clearance.HighSecurity, 4).IsSuccess.ShouldBeTrue();                          // re-rated upstream: the copy changes
        site.Given(payroll);
        await site.CatchUp();
        Shown(site.Room(lab)).ShouldBe("lab: Internal..HighSecurity rto=4 cost=10 review=2027-02-26 latest=2026-12-01T10:00 code=P-1");

        a.Retire().IsSuccess.ShouldBeTrue();                                                        // stops matching the where
        site.Given(a);
        await site.CatchUp();
        Shown(site.Room(lab)).ShouldBe("lab: Internal..Internal rto=72 cost=10 review=2027-02-26 latest=2026-12-01T10:00 code=I-1");  // cost: no where

        b.Move(office.Id.Value).IsSuccess.ShouldBeTrue();                                           // moved: both rooms
        site.Given(b);
        await site.CatchUp();
        Shown(site.Room(lab)).ShouldBe("lab: null..null rto=null cost=10 review=null latest=null code=null");
        Shown(site.Room(office)).ShouldBe("office: Internal..Internal rto=72 cost=2.5 review=2027-02-26 latest=2026-12-01T10:00 code=I-1");
    }

    [Fact]
    public async Task A_process_taken_out_of_scope_leaves_the_max_through_a_where_over_a_copied_column()
    {
        var site = new Site();
        var lab = global::Tarol.Queries.Tests.Room.Create("lab");
        var payroll = Duty.Create("payroll", Clearance.HighSecurity, 4, 10m);
        var intranet = Duty.Create("intranet", Clearance.Internal, 72, 2.5m);
        site.Given(lab).Given(payroll).Given(intranet)
            .Given(Demand.Create(payroll.Id.Value, lab.Id.Value, "P-1", Day, Instant))
            .Given(Demand.Create(intranet.Id.Value, lab.Id.Value, "I-1", Day, Instant));
        await site.CatchUp();
        site.Room(lab).Clearance.ShouldBe(Clearance.HighSecurity);

        payroll.Scope(false).IsSuccess.ShouldBeTrue();                                              // only the copy of InScope changes
        site.Given(payroll);
        await site.CatchUp();

        site.Room(lab).Clearance.ShouldBe(Clearance.Internal);
        site.Room(lab).Recovery.ShouldBe(72);
        site.Room(lab).NextReview.ShouldBe(Day);                                                    // IsOpen reads the need's own state
    }

    [Fact]
    public async Task The_enum_orders_by_declaration_not_by_name()
    {
        var site = new Site();
        var lab = global::Tarol.Queries.Tests.Room.Create("lab");
        var high = Duty.Create("high", Clearance.HighSecurity, 1, 1m);
        var restricted = Duty.Create("restricted", Clearance.Restricted, 1, 1m);
        site.Given(lab).Given(high).Given(restricted)
            .Given(Demand.Create(restricted.Id.Value, lab.Id.Value, "R", Day, Instant))
            .Given(Demand.Create(high.Id.Value, lab.Id.Value, "H", Day, Instant));
        await site.CatchUp();

        site.Room(lab).Clearance.ShouldBe(Clearance.HighSecurity);                                  // by name: Restricted
        site.Room(lab).LowestClearance.ShouldBe(Clearance.Restricted);                              // by name: HighSecurity
    }

    [Fact]
    public async Task A_need_added_before_its_room_is_rolled_up_once_the_room_row_is_written()
    {
        var site = new Site();
        var lab = global::Tarol.Queries.Tests.Room.Create("lab");
        var payroll = Duty.Create("payroll", Clearance.Restricted, 24, 10m);
        site.Given(payroll).Given(Demand.Create(payroll.Id.Value, lab.Id.Value, "P-1", Day, Instant));
        await site.CatchUp();
        site.Models.Store<RoomRow>().Rows.ShouldBeEmpty();

        site.Given(lab);
        await site.CatchUp();

        site.Room(lab).Clearance.ShouldBe(Clearance.Restricted);
    }

    [Fact]
    public async Task Retention_of_a_need_removes_it_from_its_rooms_max()
    {
        var site = new Site();
        var lab = global::Tarol.Queries.Tests.Room.Create("lab");
        var (payroll, intranet) = (Duty.Create("payroll", Clearance.Restricted, 24, 10m), Duty.Create("intranet", Clearance.Internal, 72, 2.5m));
        var a = Demand.Create(payroll.Id.Value, lab.Id.Value, "P-1", Day, Instant);
        site.Given(lab).Given(payroll).Given(intranet).Given(a).Given(Demand.Create(intranet.Id.Value, lab.Id.Value, "I-1", Day, Instant));
        await site.CatchUp();
        var services = new ServiceCollection().AddSingleton<IReadModels>(site.Models).AddSingleton<IDataProtectionStore>(site.Store).BuildServiceProvider();

        await new ProjectionEraser<DemandRow>(services).Deleted([new StreamRef(TenantA.Value, Projections.StreamTypeOf<Demand>(), a.Id.Value)], Ct);

        site.Room(lab).Clearance.ShouldBe(Clearance.Internal);
        site.Room(lab).Cost.ShouldBe(2.5m);
    }

    [Fact]
    public async Task A_max_column_filters_and_ranges_like_any_other()
    {
        var test = ProjectionTest<RoomRow>.Create();
        var duties = new[] { Clearance.Public, Clearance.HighSecurity, Clearance.Restricted }.Select(c => Duty.Create(c.ToString(), c, 1, 1m)).ToList();
        foreach (var duty in duties)
            test.Given(duty, A);
        var rooms = Letters.Select(n => global::Tarol.Queries.Tests.Room.Create(n)).ToList();
        foreach (var room in rooms)
            test.Given(room, A);
        foreach (var (room, duty) in new[] { (0, 0), (1, 1), (1, 0), (2, 2) })
            test.Given(Demand.Create(duties[duty].Id.Value, rooms[room].Id.Value, "x", Day, Instant), A);
        await test.CatchUp();

        var high = (await test.Search(Query(A) with { Filters = [new ColumnFilter("clearance", Clearance.HighSecurity)] })).GetValueOrThrow().Items;
        var none = (await test.Search(Query(A) with { Filters = [new ColumnFilter("clearance", null)] })).GetValueOrThrow().Items;
        var atLeast = (await test.Search(Query(A) with { Ranges = [new RangeFilter("clearance", RangeBound.AtLeast, Clearance.Restricted)], Sort = "name" })).GetValueOrThrow().Items;

        high.Select(r => r.Name).ShouldBe(["b"]);
        none.Select(r => r.Name).ShouldBe(["d"]);
        atLeast.Select(r => r.Name).ShouldBe(["b", "c"]);
    }

    [Fact]
    public async Task Rebuilding_the_rooms_alone_gives_the_rows_of_the_incremental_updates()
    {
        var site = await History(new ProjectionOptions { Batch = 2 });

        var rebuild = new Site(new ProjectionOptions { Batch = 2 }, site.Store);
        while (await rebuild.Duties.CatchUp(Ct) + await rebuild.Demands.CatchUp(Ct) > 0)
        {
        }
        await rebuild.Rooms.CatchUp(Ct);

        Rows(rebuild.Models.Store<RoomRow>()).ShouldBe(Rows(site.Models.Store<RoomRow>()));
        site.Models.Store<RoomRow>().Rows.ShouldContain(r => r.Row.Clearance != null);
    }

    [Fact]
    public async Task Rebuilding_the_needs_alone_gives_the_rows_of_the_incremental_updates()
    {
        var site = await History(new ProjectionOptions { Batch = 2 });

        // rooms and processes current, then the needs rebuilt from the start in small batches
        var rebuild = new Site(new ProjectionOptions { Batch = 2 }, site.Store);
        while (await rebuild.Duties.CatchUp(Ct) + await rebuild.Rooms.CatchUp(Ct) > 0)
        {
        }
        rebuild.Models.Store<RoomRow>().Rows.ShouldAllBe(r => r.Row.Clearance == null);
        await rebuild.CatchUp();

        Rows(rebuild.Models.Store<RoomRow>()).ShouldBe(Rows(site.Models.Store<RoomRow>()));
    }

    /// <summary>Needs added, re-rated upstream, moved, retired, a process scoped out: every host current.</summary>
    private static async Task<Site> History(ProjectionOptions options)
    {
        var site = new Site(options);
        var rooms = Places.Select(n => global::Tarol.Queries.Tests.Room.Create(n)).ToList();
        var duties = new[] { ("payroll", Clearance.Restricted, 24, 10m), ("intranet", Clearance.Internal, 72, 2.5m), ("vault", Clearance.HighSecurity, 1, 99m) }
            .Select(d => Duty.Create(d.Item1, d.Item2, d.Item3, d.Item4)).ToList();
        var demands = new[] { (0, 0, "P-1"), (1, 0, "I-1"), (2, 1, "V-1"), (0, 1, "P-2"), (1, 2, "I-2") }
            .Select((d, i) => Demand.Create(duties[d.Item1].Id.Value, rooms[d.Item2].Id.Value, d.Item3, Day.AddDays(i), Instant.AddMinutes(i))).ToList();
        site.Given(demands[0]);                                                                     // a need before its room and process
        foreach (var room in rooms)
            site.Given(room);
        foreach (var duty in duties)
            site.Given(duty);
        foreach (var demand in demands.Skip(1))
            site.Given(demand);
        await site.CatchUp();
        duties[1].Rate(Clearance.Restricted, 8).IsSuccess.ShouldBeTrue();
        duties[2].Scope(false).IsSuccess.ShouldBeTrue();
        demands[3].Move(rooms[2].Id.Value).IsSuccess.ShouldBeTrue();
        demands[1].Retire().IsSuccess.ShouldBeTrue();
        site.Given(duties[1]).Given(duties[2]).Given(demands[3]).Given(demands[1]);
        await site.CatchUp();
        return site;
    }

    private static IReadOnlyList<ProjectionRollup<TRow>> RollupsOf<TRow>()
        where TRow : class, IProjection<TRow>
        => TRow.Rollups;

    private static string Shown(RoomRow row)
        => $"{row.Name}: {Text(row.LowestClearance)}..{Text(row.Clearance)} rto={Text(row.Recovery)} cost={Text(row.Cost)} review={row.NextReview?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "null"} latest={row.Latest?.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "null"} code={row.LastCode ?? "null"}";

    private static List<string> Rows<TRow>(InMemoryReadModelStore<TRow> store)
        where TRow : class, IProjection<TRow>
        => [.. store.Rows.OrderBy(r => r.Key.Id).Select(r => $"{r.Key} v{r.Version}: " + string.Join("; ", TRow.Columns.Select(c => $"{c.Name}={Text(c.Value(r.Row))}")))];

    private static string Text(object? value) => value is IFormattable f ? f.ToString(null, System.Globalization.CultureInfo.InvariantCulture) : value?.ToString() ?? "null";
}
