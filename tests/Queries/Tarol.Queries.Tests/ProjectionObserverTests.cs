using Microsoft.Extensions.DependencyInjection;
using Tarol.Persistence;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

/// <summary>A projection host tells its observers what a written batch changed (the UI push of findings, N-10).</summary>
public sealed class ProjectionObserverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Recorder : IProjectionObserver
    {
        public List<ProjectionWritten> Told { get; } = [];

        public void Written(ProjectionWritten written) => Told.Add(written);
    }

    private sealed class Failing : IProjectionObserver
    {
        public void Written(ProjectionWritten written) => throw new InvalidOperationException("Test: the observer fails.");
    }

    private static Certificate Issue(string name) => Certificate.Issue(name, "ada", new DateOnly(2027, 1, 1), Renewal.Manual);

    [Fact]
    public async Task A_written_batch_names_the_tenants_of_the_rows_it_changed_and_no_other()
    {
        var test = ProjectionTest<CertificateFindingsRow>.Create();
        var recorder = new Recorder();
        var host = new ProjectionHost<CertificateFindingsRow>(test.Feed, test.ReadModels) { Observers = [recorder] };
        test.Given(Issue("shop"), A).Given(Issue("mail"), A);
        test.Given(Auction.Open("bob", "Lot", Now.AddDays(1), Now), B);              // another stream type, in tenant B: no row

        await host.CatchUp(Ct);

        var told = recorder.Told.ShouldHaveSingleItem();
        (told.Projection, told.Version, told.State).ShouldBe(("certificate-findings", 1, ProjectionState.Current));
        told.Tenants.ShouldBe([TenantA.Value]);
        told.Position.ShouldBe(host.Position);
    }

    [Fact]
    public async Task A_batch_that_changes_no_row_tells_nobody()
    {
        var test = ProjectionTest<CertificateFindingsRow>.Create();
        var recorder = new Recorder();
        var host = new ProjectionHost<CertificateFindingsRow>(test.Feed, test.ReadModels) { Observers = [recorder] };
        test.Given(Issue("shop"), B);
        await host.CatchUp(Ct);
        recorder.Told.Clear();

        test.Given(Auction.Open("bob", "Lot", Now.AddDays(1), Now), A);
        await host.CatchUp(Ct);

        recorder.Told.ShouldBeEmpty();
        host.Position.ShouldBe(await ProjectionHostTests.Head(test.Feed));
    }

    [Fact]
    public async Task A_failing_observer_stops_neither_the_projection_nor_the_next_observer()
    {
        var test = ProjectionTest<CertificateFindingsRow>.Create();
        var recorder = new Recorder();
        var host = new ProjectionHost<CertificateFindingsRow>(test.Feed, test.ReadModels) { Observers = [new Failing(), recorder] };
        test.Given(Issue("shop"), A);

        await host.CatchUp(Ct);

        recorder.Told.ShouldHaveSingleItem().Tenants.ShouldBe([TenantA.Value]);
        test.Rows(A).Count.ShouldBe(1);
    }

    [Fact]
    public async Task AddProjections_gives_every_host_the_observers_in_DI()
    {
        var services = new ServiceCollection();
        var recorder = new Recorder();
        services.AddSingleton<IProjectionObserver>(recorder);
        var json = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = TestJson.Default };
        new TarolBuilder(services, json, new EventCodec(json).Add<Auction>().Add<Lot>()).UseInMemoryStore().UseInMemoryReadModels()
            .AddProjections(p => p.Add<AuctionRow>());
        await using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<ProjectionHost<AuctionRow>>();
        host.Observers.ShouldBe([recorder]);

        var auction = Auction.Open("ada", "Lot", Now.AddDays(1), Now);
        (await provider.GetRequiredService<IAggregateStore>().Append(auction, 0, Context(B), default, Ct)).IsSuccess.ShouldBeTrue();
        await host.CatchUp(Ct);

        recorder.Told.ShouldHaveSingleItem().Tenants.ShouldBe([TenantB.Value]);
    }

    [Fact]
    public void A_rule_reads_its_projection_and_those_its_row_rolls_up_over()
    {
        var rule = new FindingRule<SupplierRow, Supplier>("supplier-unused", static (_, q) => q, static r => r.Id, static _ => FindingSeverity.Info,
            static _ => new Dictionary<string, string>());
        var plain = CertificateFindings.Rules[0];

        rule.Reads.ShouldBe(["suppliers", "platforms"]);
        plain.Reads.ShouldBe(["certificate-findings"]);
    }
}
