using System.Diagnostics;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Queries.Npgsql.IntegrationTests.Setup;

namespace Tarol.Queries.Npgsql.IntegrationTests;

public enum Renewal
{
    Manual,
    Automatic,
}

/// <summary>A certificate: it expires on a day, it is renewed (a new day) or revoked.</summary>
public partial class Certificate : AggregateRoot<Certificate>
{
    public static Certificate Issue(string name, string owner, DateOnly expires, Renewal renewal)
    {
        var certificate = new Certificate(Id<Certificate>.New(Postgres.Now));
        certificate.Raise(new Issued(name, owner, expires, renewal));
        return certificate;
    }

    public Result Renew(DateOnly expires) => Raise(new Renewed(expires));

    public Result Revoke() => Raise(new Revoked());

    public sealed record Issued(string Name, string Owner, DateOnly Expires, Renewal Renewal) : Event;

    public sealed record Renewed(DateOnly Expires) : Event;

    public sealed record Revoked : Event;

#pragma warning disable CA1822 // the tests decide nothing on the certificate; its events still need their On handlers
    private void On(Issued e) { }

    private void On(Renewed e) { }

    private void On(Revoked e) { }
#pragma warning restore CA1822
}

/// <summary>The certificates' findings row (as Tarol-Language generates one): the columns the conditions read and the clock-free part.</summary>
[Projection("certificate-findings")]
public sealed partial record CertificateFindingsRow(Guid Id, string Name, string Owner, [Sort] DateOnly Expires, Renewal Renewal, bool Revoked)
{
    public bool Live => !Revoked;

    public static CertificateFindingsRow When(Certificate.Issued e, RecordedEvent r) => new(r.StreamId, e.Name, e.Owner, e.Expires, e.Renewal, false);

    public CertificateFindingsRow When(Certificate.Renewed e) => this with { Expires = e.Expires };

    public CertificateFindingsRow When(Certificate.Revoked e) => this with { Revoked = true };
}

internal static class CertificateFindings
{
    public static readonly FindingRule[] Rules =
    [
        new FindingRule<CertificateFindingsRow, Certificate>("certificate-expired",
            static (c, q) => q with { Filters = [new("live", true)], Ranges = [new("expires", RangeBound.Below, c.Today)] },
            static r => r.Id,
            static _ => FindingSeverity.Error,
            static r => new Dictionary<string, string> { ["certificate"] = r.Name, ["expires"] = FindingValues.Of(r.Expires) }),
        new FindingRule<CertificateFindingsRow, Certificate>("certificate-expiring",
            static (c, q) => q with
            {
                Filters = [new("live", true)],
                Ranges = [new("expires", RangeBound.AtLeast, c.Today), new("expires", RangeBound.AtMost, c.Today.AddDays(30))],
            },
            static r => r.Id,
            static r => r.Renewal == Renewal.Manual ? FindingSeverity.Warning : FindingSeverity.Info,
            static r => new Dictionary<string, string> { ["certificate"] = r.Name, ["expires"] = FindingValues.Of(r.Expires) }),
    ];
}

internal sealed class FixedAccess(ListScope? scope) : IFindingAccess
{
    public ValueTask<ListScope?> Scope<TAggregate>(CancellationToken cancellationToken)
        where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
        => ValueTask.FromResult(scope);
}

/// <summary>Findings over the PostgreSQL read tables: the conditions run in SQL with today as a parameter, and answer like the in-memory store.</summary>
[Trait("Category", "Integration")]
public sealed class FindingTests(Postgres postgres)
{
    private static readonly DateOnly Today = new(2026, 12, 6);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Findings Over(IReadModels models, ProjectionHost host, int max = 10_000)
        => new(new FindingRegistry { MaxFindings = max }.Add(CertificateFindings.Rules), models, new ProjectionPositions(models, [host], TimeProvider.System));

    private static async Task<List<string>> List(Findings findings, DateOnly today, IFindingAccess? access = null)
    {
        var result = await findings.List(new FindingsQuery(TenantA.Value, new FindingClock(today, Postgres.Now)), access ?? new FixedAccess(ListScope.All), Ct);
        result.TryGetValue(out FindingsPage? page).ShouldBeTrue(result.ToString());
        return [.. page!.Items.Select(f => $"{f.Severity} {f.Code} {f.Values["certificate"]} {f.Values["expires"]}")];
    }

    [Fact]
    public async Task A_finding_appears_after_the_causing_event_and_goes_after_the_resolving_one()
    {
        var setup = await postgres.Create();
        var host = setup.Host<CertificateFindingsRow>();
        var findings = Over(setup.ReadModels, host);
        var shop = Certificate.Issue("shop", "ada", Today.AddDays(90), Renewal.Manual);
        await setup.Commit(shop, TenantA);
        await setup.CatchUp(host);
        (await List(findings, Today)).ShouldBeEmpty();

        shop.Renew(Today.AddDays(10)).IsSuccess.ShouldBeTrue();
        await setup.Commit(shop, TenantA);
        await setup.CatchUp(host);
        (await List(findings, Today)).ShouldBe(["Warning certificate-expiring shop 2026-12-16"]);

        shop.Revoke().IsSuccess.ShouldBeTrue();
        await setup.Commit(shop, TenantA);
        await setup.CatchUp(host);
        (await List(findings, Today)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_time_dependent_finding_changes_with_today_only_and_answers_like_the_in_memory_store()
    {
        var setup = await postgres.Create();
        var host = setup.Host<CertificateFindingsRow>();
        await setup.Commit(Certificate.Issue("shop", "ada", Today.AddDays(31), Renewal.Automatic), TenantA);
        await setup.Commit(Certificate.Issue("today", "bob", Today, Renewal.Manual), TenantA);
        await setup.Commit(Certificate.Issue("other", "ada", Today, Renewal.Manual), TenantB);
        await setup.CatchUp(host);
        var findings = Over(setup.ReadModels, host);
        var memory = ProjectionTest<CertificateFindingsRow>.Over(setup.Store);
        await setup.CatchUp(memory.Host);
        var inMemory = Over(memory.Models, memory.Host);
        var head = await setup.Head();

        foreach (var day in new[] { -1, 0, 1, 31, 32 }.Select(d => Today.AddDays(d)))
            (await List(findings, day)).ShouldBe(await List(inMemory, day), $"on {day}");
        (await List(findings, Today)).ShouldBe(["Warning certificate-expiring today 2026-12-06"]);
        (await List(findings, Today.AddDays(1))).ShouldBe(["Error certificate-expired today 2026-12-06", "Info certificate-expiring shop 2027-01-06"]);
        (await setup.Head()).ShouldBe(head);                                  // nothing was written: only today moved
    }

    [Fact]
    public async Task Read_access_hides_the_findings_of_rows_the_caller_may_not_read()
    {
        var setup = await postgres.Create();
        var host = setup.Host<CertificateFindingsRow>();
        await setup.Commit(Certificate.Issue("ada's", "ada", Today.AddDays(1), Renewal.Manual), TenantA);
        await setup.Commit(Certificate.Issue("bob's", "bob", Today.AddDays(2), Renewal.Manual), TenantA);
        await setup.CatchUp(host);
        var findings = Over(setup.ReadModels, host);

        (await List(findings, Today)).Count.ShouldBe(2);
        (await List(findings, Today, new FixedAccess(ListScope.Where("owner", "ada")))).ShouldBe(["Warning certificate-expiring ada's 2026-12-07"]);
        (await List(findings, Today, new FixedAccess(ListScope.None))).ShouldBeEmpty();
        (await List(findings, Today, new FixedAccess(null))).ShouldBeEmpty();
    }

    [Fact]
    public async Task Strict_bounds_are_strict_in_sql()
    {
        var setup = await postgres.Create();
        var host = setup.Host<CertificateFindingsRow>();
        await setup.Commit(Certificate.Issue("today", "ada", Today, Renewal.Manual), TenantA);
        await setup.CatchUp(host);
        var store = setup.ReadModels.Store<CertificateFindingsRow>();
        async Task<int> Count(RangeBound bound) => (await store.All(Query(TenantA) with { Ranges = [new("expires", bound, Today)] })).Count;

        (await Count(RangeBound.AtMost)).ShouldBe(1);
        (await Count(RangeBound.Below)).ShouldBe(0);
        (await Count(RangeBound.AtLeast)).ShouldBe(1);
        (await Count(RangeBound.Above)).ShouldBe(0);
    }

    /// <summary>
    /// Where findings are evaluated (docs/architecture/queries.md §Findings): over 100,000 rows of one tenant with 1,000 findings,
    /// (a) the findings query in SQL (a bool column and today's ranges), (b) reading every row and evaluating the condition in
    /// C# (what a client or a per-item member over the whole list does), (c) rewriting every row (what a materialized findings
    /// projection's daily job writes). Minimum of 5 runs. Runs with TAROL_MEASURE=1 only (seeding takes a while).
    /// </summary>
    [Fact]
    public async Task Measure_where_findings_are_evaluated()
    {
        if (Environment.GetEnvironmentVariable("TAROL_MEASURE") != "1")
            return;
        const int rows = 100_000;
        var setup = await postgres.Create();
        var store = setup.ReadModels.Store<CertificateFindingsRow>();
        await store.Prepare(Ct);
        var batch = new List<Versioned<CertificateFindingsRow>>(rows);
        for (var i = 0; i < rows; i++)
        {
            var id = Guid.CreateVersion7();
            // 1 in 100 expires within 30 days (half of them already expired); the rest in one to three years
            var expires = i % 100 == 0 ? Today.AddDays(i % 200 == 0 ? -5 : 20) : Today.AddDays(400 + i % 700);
            batch.Add(new(new RowKey(TenantA.Value, id), 1, new CertificateFindingsRow(id, $"c{i}", i % 2 == 0 ? "ada" : "bob", expires, Renewal.Manual, false)));
        }
        (await store.Write(new ProjectionBatch<CertificateFindingsRow>(batch, GlobalPosition.Start, new GlobalPosition(1, 1), ProjectionState.Current), Ct)).ShouldBeTrue();
        await postgres.Execute($"ANALYZE {setup.Schema}.rm_certificate_findings_v1");
        var findings = Over(setup.ReadModels, setup.Host<CertificateFindingsRow>());

        async Task<TimeSpan> Min(Func<Task<int>> run, int expected)
        {
            var best = TimeSpan.MaxValue;
            for (var i = 0; i < 6; i++)
            {
                var watch = Stopwatch.StartNew();
                (await run()).ShouldBe(expected);
                if (i > 0 && watch.Elapsed < best)                            // the first run warms the pool and the plan
                    best = watch.Elapsed;
            }
            return best;
        }

        var sql = await Min(async () => (await findings.List(new FindingsQuery(TenantA.Value, new FindingClock(Today, Postgres.Now)) { Limit = 50, Count = true },
            new FixedAccess(ListScope.All), Ct)).TryGetValue(out FindingsPage? page) ? (int)page.Total!.Value : -1, rows / 100);
        var one = await Min(async () => (await findings.List(new FindingsQuery(TenantA.Value, new FindingClock(Today, Postgres.Now)) { Id = batch[0].Row.Id },
            new FixedAccess(ListScope.All), Ct)).TryGetValue(out FindingsPage? page) ? page.Items.Count : -1, 1);
        var all = await Min(async () =>
        {
            var n = 0;
            foreach (var r in await store.All(Query(TenantA) with { Limit = ListQuery.MaxLimit }))
                if (r.Live && r.Expires <= Today.AddDays(30))
                    n++;
            return n;
        }, rows / 100);
        var rewrite = await Min(async () =>
        {
            await store.Replace(batch, Ct);
            return batch.Count;
        }, rows);
        TestContext.Current.SendDiagnosticMessage($"findings over {rows} rows: sql {sql.TotalMilliseconds:F1} ms, one item {one.TotalMilliseconds:F1} ms, "
            + $"all rows in C# {all.TotalMilliseconds:F1} ms, rewrite every row {rewrite.TotalMilliseconds:F1} ms");
        Console.WriteLine($"MEASURE findings over {rows} rows: sql {sql.TotalMilliseconds:F1} ms, one item {one.TotalMilliseconds:F1} ms, "
            + $"all rows in C# {all.TotalMilliseconds:F1} ms, rewrite every row {rewrite.TotalMilliseconds:F1} ms");
    }
}
