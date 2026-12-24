using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence.Contract;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Tests;

/// <summary>N-40 (Tarol Atlas 54): the store as a whole before the host starts, as a seed asks it.</summary>
public class TarolStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IsEmpty_prepares_the_store_in_registration_order_then_asks_the_store()
    {
        var services = new ServiceCollection();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        services.AddSingleton<TimeProvider>(time);
        var json = new System.Text.Json.JsonSerializerOptions(ContractJson.Default.Options);
        _ = new TarolBuilder(services, json, new EventCodec(json).Add<Component>()).UseInMemoryStore();
        var prepared = new List<string>();
        services.AddSingleton(new StorePreparation("first", (_, _) => { prepared.Add("first"); return Task.CompletedTask; }));
        services.AddSingleton(new StorePreparation("second", (_, _) => { prepared.Add("second"); return Task.CompletedTask; }));
        await using var provider = services.BuildServiceProvider();

        (await TarolStore.IsEmpty(provider, Ct)).ShouldBeTrue();
        prepared.ShouldBe(["first", "second"]);

        var context = OperationContext.Start(Actor.User("alice"), Id<ITenant>.New(time), time);
        (await provider.GetRequiredService<IAggregateStore>().Append(Component.Add(Id<Component>.New(time), Guid.CreateVersion7(), "Billing"), 0, context,
            Option.None, Ct)).IsSuccess.ShouldBeTrue();

        (await TarolStore.IsEmpty(provider, Ct)).ShouldBeFalse();
        prepared.ShouldBe(["first", "second", "first", "second"]);
    }

    [Fact]
    public async Task SeedIfEmpty_prepares_then_fills_once_and_refuses_a_seed_that_stopped()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        var json = new System.Text.Json.JsonSerializerOptions(ContractJson.Default.Options);
        _ = new TarolBuilder(services, json, new EventCodec(json).Add<Component>()).UseInMemoryStore();
        var prepared = 0;
        services.AddSingleton(new StorePreparation("schema", (_, _) => { prepared++; return Task.CompletedTask; }));
        await using var provider = services.BuildServiceProvider();
        async Task Step(CancellationToken token)
        {
            var context = OperationContext.Start(Actor.System("Seed"), Id<ITenant>.New(), TimeProvider.System);
            (await provider.GetRequiredService<IAggregateStore>().Append(Component.Add(Id<Component>.New(), Guid.CreateVersion7(), "Billing"), 0, context,
                Option.None, token)).IsSuccess.ShouldBeTrue();
            throw new InvalidOperationException("seed step 2 (AddComponent): refused");
        }

        (await Should.ThrowAsync<InvalidOperationException>(() => TarolStore.SeedIfEmpty(provider, "Catalogue", Step, Ct))).Message
            .ShouldBe("seed step 2 (AddComponent): refused");
        prepared.ShouldBe(1);

        // the next start: the store holds the first step, and is not taken for data in use
        var ran = false;
        var refused = await Should.ThrowAsync<SeedIncompleteException>(() => TarolStore.SeedIfEmpty(provider, "Catalogue", _ => { ran = true; return Task.CompletedTask; }, Ct));
        refused.Error.ShouldBe("seed step 2 (AddComponent): refused");
        ran.ShouldBeFalse();
    }

    [Fact]
    public async Task A_store_without_a_seed_of_its_own_is_asked_through_its_feed()
    {
        var store = new InMemoryAggregateStore(TimeProvider.System, new InMemoryStoreOptions { Codec = new EventCodec(new System.Text.Json.JsonSerializerOptions(ContractJson.Default.Options)).Add<Component>() });
        await using var provider = new ServiceCollection().AddSingleton<IEventFeed>(store).BuildServiceProvider();
        var runs = 0;
        async Task Fill(CancellationToken token)
        {
            runs++;
            var context = OperationContext.Start(Actor.System("Seed"), Id<ITenant>.New(), TimeProvider.System);
            (await store.Append(Component.Add(Id<Component>.New(), Guid.CreateVersion7(), "Billing"), 0, context, Option.None, token)).IsSuccess.ShouldBeTrue();
        }

        (await TarolStore.IsEmpty(provider, Ct)).ShouldBeTrue();
        (await TarolStore.SeedIfEmpty(provider, "Catalogue", Fill, Ct)).ShouldBeTrue();
        (await TarolStore.IsEmpty(provider, Ct)).ShouldBeFalse();
        (await TarolStore.SeedIfEmpty(provider, "Catalogue", Fill, Ct)).ShouldBeFalse();
        runs.ShouldBe(1);
    }

    [Fact]
    public async Task Prepare_without_a_preparation_does_nothing()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();

        await TarolStore.Prepare(provider, Ct);

        await Should.ThrowAsync<InvalidOperationException>(() => TarolStore.IsEmpty(provider, Ct));   // no feed registered
    }
}
