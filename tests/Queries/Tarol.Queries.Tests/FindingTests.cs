using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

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
        var certificate = new Certificate(Id<Certificate>.New(Now));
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

/// <summary>The certificates' findings row: what the conditions read, and the part of each that does not depend on the clock.</summary>
[Projection("certificate-findings")]
public sealed partial record CertificateFindingsRow(Guid Id, string Name, string Owner, DateOnly Expires, Renewal Renewal, bool Revoked)
{
    /// <summary>certificate-expiring and certificate-expired: the certificate is not revoked (the rest is today's).</summary>
    public bool Live => !Revoked;

    public static CertificateFindingsRow When(Certificate.Issued e, RecordedEvent r) => new(r.StreamId, e.Name, e.Owner, e.Expires, e.Renewal, false);

    public CertificateFindingsRow When(Certificate.Renewed e) => this with { Expires = e.Expires };

    public CertificateFindingsRow When(Certificate.Revoked e) => this with { Revoked = true };
}

/// <summary>What Tarol-Language generates for two findings, written by hand.</summary>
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

/// <summary>An access that answers one scope for every aggregate (null: may read none).</summary>
internal sealed class FixedAccess(ListScope? scope) : IFindingAccess
{
    public ValueTask<ListScope?> Scope<TAggregate>(CancellationToken cancellationToken)
        where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
        => ValueTask.FromResult(scope);
}

/// <summary>Findings over the in-memory read store (the Npgsql store answers alike: Tarol.Queries.Npgsql.IntegrationTests).</summary>
public sealed class FindingTests
{
    private static readonly DateOnly Today = new(2026, 12, 6);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (ProjectionTest<CertificateFindingsRow> Test, Findings Findings) Create()
    {
        var test = ProjectionTest<CertificateFindingsRow>.Create();
        var registry = new FindingRegistry().Add(CertificateFindings.Rules);
        return (test, new Findings(registry, test.Models, new ProjectionPositions(test.Models, [test.Host], TimeProvider.System)));
    }

    private static async Task<List<string>> List(Findings findings, DateOnly today, IFindingAccess? access = null, Func<FindingsQuery, FindingsQuery>? with = null)
    {
        var query = new FindingsQuery(TenantA.Value, new FindingClock(today, new DateTimeOffset(today, TimeOnly.MinValue, TimeSpan.Zero)));
        var result = await findings.List(with?.Invoke(query) ?? query, access ?? new FixedAccess(ListScope.All), Ct);
        result.TryGetValue(out FindingsPage? page).ShouldBeTrue(result.ToString());
        return [.. page!.Items.Select(f => $"{f.Severity} {f.Code} {f.Values["certificate"]} {f.Values["expires"]}")];
    }

    [Fact]
    public async Task A_finding_appears_after_the_event_that_causes_it_and_goes_after_the_one_that_resolves_it()
    {
        var (test, findings) = Create();
        var shop = Certificate.Issue("shop", "ada", Today.AddDays(90), Renewal.Manual);
        test.Given(shop, A);
        await test.CatchUp();
        (await List(findings, Today)).ShouldBeEmpty();

        shop.Renew(Today.AddDays(10)).IsSuccess.ShouldBeTrue();             // a renewal that moved the day close: caused
        test.Given(shop, A);
        await test.CatchUp();
        (await List(findings, Today)).ShouldBe(["Warning certificate-expiring shop 2026-12-16"]);

        shop.Revoke().IsSuccess.ShouldBeTrue();                             // revoked: resolved
        test.Given(shop, A);
        await test.CatchUp();
        (await List(findings, Today)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_rule_may_select_by_part_of_a_text()
    {
        var test = ProjectionTest<CertificateFindingsRow>.Create();
        var rule = new FindingRule<CertificateFindingsRow, Certificate>("certificate-of-test", static (_, q) => q with { Texts = [new TextFilter("TEST", ["name"])] },
            static r => r.Id, static _ => FindingSeverity.Info, static r => new Dictionary<string, string> { ["certificate"] = r.Name, ["expires"] = FindingValues.Of(r.Expires) });
        test.Given(Certificate.Issue("shop", "ada", Today, Renewal.Manual), A);
        test.Given(Certificate.Issue("shop-test", "ada", Today, Renewal.Manual), A);
        await test.CatchUp();
        var findings = new Findings(new FindingRegistry().Add(rule), test.Models, new ProjectionPositions(test.Models, [test.Host], TimeProvider.System));

        (await List(findings, Today)).ShouldHaveSingleItem().ShouldContain("shop-test");
    }

    [Fact]
    public async Task A_projection_test_lists_the_findings_of_its_rows_for_every_caller_in_process()
    {
        var test = ProjectionTest<CertificateFindingsRow>.Create();
        test.Given(Certificate.Issue("shop", "ada", Today.AddDays(3), Renewal.Manual), A);
        test.Given(Certificate.Issue("blog", "bob", Today.AddDays(-1), Renewal.Automatic), A);
        await test.CatchUp();

        var clock = FindingClock.At(new DateTimeOffset(Today, new TimeOnly(12, 0), TimeSpan.Zero), TimeZoneInfo.Utc);
        var page = (await test.Findings(CertificateFindings.Rules).List(new FindingsQuery(TenantA.Value, clock), FindingAccess.All, Ct)).GetValueOrThrow();

        page.Items.Select(f => $"{f.Code} {f.Values["certificate"]}").ShouldBe(["certificate-expired blog", "certificate-expiring shop"]);
        (await FindingAccess.All.Scope<Certificate>(Ct)).ShouldBe(ListScope.All);
    }

    [Fact]
    public async Task A_time_dependent_finding_changes_with_today_and_not_otherwise()
    {
        var (test, findings) = Create();
        test.Given(Certificate.Issue("shop", "ada", Today.AddDays(31), Renewal.Automatic), A);
        await test.CatchUp();
        var rows = test.Rows(A).ToList();

        (await List(findings, Today)).ShouldBeEmpty();
        (await List(findings, Today)).ShouldBeEmpty();                      // asked again: the same
        (await List(findings, Today.AddDays(1))).ShouldBe(["Info certificate-expiring shop 2027-01-06"]);  // 30 days left: within
        (await List(findings, Today.AddDays(31))).ShouldBe(["Info certificate-expiring shop 2027-01-06"]); // the last day: still valid
        (await List(findings, Today.AddDays(32))).ShouldBe(["Error certificate-expired shop 2027-01-06"]);  // the day after: expired
        test.Rows(A).ShouldBe(rows);                                          // no row was written: only today moved
    }

    [Fact]
    public async Task Read_access_hides_the_findings_of_rows_the_caller_may_not_read()
    {
        var (test, findings) = Create();
        test.Given(Certificate.Issue("ada's", "ada", Today.AddDays(1), Renewal.Manual), A);
        test.Given(Certificate.Issue("bob's", "bob", Today.AddDays(2), Renewal.Manual), A);
        test.Given(Certificate.Issue("elsewhere", "ada", Today.AddDays(1), Renewal.Manual), B);
        await test.CatchUp();

        (await List(findings, Today)).Count.ShouldBe(2);                     // tenant A only
        (await List(findings, Today, new FixedAccess(ListScope.Where("owner", "ada")))).ShouldBe(["Warning certificate-expiring ada's 2026-12-07"]);
        (await List(findings, Today, new FixedAccess(ListScope.None))).ShouldBeEmpty();
        (await List(findings, Today, new FixedAccess(null))).ShouldBeEmpty();  // no Read<Certificate>
    }

    [Fact]
    public async Task Findings_are_sorted_errors_first_and_filtered_by_code_severity_aggregate_and_id()
    {
        var (test, findings) = Create();
        var expired = Certificate.Issue("old", "ada", Today.AddDays(-1), Renewal.Automatic);
        test.Given(Certificate.Issue("soon", "ada", Today.AddDays(5), Renewal.Automatic), A);
        test.Given(expired, A);
        test.Given(Certificate.Issue("manual", "ada", Today, Renewal.Manual), A);
        await test.CatchUp();

        (await List(findings, Today)).ShouldBe(["Error certificate-expired old 2026-12-05", "Warning certificate-expiring manual 2026-12-06",
            "Info certificate-expiring soon 2026-12-11"]);
        (await List(findings, Today, with: q => q with { Codes = ["certificate-expired"] })).ShouldBe(["Error certificate-expired old 2026-12-05"]);
        (await List(findings, Today, with: q => q with { Severities = [FindingSeverity.Info] })).ShouldBe(["Info certificate-expiring soon 2026-12-11"]);
        (await List(findings, Today, with: q => q with { Aggregates = ["Lot"] })).ShouldBeEmpty();
        (await List(findings, Today, with: q => q with { Id = expired.Id.Value })).ShouldBe(["Error certificate-expired old 2026-12-05"]);
    }

    [Fact]
    public async Task Pages_follow_the_cursor_count_and_refuse_a_cursor_of_other_filters()
    {
        var (test, findings) = Create();
        for (var i = 0; i < 5; i++)
            test.Given(Certificate.Issue($"c{i}", "ada", Today.AddDays(i), Renewal.Manual), A);
        await test.CatchUp();
        var clock = new FindingClock(Today, Now);
        var all = new FindingsQuery(TenantA.Value, clock) { Limit = 2, Count = true };

        var seen = new List<Guid>();
        string? after = null;
        do
        {
            var result = await findings.List(all with { After = after }, new FixedAccess(ListScope.All), Ct);
            result.TryGetValue(out FindingsPage? page).ShouldBeTrue(result.ToString());
            page!.Total.ShouldBe(5);
            seen.AddRange(page.Items.Select(f => f.Id));
            after = page.Next;
        }
        while (after is not null);
        seen.Distinct().Count().ShouldBe(5);

        var first = await findings.List(all, new FixedAccess(ListScope.All), Ct);
        first.TryGetValue(out FindingsPage? one).ShouldBeTrue();
        var other = await findings.List(all with { Codes = ["certificate-expiring"], After = one!.Next }, new FixedAccess(ListScope.All), Ct);
        other.TryGetValue(out Violation? violation).ShouldBeTrue();
        violation.ShouldBeOfType<Invalid>().Errors.Single().Field.ShouldBe("after");
        (await findings.List(all with { Limit = 0 }, new FixedAccess(ListScope.All), Ct)).IsSuccess.ShouldBeFalse();
        var again = await findings.List(all, new FixedAccess(ListScope.All), Ct);
        again.TryGetValue(out FindingsPage? same).ShouldBeTrue();
        same!.ETag.ShouldBe(one.ETag);                                       // unchanged findings: the same tag
    }

    [Fact]
    public async Task More_findings_than_the_bound_ask_to_filter()
    {
        var (test, _) = Create();
        for (var i = 0; i < 4; i++)
            test.Given(Certificate.Issue($"c{i}", "ada", Today, Renewal.Manual), A);
        await test.CatchUp();
        var registry = new FindingRegistry { MaxFindings = 3 }.Add(CertificateFindings.Rules);
        var findings = new Findings(registry, test.Models, new ProjectionPositions(test.Models, [test.Host], TimeProvider.System));

        var result = await findings.List(new FindingsQuery(TenantA.Value, new FindingClock(Today, Now)), new FixedAccess(ListScope.All), Ct);
        result.TryGetValue(out Violation? violation).ShouldBeTrue();
        violation.ShouldBeOfType<Invalid>().Errors.Single().Code.ShouldBe("Findings.TooMany");
    }

    [Fact]
    public void A_code_is_kebab_case_and_added_once()
    {
        Should.Throw<ArgumentException>(() => new FindingRule<CertificateFindingsRow, Certificate>("CertificateExpired",
            static (_, q) => q, static r => r.Id, static _ => FindingSeverity.Info, static _ => new Dictionary<string, string>()));
        Should.Throw<InvalidOperationException>(() => new FindingRegistry().Add(CertificateFindings.Rules).Add(CertificateFindings.Rules[0]));
    }

    [Fact]
    public async Task Strict_bounds_exclude_the_bound_itself()
    {
        var (test, _) = Create();
        test.Given(Certificate.Issue("today", "ada", Today, Renewal.Manual), A);
        await test.CatchUp();
        async Task<int> Count(RangeBound bound) => (await test.Search(new ListQuery(TenantA.Value) { Ranges = [new("expires", bound, Today)] })).TryGetValue(out Page<CertificateFindingsRow>? p) ? p.Items.Count : -1;

        (await Count(RangeBound.AtMost)).ShouldBe(1);
        (await Count(RangeBound.AtLeast)).ShouldBe(1);
        (await Count(RangeBound.Below)).ShouldBe(0);
        (await Count(RangeBound.Above)).ShouldBe(0);
        RangeBounds.Operator(RangeBound.Below).ShouldBe("<");
        FindingClock.At(new DateTimeOffset(2026, 12, 6, 23, 30, 0, TimeSpan.Zero), TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin")).Today
            .ShouldBe(new DateOnly(2026, 12, 7));                            // 00:30 in Berlin
    }
}
