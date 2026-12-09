using System.Diagnostics;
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

// N-8: a fan-out over a query's rows. A policy added to an asset type is applied to each asset of the type.

public partial class AssetType : AggregateRoot<AssetType>
{
    public List<string> Policies { get; } = [];

    public static AssetType Define(string name, DateTimeOffset now)
    {
        var type = new AssetType(Id<AssetType>.New(now));
        type.Raise(new Defined(name));
        return type;
    }

    public Result AddPolicy(string policy) => Raise(new PolicyAdded(policy));

    public sealed record Defined(string Name) : Event;
    public sealed record PolicyAdded(string Policy) : Event;

#pragma warning disable CA1822 // the name is not decided on, the event still needs its On handler
    private void On(Defined e) { }
#pragma warning restore CA1822
    private void On(PolicyAdded e) => Policies.Add(e.Policy);
}

public partial class Asset : AggregateRoot<Asset>
{
    public List<string> Policies { get; } = [];

    public static Asset Register(Guid type, DateTimeOffset now)
    {
        var asset = new Asset(Id<Asset>.New(now));
        asset.Raise(new Registered(type));
        return asset;
    }

    public Result Apply(string policy) => Policies.Contains(policy) ? Error.Conflict("Asset.PolicyApplied") : Raise(new PolicyApplied(policy));

    public sealed record Registered(Guid Type) : Event;
    public sealed record PolicyApplied(string Policy) : Event;

#pragma warning disable CA1822 // the type is read from the projection, the event still needs its On handler
    private void On(Registered e) { }
#pragma warning restore CA1822
    private void On(PolicyApplied e) => Policies.Add(e.Policy);
}

/// <summary>The assets per type: the rows the reading reaction reads.</summary>
[Projection("reading-assets", Version = 1)]
public sealed partial record AssetRow(Guid Id, Guid Type)
{
    public static AssetRow When(Asset.Registered e, RecordedEvent r) => new(r.StreamId, e.Type);
}

/// <summary>The reading reaction: one change per asset of the type (a reader last, IAsyncEnumerable of the change).</summary>
public sealed partial record ApplyPolicy(Id<Asset> Asset, string Policy) : IChange<Asset>
{
    [OnEvent<AssetType.PolicyAdded>]
    public static IAsyncEnumerable<ApplyPolicy> From(AssetType.PolicyAdded e, RecordedEvent recorded, QueryRows rows)
        => rows.Rows<AssetRow>([new ColumnFilter("type", recorded.StreamId)]).Select(asset => new ApplyPolicy((Id<Asset>)asset.Id, e.Policy));

    public Result Execute(Asset asset, ChangeContext context) => asset.Apply(Policy);
}

/// <summary>What the admin does: adds a policy to a type.</summary>
public sealed partial record AddPolicy(Id<AssetType> Type, string Policy) : IChange<AssetType>
{
    public Result Execute(AssetType type, ChangeContext context) => type.AddPolicy(Policy);
}

[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(AssetType.Defined))]
[JsonSerializable(typeof(AssetType.PolicyAdded))]
[JsonSerializable(typeof(Asset.Registered))]
[JsonSerializable(typeof(Asset.PolicyApplied))]
[JsonSerializable(typeof(AssetRow))]
public sealed partial class AssetJson : JsonSerializerContext;

public sealed class ReadingReactionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly OperationContext Admin = OperationContext.Start(Actor.User("admin"), Option.None, TimeProvider.System);

    private static ServiceProvider Build(TimeSpan wait, bool projections = true)
    {
        var services = new ServiceCollection();
        var tarol = services.AddTarol(AssetJson.Default, codec => codec.Add<AssetType>().Add<Asset>())
            .UseInMemoryStore()
            .UseInMemoryReadModels()
            .AddReactionWorker(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(20);
                o.Policy = new DeliveryPolicy { FirstDelay = TimeSpan.FromMilliseconds(20), MaxDelay = TimeSpan.FromMilliseconds(50) };
            }, GeneratedReactions.Set);
        if (projections)
            tarol.AddProjections(p => p.Add<AssetRow>());
        services.AddSingleton(new QueryRowsOptions { Wait = wait });
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static async Task<List<Guid>> Register(InMemoryAggregateStore store, Guid type, int count)
    {
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var asset = Asset.Register(type, TimeProvider.System.GetUtcNow());
            (await store.Append(asset, 0, Admin, Option.None, Ct)).IsSuccess.ShouldBeTrue();
            ids.Add(asset.Id.Value);
        }
        return ids;
    }

    private static List<Guid> Applied(InMemoryAggregateStore store)
        => [.. store.Recorded.Where(e => e.Event.Event is Asset.PolicyApplied).Select(e => e.StreamId)];

    private static async Task Until(Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (!done() && clock.Elapsed < TimeSpan.FromSeconds(20))
            await Task.Delay(10, Ct);
    }

    [Fact]
    public async Task A_policy_added_to_a_type_is_applied_to_each_asset_of_the_type_across_pages()
    {
        await using var provider = Build(TimeSpan.FromSeconds(10));
        var store = provider.GetRequiredService<InMemoryAggregateStore>();
        var hosts = provider.GetServices<IHostedService>().ToList();
        foreach (var host in hosts)
            await host.StartAsync(Ct);

        var cold = AssetType.Define("cold", TimeProvider.System.GetUtcNow());
        var other = AssetType.Define("other", TimeProvider.System.GetUtcNow());
        (await store.Append(cold, 0, Admin, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        (await store.Append(other, 0, Admin, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var assets = await Register(store, cold.Id.Value, ListQuery.MaxLimit + 5);                 // more than one page
        var others = await Register(store, other.Id.Value, 3);
        (await provider.GetRequiredService<ChangePipeline>().Run(new AddPolicy(cold.Id, "2-8 °C"), Admin, cancellationToken: Ct))
            .IsSuccess.ShouldBeTrue();                                                             // right after: the reader waits for the projection

        await Until(() => Applied(store).Count >= assets.Count);
        await Until(() => store.Outbox.Pending(Ct).Result == 0);
        foreach (var host in hosts)
            await host.StopAsync(Ct);

        Applied(store).ShouldBe(assets, ignoreOrder: true);                                         // each once, none of the other type
        Applied(store).ShouldNotContain(id => others.Contains(id));
        var applied = store.Recorded.First(e => e.Event.Event is Asset.PolicyApplied);
        applied.Context.Actor.Id.ShouldBe("Reactions.ApplyPolicy");                               // run as the reaction
    }

    [Fact]
    public async Task A_projection_that_has_not_reached_the_event_fails_the_row_which_is_retried_until_it_has()
    {
        await using var provider = Build(TimeSpan.FromMilliseconds(30));
        var store = provider.GetRequiredService<InMemoryAggregateStore>();
        var hosts = provider.GetServices<IHostedService>().ToList();
        var worker = hosts.OfType<ReactionHost>().ShouldHaveSingleItem();
        await worker.StartAsync(Ct);                                                               // the projection does not run yet

        var cold = AssetType.Define("cold", TimeProvider.System.GetUtcNow());
        (await store.Append(cold, 0, Admin, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var assets = await Register(store, cold.Id.Value, 2);
        (await provider.GetRequiredService<ChangePipeline>().Run(new AddPolicy(cold.Id, "2-8 °C"), Admin, cancellationToken: Ct)).IsSuccess.ShouldBeTrue();

        await Task.Delay(300, Ct);
        Applied(store).ShouldBeEmpty();                                                            // no rows read before the projection had them
        (await store.Outbox.Pending(Ct)).ShouldBeGreaterThan(0);

        foreach (var host in hosts.Where(h => h != worker))
            await host.StartAsync(Ct);
        await Until(() => Applied(store).Count >= assets.Count);
        foreach (var host in hosts)
            await host.StopAsync(Ct);

        Applied(store).ShouldBe(assets, ignoreOrder: true);
    }

    [Fact]
    public async Task Run_without_a_position_reads_the_rows_as_they_are_and_a_pipeline_without_services_refuses()
    {
        await using var provider = Build(TimeSpan.FromSeconds(1), projections: false);
        var store = provider.GetRequiredService<InMemoryAggregateStore>();
        var cold = AssetType.Define("cold", TimeProvider.System.GetUtcNow());
        cold.AddPolicy("2-8 °C").IsSuccess.ShouldBeTrue();
        (await store.Append(cold, 0, Admin, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var added = store.Recorded.Last(e => e.Event.Event is AssetType.PolicyAdded);
        var asset = (await Register(store, cold.Id.Value, 1))[0];
        (await provider.GetRequiredService<InMemoryReadModels>().Store<AssetRow>().Write(new ProjectionBatch<AssetRow>(
            [new Versioned<AssetRow>(new RowKey(Guid.Empty, asset), 1, new AssetRow(asset, cold.Id.Value))], default, default, ProjectionState.Current), Ct))
            .ShouldBeTrue();                                                                       // a row, without a projection host

        var outcome = (await GeneratedReactions.Set.Run(provider.GetRequiredService<ChangePipeline>(), "ApplyPolicy", added, Ct)).GetValueOrThrow();

        outcome.Events.ShouldBe(1);
        Applied(store).ShouldBe([asset]);
        var bare = new ChangePipeline(store, TimeProvider.System);
        var refused = await Should.ThrowAsync<InvalidOperationException>(async () => _ = await GeneratedReactions.Set.Run(bare, "ApplyPolicy", added, Ct));
        refused.Message.ShouldContain("ChangePipeline.Services");
    }

    [Fact]
    public async Task ChangeTest_runs_a_reading_reaction_with_the_services_it_is_given()
    {
        await using var provider = Build(TimeSpan.FromSeconds(1), projections: false);
        var now = TimeProvider.System.GetUtcNow();
        var cold = AssetType.Define("cold", now);
        var asset = Asset.Register(cold.Id.Value, now);
        (await provider.GetRequiredService<InMemoryReadModels>().Store<AssetRow>().Write(new ProjectionBatch<AssetRow>(
            [new Versioned<AssetRow>(new RowKey(Guid.Empty, asset.Id.Value), 1, new AssetRow(asset.Id.Value, cold.Id.Value))], default, default,
            ProjectionState.Current), Ct)).ShouldBeTrue();
        var test = ChangeTest.At(now, new ChangeTestOptions
        {
            StateOptions = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = AssetJson.Default },
            Reactions = GeneratedReactions.Set,
            RunReactions = true,
            Services = provider,
        }).Given(cold).Given(asset);

        var outcome = await test.When(new AddPolicy(cold.Id, "2-8 °C"));

        outcome.Reactions.ShouldHaveSingleItem().Reaction.ShouldBe("ApplyPolicy");
        test.Store.Recorded.ShouldContain(e => e.Event.Event is Asset.PolicyApplied && e.StreamId == asset.Id.Value);
    }
}
