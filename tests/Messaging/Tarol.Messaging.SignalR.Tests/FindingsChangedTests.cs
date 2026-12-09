using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Queries;
using Tarol.StronglyTypedId;

namespace Tarol.Messaging.SignalR.Tests;

/// <summary>A sensor that goes silent and speaks again (ThermoSphere's silent sensors, reduced).</summary>
public partial class Sensor : AggregateRoot<Sensor>
{
    public static Sensor Install(string name)
    {
        var sensor = new Sensor(Id<Sensor>.New(TimeProvider.System));
        sensor.Raise(new Installed(name));
        return sensor;
    }

    public Tarol.Results.Result Silence() => Raise(new Silenced());

    public sealed record Installed(string Name) : Event;

    public sealed record Silenced : Event;

#pragma warning disable CA1822 // the tests decide nothing on the sensor; its events still need their On handlers
    private void On(Installed e) { }

    private void On(Silenced e) { }
#pragma warning restore CA1822
}

/// <summary>The sensors' findings row.</summary>
[Projection("sensor-findings")]
public sealed partial record SensorFindingsRow(Guid Id, string Name, bool Silent)
{
    public static SensorFindingsRow When(Sensor.Installed e, RecordedEvent r) => new(r.StreamId, e.Name, false);

    public SensorFindingsRow When(Sensor.Silenced e) => this with { Silent = true };
}

/// <summary>A projection no finding reads.</summary>
[Projection("sensor-names")]
public sealed partial record SensorNameRow(Guid Id, string Name)
{
    public static SensorNameRow When(Sensor.Installed e, RecordedEvent r) => new(r.StreamId, e.Name);
}

/// <summary>
/// The findings-changed UI event (Tarol-Language N-10, ThermoSphere gap 48): a projection a finding reads writes rows, and the
/// subscribers of the tenant are told, once per interval (docs/migration/messaging.md §34).
/// </summary>
public sealed class FindingsChangedTests
{
    private static readonly Id<ITenant> TenantA = (Id<ITenant>)Guid.Parse("0193a000-0000-7000-8000-0000000000a1");
    private static readonly Id<ITenant> TenantB = (Id<ITenant>)Guid.Parse("0193a000-0000-7000-8000-0000000000b1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly FindingRule[] Rules =
    [
        new FindingRule<SensorFindingsRow, Sensor>("sensor-silent", static (_, q) => q with { Filters = [new("silent", true)] }, static r => r.Id,
            static _ => FindingSeverity.Warning, static r => new Dictionary<string, string> { ["sensor"] = r.Name }),
    ];

    private static Task<UiEventsHost> Start(FakeTimeProvider clock) => UiEventsHost.Start(
        services =>
        {
            services.AddSingleton(new FindingRegistry().Add(Rules));
            services.AddSingleton(new InfrastructureClock(clock));
        },
        e => e.FindingsChanged());

    private static async Task<(MessagePushClient Client, Inbox Inbox)> Subscriber(UiEventsHost host, string user, Id<ITenant> tenant)
    {
        var client = host.Client(UiEventsHost.Token(user, ["viewer"], null, ("tenant", tenant.Value.ToString("D"))));
        var inbox = new Inbox();
        await client.Start(Ct);
        await client.Subscribe("atlas.findings-changed", inbox.Add, Ct);
        return (client, inbox);
    }

    private static string Text(GlobalPosition position)
        => position.Transaction.ToString(CultureInfo.InvariantCulture) + "." + position.Position.ToString(CultureInfo.InvariantCulture);

    [Fact]
    public async Task A_write_tells_the_tenants_subscribers_at_once_and_a_burst_once_more_at_the_end_of_the_interval()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        await using var host = await Start(clock);
        var (alice, inboxA) = await Subscriber(host, "alice", TenantA);
        var (bob, inboxB) = await Subscriber(host, "bob", TenantB);
        await using var _a = alice;
        await using var _b = bob;
        var test = ProjectionTest<SensorFindingsRow>.Create();
        var projection = new ProjectionHost<SensorFindingsRow>(test.Feed, test.ReadModels) { Observers = [.. host.Services.GetServices<IProjectionObserver>()] };

        var probe = Sensor.Install("probe-1");
        test.Given(probe, TenantA);
        await projection.CatchUp(Ct);

        await inboxA.Until(m => m.Count == 1, "the first change, at once");
        var first = inboxA.Messages[0];
        (first.Topic, first.Version, first.Sender, first.Subject, first.Key).ShouldBe(("atlas.findings-changed", 1, "atlas", null, null));
        first.Position.ShouldBe(Text(projection.Position));
        first.Data.EnumerateObject().ShouldBeEmpty();                                                // no row data
        await inboxB.Quiet(0, 100);                                                                  // another tenant

        probe.Silence().IsSuccess.ShouldBeTrue();
        test.Given(probe, TenantA);
        await projection.CatchUp(Ct);
        test.Given(Sensor.Install("probe-2"), TenantA);
        await projection.CatchUp(Ct);
        await inboxA.Quiet(1, 200);                                                                  // within the interval: held back

        clock.Advance(TimeSpan.FromSeconds(1));
        await inboxA.Until(m => m.Count == 2, "the burst as one message");
        inboxA.Messages[1].Position.ShouldBe(Text(projection.Position));                           // the latest position
        await inboxA.Quiet(2, 200);
        inboxB.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_projection_no_finding_reads_tells_nobody()
    {
        var clock = new FakeTimeProvider();
        await using var host = await Start(clock);
        var (alice, inbox) = await Subscriber(host, "alice", TenantA);
        await using var _a = alice;
        var test = ProjectionTest<SensorNameRow>.Create();
        var projection = new ProjectionHost<SensorNameRow>(test.Feed, test.ReadModels) { Observers = [.. host.Services.GetServices<IProjectionObserver>()] };

        test.Given(Sensor.Install("probe-1"), TenantA);
        await projection.CatchUp(Ct);

        await inbox.Quiet(0);
        test.Rows(TenantA).Count.ShouldBe(1);
    }

    [Fact]
    public void Registration_adds_an_event_topic_and_one_observer_and_refuses_a_second_or_a_bad_interval()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddUiEvents("atlas", AtlasJson.Default, e => e.FindingsChanged().Rules.Subscribe("atlas.findings-changed"));
        using var provider = services.BuildServiceProvider();
        var topic = provider.GetRequiredService<UiPushTopics>().Topics.ShouldHaveSingleItem();
        (topic.Name, topic.Event, topic.Keyed, topic.ContractType, topic.Subscribe, topic.Publish)
            .ShouldBe(("atlas.findings-changed", true, false, typeof(FindingsChanged), (bool?)true, (bool?)false));
        provider.GetServices<IProjectionObserver>().ShouldHaveSingleItem();

        Should.Throw<InvalidOperationException>(() => new ServiceCollection().AddUiEvents("atlas", AtlasJson.Default, e => e.FindingsChanged().FindingsChanged("other")));
        Should.Throw<ArgumentOutOfRangeException>(() => new ServiceCollection().AddUiEvents("atlas", AtlasJson.Default, e => e.FindingsChanged(every: TimeSpan.Zero)));
        Should.Throw<ArgumentException>(() => new ServiceCollection().AddUiEvents("atlas", AtlasJson.Default, e => e.FindingsChanged("bad name")));
    }

    [Fact]
    public async Task An_application_may_publish_one_itself_for_a_change_of_the_clock()
    {
        await using var host = await Start(new FakeTimeProvider());
        var (alice, inbox) = await Subscriber(host, "alice", TenantA);
        await using var _a = alice;

        await host.Events.Publish(new FindingsChanged(), tenant: TenantA, cancellationToken: Ct);

        await inbox.Until(m => m.Count == 1, "the application's own");
        inbox.Messages[0].Position.ShouldBeNull();
    }
}
