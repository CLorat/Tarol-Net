using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Queries;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Sagas.Tests;

// N-37: a change that reads before it decides. A system is retired only when none of its components is active; the
// components are other aggregates, so the system asks their list.

public partial class Landscape : AggregateRoot<Landscape>
{
    public bool Retired { get; private set; }

    public static Landscape Plan(DateTimeOffset now)
    {
        var landscape = new Landscape(Id<Landscape>.New(now));
        landscape.Raise(new Planned());
        return landscape;
    }

    public Result Retire(long activeParts)
        => activeParts > 0 ? Error.Conflict("Landscape.HasActiveParts", $"{activeParts} parts are still active.") : Raise(new RetiredEvent());

    public sealed record Planned : Event;
    public sealed record RetiredEvent : Event;

#pragma warning disable CA1822 // the plan is not decided on, the event still needs its On handler
    private void On(Planned e) { }
#pragma warning restore CA1822
    private void On(RetiredEvent e) => Retired = true;
}

public partial class Part : AggregateRoot<Part>
{
    public static Part Add(Guid landscape, DateTimeOffset now)
    {
        var part = new Part(Id<Part>.New(now));
        part.Raise(new Added(landscape));
        return part;
    }

    public Result Decommission() => Raise(new Decommissioned());

    public sealed record Added(Guid Landscape) : Event;
    public sealed record Decommissioned : Event;

#pragma warning disable CA1822 // the list reads the events, the aggregate keeps nothing of them
    private void On(Added e) { }
    private void On(Decommissioned e) { }
#pragma warning restore CA1822
}

/// <summary>The parts per landscape: the rows the reading change counts.</summary>
[Projection("reading-parts", Version = 1)]
public sealed partial record PartRow(Guid Id, Guid Landscape, bool Active)
{
    public static PartRow When(Part.Added e, RecordedEvent r) => new(r.StreamId, e.Landscape, true);

    public PartRow When(Part.Decommissioned e) => this with { Active = false };
}

/// <summary>The reading change: counts the active parts, then decides.</summary>
public sealed partial record RetireLandscape(Id<Landscape> Landscape) : IReads<Landscape, QueryRows, long>
{
    public ValueTask<Result<long>> Read(QueryRows reader, Landscape aggregate, ChangeContext context, CancellationToken cancellationToken)
        => reader.Count<PartRow>([new ColumnFilter("landscape", aggregate.Id.Value), new ColumnFilter("active", true)], cancellationToken);

    public Result Execute(Landscape aggregate, long data, ChangeContext context) => aggregate.Retire(data);
}

public sealed partial record DecommissionPart(Id<Part> Part) : IChange<Part>
{
    public Result Execute(Part part, ChangeContext context) => part.Decommission();
}

[JsonSerializable(typeof(Landscape.Planned))]
[JsonSerializable(typeof(Landscape.RetiredEvent))]
[JsonSerializable(typeof(Part.Added))]
[JsonSerializable(typeof(Part.Decommissioned))]
[JsonSerializable(typeof(PartRow))]
public sealed partial class LandscapeJson : JsonSerializerContext;

public sealed class ReadingChangeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly OperationContext Admin = OperationContext.Start(Actor.User("admin"), Option.None, TimeProvider.System);

    private static ServiceProvider Build(bool projections)
    {
        var services = new ServiceCollection();
        var tarol = services.AddTarol(LandscapeJson.Default, codec => codec.Add<Landscape>().Add<Part>())
            .UseInMemoryStore()
            .UseInMemoryReadModels();
        if (projections)
            tarol.AddProjections(p => p.Add<PartRow>());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static async Task Rows(ServiceProvider provider, ProjectionState state, params Versioned<PartRow>[] rows)
        => (await provider.GetRequiredService<InMemoryReadModels>().Store<PartRow>().Write(
            new ProjectionBatch<PartRow>(rows, default, default, state), Ct)).ShouldBeTrue();

    private static Versioned<PartRow> Row(Guid tenant, Guid landscape, bool active)
    {
        var id = Guid.CreateVersion7();
        return new Versioned<PartRow>(new RowKey(tenant, id), 1, new PartRow(id, landscape, active));
    }

    private static async Task<Landscape> Planned(ServiceProvider provider, OperationContext context)
    {
        var landscape = Landscape.Plan(TimeProvider.System.GetUtcNow());
        (await provider.GetRequiredService<InMemoryAggregateStore>().Append(landscape, 0, context, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        return landscape;
    }

    [Fact]
    public async Task A_change_counts_the_rows_of_its_tenant_and_decides_with_the_count()
    {
        await using var provider = Build(projections: false);
        var pipeline = provider.GetRequiredService<ChangePipeline>();
        var tenant = Guid.CreateVersion7();
        var inTenant = OperationContext.Start(Actor.User("admin"), Option.Some((Id<ITenant>)tenant), TimeProvider.System);
        var landscape = await Planned(provider, inTenant);
        var other = await Planned(provider, inTenant);
        await Rows(provider, ProjectionState.Current,
            Row(tenant, landscape.Id.Value, active: false),
            Row(tenant, other.Id.Value, active: true),                                             // another landscape's part
            Row(Guid.Empty, landscape.Id.Value, active: true));                                    // the same id in another tenant

        (await pipeline.Run(new RetireLandscape(landscape.Id), inTenant, cancellationToken: Ct)).IsSuccess.ShouldBeTrue();

        await Rows(provider, ProjectionState.Current, Row(tenant, other.Id.Value, active: true));
        var refused = await pipeline.Run(new RetireLandscape(other.Id), inTenant, cancellationToken: Ct);
        refused.TryGetValue(out Violation? violation).ShouldBeTrue();
        violation.ShouldBeOfType<Error>().Code.ShouldBe("Landscape.HasActiveParts");
        ((Error)violation).Detail.ShouldBe("2 parts are still active.");
    }

    [Fact]
    public async Task A_projection_that_is_still_building_is_not_counted_the_change_answers_503()
    {
        await using var provider = Build(projections: false);
        var landscape = await Planned(provider, Admin);
        await Rows(provider, ProjectionState.Building);

        var refused = await provider.GetRequiredService<ChangePipeline>().Run(new RetireLandscape(landscape.Id), Admin, cancellationToken: Ct);

        refused.TryGetValue(out Violation? violation).ShouldBeTrue();
        var error = violation.ShouldBeOfType<Error>();
        (error.Type, error.Code).ShouldBe((ErrorType.Unavailable, QueryRows.BuildingCode));
        provider.GetRequiredService<InMemoryAggregateStore>().Recorded.ShouldNotContain(e => e.Event.Event is Landscape.RetiredEvent);
    }

    [Fact]
    public async Task With_the_projection_running_the_last_decommission_lets_the_system_retire()
    {
        await using var provider = Build(projections: true);
        var store = provider.GetRequiredService<InMemoryAggregateStore>();
        var pipeline = provider.GetRequiredService<ChangePipeline>();
        var hosts = provider.GetServices<IHostedService>().ToList();
        foreach (var host in hosts)
            await host.StartAsync(Ct);
        var landscape = await Planned(provider, Admin);
        var part = Part.Add(landscape.Id.Value, TimeProvider.System.GetUtcNow());
        var added = await store.Append(part, 0, Admin, Option.None, Ct);
        (await provider.GetRequiredService<IProjectionPositions>().WaitFor<PartRow>(added.GetValueOrThrow(), TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();

        (await pipeline.Run(new RetireLandscape(landscape.Id), Admin, cancellationToken: Ct)).IsSuccess.ShouldBeFalse();
        var decommissioned = (await pipeline.Run(new DecommissionPart(part.Id), Admin, cancellationToken: Ct)).GetValueOrThrow();
        (await provider.GetRequiredService<IProjectionPositions>().WaitFor<PartRow>(decommissioned.Position, TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
        var retired = await pipeline.Run(new RetireLandscape(landscape.Id), Admin, cancellationToken: Ct);
        foreach (var host in hosts)
            await host.StopAsync(Ct);

        retired.IsSuccess.ShouldBeTrue();
        store.Recorded.Count(e => e.Event.Event is Landscape.RetiredEvent).ShouldBe(1);
    }

    [Fact]
    public async Task A_pipeline_without_services_refuses_a_reading_change_and_a_test_passes_them()
    {
        await using var provider = Build(projections: false);
        await Rows(provider, ProjectionState.Current);
        var store = provider.GetRequiredService<InMemoryAggregateStore>();
        var landscape = await Planned(provider, Admin);

        var bare = new ChangePipeline(store, TimeProvider.System);
        var thrown = await Should.ThrowAsync<InvalidOperationException>(async () => _ = await bare.Run(new RetireLandscape(landscape.Id), Admin, cancellationToken: Ct));
        thrown.Message.ShouldContain("ChangePipeline.Services");

        var test = ChangeTest.At(TimeProvider.System.GetUtcNow(), new ChangeTestOptions
        {
            StateOptions = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = LandscapeJson.Default },
            Services = provider,
        }).Given(Landscape.Plan(TimeProvider.System.GetUtcNow()));
        var planned = test.Store.Recorded.Single().StreamId;
        (await test.When(new RetireLandscape((Id<Landscape>)planned))).Events.ShouldHaveSingleItem().ShouldBeOfType<Landscape.RetiredEvent>();
    }

    [Fact]
    public async Task A_change_test_counts_the_rows_a_projection_test_over_its_store_wrote()
    {
        var test = ChangeTest.At(TimeProvider.System.GetUtcNow(), LandscapeJson.Default.Options);
        var parts = ProjectionTest<PartRow>.Over(test.Store);
        test.WithServices(parts.Services).Given(Landscape.Plan(TimeProvider.System.GetUtcNow()));
        var landscape = (Id<Landscape>)test.Store.Recorded.Single().StreamId;
        var part = Part.Add(landscape.Value, TimeProvider.System.GetUtcNow());
        test.Given(part);
        await parts.CatchUp();

        var refused = await test.When(new RetireLandscape(landscape));
        (await test.When(new DecommissionPart(part.Id))).Result.IsSuccess.ShouldBeTrue();
        var before = await test.When(new RetireLandscape(landscape));              // the list hasn't caught up: still counted
        await parts.CatchUp();
        var retired = await test.When(new RetireLandscape(landscape));

        refused.Result.IsSuccess.ShouldBeFalse();
        before.Result.IsSuccess.ShouldBeFalse();
        retired.Events.ShouldHaveSingleItem().ShouldBeOfType<Landscape.RetiredEvent>();
    }

    [Fact]
    public void Run_directly_a_reading_change_says_to_run_it_through_the_pipeline()
    {
        var landscape = Landscape.Plan(TimeProvider.System.GetUtcNow());
        Should.Throw<InvalidOperationException>(() => Execute(new RetireLandscape(landscape.Id), landscape)).Message.ShouldContain("ChangePipeline");

        static Result Execute(IChange<Landscape> change, Landscape landscape) => change.Execute(landscape, default);
    }
}
