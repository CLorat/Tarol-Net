using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Queries.Npgsql.IntegrationTests.Setup;

namespace Tarol.Queries.Npgsql.IntegrationTests;

// Tarol Atlas D-21 in PostgreSQL (queries.md §26): bays (spaces) show the highest grade of the missions (processes) that claim them.
// The claims copy the mission's ratings; the bays roll them up with [Max] and [Min]. Types of their own: the rollup registry is per row type.

/// <summary>Declared lowest first; by name TopSecret would not be the highest.</summary>
public enum Grade
{
    Open,
    Internal,
    Confidential,
    TopSecret,
}

public enum ClaimState
{
    Active,
    Retired,
}

public partial class Mission : AggregateRoot<Mission>
{
    public static Mission Create(string name, Grade grade, int hours, decimal cost, bool inScope = true)
    {
        var mission = new Mission(Id<Mission>.New(Postgres.Now));
        mission.Raise(new Created(name, grade, hours, cost, inScope));
        return mission;
    }

    public Result Rate(Grade grade, int hours) => Raise(new Rated(grade, hours));

    public Result Scope(bool inScope) => Raise(new Scoped(inScope));

    public sealed record Created(string Name, Grade Grade, int Hours, decimal Cost, bool InScope) : Event;

    public sealed record Rated(Grade Grade, int Hours) : Event;

    public sealed record Scoped(bool InScope) : Event;

#pragma warning disable CA1822 // the mission decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(Rated e) { }

    private void On(Scoped e) { }
#pragma warning restore CA1822
}

public partial class Bay : AggregateRoot<Bay>
{
    public static Bay Create(string name)
    {
        var bay = new Bay(Id<Bay>.New(Postgres.Now));
        bay.Raise(new Created(name));
        return bay;
    }

    public sealed record Created(string Name) : Event;

#pragma warning disable CA1822 // the bay decides nothing; its event still needs its On handler
    private void On(Created e) { }
#pragma warning restore CA1822
}

public partial class Claim : AggregateRoot<Claim>
{
    public static Claim Create(Guid mission, Guid bay, string code, DateOnly review, DateTimeOffset since)
    {
        var claim = new Claim(Id<Claim>.New(Postgres.Now));
        claim.Raise(new Created(mission, bay, code, review, since));
        return claim;
    }

    public Result Move(Guid bay) => Raise(new Moved(bay));

    public Result Retire() => Raise(new Retired());

    public sealed record Created(Guid Mission, Guid Bay, string Code, DateOnly Review, DateTimeOffset Since) : Event;

    public sealed record Moved(Guid Bay) : Event;

    public sealed record Retired : Event;

#pragma warning disable CA1822 // the claim decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(Moved e) { }

    private void On(Retired e) { }
#pragma warning restore CA1822
}

[Projection("missions")]
public sealed partial record MissionRow(Guid Id, string Name, Grade Grade, int Hours, decimal Cost, bool InScope)
{
    public static MissionRow When(Mission.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.Grade, e.Hours, e.Cost, e.InScope);

    public MissionRow When(Mission.Rated e) => this with { Grade = e.Grade, Hours = e.Hours };

    public MissionRow When(Mission.Scoped e) => this with { InScope = e.InScope };
}

[Projection("claims")]
public sealed partial record ClaimRow(Guid Id, Guid Mission, Guid Bay, string Code, DateOnly Review, DateTimeOffset Since, ClaimState State)
{
    [From<MissionRow>(nameof(Mission), nameof(MissionRow.Grade))]
    public Grade MissionGrade { get; init; }

    [From<MissionRow>(nameof(Mission), nameof(MissionRow.Hours))]
    public int MissionHours { get; init; }

    [From<MissionRow>(nameof(Mission), nameof(MissionRow.Cost))]
    public decimal MissionCost { get; init; }

    [From<MissionRow>(nameof(Mission), nameof(MissionRow.InScope))]
    public bool MissionInScope { get; init; }

    /// <summary>A filter over a copied column.</summary>
    public bool Counts => State == ClaimState.Active && MissionInScope;

    public bool IsOpen => State == ClaimState.Active;

    public static ClaimRow When(Claim.Created e, RecordedEvent r) => new(r.StreamId, e.Mission, e.Bay, e.Code, e.Review, e.Since, ClaimState.Active);

    public ClaimRow When(Claim.Moved e) => this with { Bay = e.Bay };

    public ClaimRow When(Claim.Retired e) => this with { State = ClaimState.Retired };
}

[Projection("bays")]
public sealed partial record BayRow(Guid Id, [Sort] string Name)
{
    [Max<ClaimRow>(nameof(ClaimRow.Bay), nameof(ClaimRow.MissionGrade), Where = nameof(ClaimRow.Counts))]
    public Grade? Grade { get; init; }

    [Min<ClaimRow>(nameof(ClaimRow.Bay), nameof(ClaimRow.MissionGrade), Where = nameof(ClaimRow.Counts))]
    public Grade? LowestGrade { get; init; }

    [Min<ClaimRow>(nameof(ClaimRow.Bay), nameof(ClaimRow.MissionHours), Where = nameof(ClaimRow.Counts))]
    public int? Hours { get; init; }

    [Max<ClaimRow>(nameof(ClaimRow.Bay), nameof(ClaimRow.MissionCost))]
    public decimal? Cost { get; init; }

    [Min<ClaimRow>(nameof(ClaimRow.Bay), nameof(ClaimRow.Review), Where = nameof(ClaimRow.IsOpen))]
    public DateOnly? NextReview { get; init; }

    [Max<ClaimRow>(nameof(ClaimRow.Bay), nameof(ClaimRow.Since), Where = nameof(ClaimRow.IsOpen))]
    public DateTimeOffset? Latest { get; init; }

    [Max<ClaimRow>(nameof(ClaimRow.Bay), nameof(ClaimRow.Code), Where = nameof(ClaimRow.IsOpen))]
    public string? LastCode { get; init; }

    public static BayRow When(Bay.Created e, RecordedEvent r) => new(r.StreamId, e.Name);
}

/// <summary>[Max] and [Min] computed in PostgreSQL: the cases of the in-memory MaxMinTests, and rebuilds against incremental updates.</summary>
[Trait("Category", "Integration")]
public sealed class MaxMinTests(Postgres postgres)
{
    private static readonly DateOnly Day = new(2027, 3, 1);
    private static readonly DateTimeOffset Instant = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly string[] Names = ["a", "b", "c", "d"];
    private static readonly string[] Places = ["lab", "office", "hall"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Base(Setup setup, NpgsqlReadModels models, ProjectionOptions? options = null)
    {
        public Setup Setup { get; } = setup;

        public NpgsqlReadModels Models { get; } = models;

        public ProjectionHost<MissionRow> Missions { get; } = new(setup.Store, models.Store<MissionRow>(), options);

        public ProjectionHost<ClaimRow> Claims { get; } = new(setup.Store, models.Store<ClaimRow>(), options);

        public ProjectionHost<BayRow> Bays { get; } = new(setup.Store, models.Store<BayRow>(), options);

        public async Task<Base> Given<T>(T aggregate)
            where T : AggregateRoot<T>, IAggregateRoot<T>
        {
            await Setup.Commit(aggregate, TenantA);
            return this;
        }

        public async Task CatchUp()
        {
            for (var round = 0; round < 3; round++)
                foreach (var host in new ProjectionHost[] { Missions, Claims, Bays })
                    await Setup.CatchUp(host);
        }

        public async Task<BayRow> Bay(Bay bay) => (await Models.Store<BayRow>().Find(new RowKey(TenantA.Value, bay.Id.Value), Ct)).ShouldNotBeNull().Row;
    }

    [Fact]
    public async Task Adding_rerating_retiring_and_moving_claims_keep_the_highest_and_lowest_in_step_in_SQL()
    {
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels);
        var (lab, office, empty) = (Bay.Create("lab"), Bay.Create("office"), Bay.Create("empty"));
        var payroll = Mission.Create("payroll", Grade.Confidential, 24, 10m);
        var intranet = Mission.Create("intranet", Grade.Internal, 72, 2.5m);
        foreach (var aggregate in new object[] { lab, office, empty, payroll, intranet })
            await (aggregate is Bay b ? site.Given(b) : site.Given((Mission)aggregate));
        var a = Claim.Create(payroll.Id.Value, lab.Id.Value, "P-1", Day, Instant);
        var c = Claim.Create(intranet.Id.Value, lab.Id.Value, "I-1", Day.AddDays(-3), Instant.AddHours(1));
        await site.Given(a);
        await site.Given(c);
        await site.CatchUp();

        Shown(await site.Bay(lab)).ShouldBe("lab: Internal..Confidential rto=24 cost=10 review=2027-02-26 latest=2026-12-01T10:00 code=P-1");
        Shown(await site.Bay(empty)).ShouldBe("empty: null..null rto=null cost=null review=null latest=null code=null");   // never a default member
        var table = $"{setup.Schema}.rm_bays_v1";
        (await postgres.Scalar($"SELECT count(*) FROM {table} WHERE grade = 2 AND (doc->>'grade') = '2' AND hours = 24 AND cost = 10 " +
                               $"AND next_review = '2027-02-26' AND latest = '2026-12-01T10:00:00Z' AND last_code = 'P-1'"))
            .ShouldBe(1L);                                                                          // column and document agree
        (await postgres.Scalar($"SELECT count(*) FROM {table} WHERE grade IS NULL AND lowest_grade IS NULL AND cost IS NULL AND name = 'empty'")).ShouldBe(1L);

        payroll.Rate(Grade.TopSecret, 4).IsSuccess.ShouldBeTrue();                                  // re-rated upstream: the copy changes
        await site.Given(payroll);
        await site.CatchUp();
        Shown(await site.Bay(lab)).ShouldBe("lab: Internal..TopSecret rto=4 cost=10 review=2027-02-26 latest=2026-12-01T10:00 code=P-1");

        intranet.Scope(false).IsSuccess.ShouldBeTrue();                                             // the where reads a copy
        await site.Given(intranet);
        await site.CatchUp();
        Shown(await site.Bay(lab)).ShouldBe("lab: TopSecret..TopSecret rto=4 cost=10 review=2027-02-26 latest=2026-12-01T10:00 code=P-1");

        a.Retire().IsSuccess.ShouldBeTrue();                                                        // stops matching the where
        await site.Given(a);
        await site.CatchUp();
        Shown(await site.Bay(lab)).ShouldBe("lab: null..null rto=null cost=10 review=2027-02-26 latest=2026-12-01T10:00 code=I-1");

        c.Move(office.Id.Value).IsSuccess.ShouldBeTrue();                                           // moved: both bays
        await site.Given(c);
        await site.CatchUp();
        Shown(await site.Bay(lab)).ShouldBe("lab: null..null rto=null cost=10 review=null latest=null code=null");
        Shown(await site.Bay(office)).ShouldBe("office: null..null rto=null cost=2.5 review=2027-02-26 latest=2026-12-01T10:00 code=I-1");
    }

    [Fact]
    public async Task A_claim_added_before_its_bay_is_rolled_up_once_the_bay_row_is_written()
    {
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels);
        var lab = Bay.Create("lab");
        var high = Mission.Create("high", Grade.TopSecret, 1, 1m);
        var mid = Mission.Create("mid", Grade.Confidential, 1, 1m);
        await site.Given(high);
        await site.Given(mid);
        await site.Given(Claim.Create(mid.Id.Value, lab.Id.Value, "M", Day, Instant));
        await site.Given(Claim.Create(high.Id.Value, lab.Id.Value, "H", Day, Instant));
        await site.CatchUp();

        await site.Given(lab);
        await site.CatchUp();

        (await site.Bay(lab)).Grade.ShouldBe(Grade.TopSecret);                                      // by name: Confidential
        (await site.Bay(lab)).LowestGrade.ShouldBe(Grade.Confidential);
    }

    [Fact]
    public async Task Erasing_a_claim_removes_it_from_its_bays_max()
    {
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels);
        var lab = Bay.Create("lab");
        var (payroll, intranet) = (Mission.Create("payroll", Grade.Confidential, 24, 10m), Mission.Create("intranet", Grade.Internal, 72, 2.5m));
        var a = Claim.Create(payroll.Id.Value, lab.Id.Value, "P-1", Day, Instant);
        await site.Given(lab);
        await site.Given(payroll);
        await site.Given(intranet);
        await site.Given(a);
        await site.Given(Claim.Create(intranet.Id.Value, lab.Id.Value, "I-1", Day, Instant));
        await site.CatchUp();
        var services = new ServiceCollection().AddSingleton<IReadModels>(setup.ReadModels).AddSingleton<IDataProtectionStore>(setup.Store).BuildServiceProvider();

        await new ProjectionEraser<ClaimRow>(services).Deleted([new StreamRef(TenantA.Value, Projections.StreamTypeOf<Claim>(), a.Id.Value)], Ct);

        (await site.Bay(lab)).Grade.ShouldBe(Grade.Internal);
        (await site.Bay(lab)).Cost.ShouldBe(2.5m);
    }

    [Fact]
    public async Task A_max_column_filters_and_ranges_in_SQL()
    {
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels);
        var missions = new[] { Grade.Open, Grade.TopSecret, Grade.Confidential }.Select(g => Mission.Create(g.ToString(), g, 1, 1m)).ToList();
        var bays = Names.Select(Bay.Create).ToList();
        foreach (var mission in missions)
            await site.Given(mission);
        foreach (var bay in bays)
            await site.Given(bay);
        foreach (var (bay, mission) in new[] { (0, 0), (1, 1), (1, 0), (2, 2) })
            await site.Given(Claim.Create(missions[mission].Id.Value, bays[bay].Id.Value, "x", Day, Instant));
        await site.CatchUp();
        var store = setup.ReadModels.Store<BayRow>();

        (await store.All(Query(TenantA) with { Filters = [new ColumnFilter("grade", Grade.TopSecret)] })).Select(r => r.Name).ShouldBe(["b"]);
        (await store.All(Query(TenantA) with { Filters = [new ColumnFilter("grade", null)] })).Select(r => r.Name).ShouldBe(["d"]);
        (await store.All(Query(TenantA) with { Ranges = [new RangeFilter("grade", RangeBound.AtLeast, Grade.Confidential)], Sort = "name" }))
            .Select(r => r.Name).ShouldBe(["b", "c"]);
    }

    [Fact]
    public async Task Rebuilding_the_bays_alone_gives_the_rows_of_the_incremental_updates()
    {
        var setup = await postgres.Create();
        await History(setup);

        var rebuild = new Base(setup, new NpgsqlReadModels(postgres.DataSource, Postgres.Json, setup.Schema + "_r"), new ProjectionOptions { Batch = 2 });
        await setup.CatchUp(rebuild.Missions);
        await setup.CatchUp(rebuild.Claims);
        await setup.CatchUp(rebuild.Bays);

        (await Rows<BayRow>(rebuild.Models)).ShouldBe(await Rows<BayRow>(setup.ReadModels));
        (await setup.ReadModels.Store<BayRow>().All(Query(TenantA))).ShouldContain(r => r.Grade != null);
    }

    [Fact]
    public async Task Rebuilding_the_claims_alone_gives_the_rows_of_the_incremental_updates()
    {
        var setup = await postgres.Create();
        await History(setup);

        var rebuild = new Base(setup, new NpgsqlReadModels(postgres.DataSource, Postgres.Json, setup.Schema + "_r"), new ProjectionOptions { Batch = 2 });
        await setup.CatchUp(rebuild.Missions);
        await setup.CatchUp(rebuild.Bays);
        (await rebuild.Models.Store<BayRow>().All(Query(TenantA))).ShouldAllBe(r => r.Grade == null);
        await rebuild.CatchUp();

        (await Rows<BayRow>(rebuild.Models)).ShouldBe(await Rows<BayRow>(setup.ReadModels));
    }

    /// <summary>Claims added, re-rated upstream, moved, retired, a mission scoped out: every host current.</summary>
    private static async Task History(Setup setup)
    {
        var site = new Base(setup, setup.ReadModels, new ProjectionOptions { Batch = 2 });
        var bays = Places.Select(Bay.Create).ToList();
        var missions = new[] { ("payroll", Grade.Confidential, 24, 10m), ("intranet", Grade.Internal, 72, 2.5m), ("vault", Grade.TopSecret, 1, 99m) }
            .Select(m => Mission.Create(m.Item1, m.Item2, m.Item3, m.Item4)).ToList();
        var claims = new[] { (0, 0, "P-1"), (1, 0, "I-1"), (2, 1, "V-1"), (0, 1, "P-2"), (1, 2, "I-2") }
            .Select((c, i) => Claim.Create(missions[c.Item1].Id.Value, bays[c.Item2].Id.Value, c.Item3, Day.AddDays(i), Instant.AddMinutes(i))).ToList();
        await site.Given(claims[0]);                                                                // a claim before its bay and mission
        foreach (var bay in bays)
            await site.Given(bay);
        foreach (var mission in missions)
            await site.Given(mission);
        foreach (var claim in claims.Skip(1))
            await site.Given(claim);
        await site.CatchUp();
        missions[1].Rate(Grade.Confidential, 8).IsSuccess.ShouldBeTrue();
        missions[2].Scope(false).IsSuccess.ShouldBeTrue();
        claims[3].Move(bays[2].Id.Value).IsSuccess.ShouldBeTrue();
        claims[1].Retire().IsSuccess.ShouldBeTrue();
        await site.Given(missions[1]);
        await site.Given(missions[2]);
        await site.Given(claims[3]);
        await site.Given(claims[1]);
        await site.CatchUp();
    }

    private static string Shown(BayRow row)
        => $"{row.Name}: {Text(row.LowestGrade)}..{Text(row.Grade)} rto={Text(row.Hours)} cost={Text(row.Cost)} " +
           $"review={row.NextReview?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "null"} " +
           $"latest={row.Latest?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture) ?? "null"} code={row.LastCode ?? "null"}";

    private static async Task<List<string>> Rows<TRow>(NpgsqlReadModels models)
        where TRow : class, IProjection<TRow>
    {
        var rows = new List<string>();
        foreach (var row in await models.Store<TRow>().All(Query(TenantA)))
            rows.Add(string.Join("; ", TRow.Columns.Select(c => $"{c.Name}={Text(c.Value(row))}")));
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private static string Text(object? value) => value is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : value?.ToString() ?? "null";
}
