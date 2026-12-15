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
    public async Task IsEmpty_prepares_the_store_in_registration_order_then_reads_the_feed()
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
    public async Task Prepare_without_a_preparation_does_nothing()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();

        await TarolStore.Prepare(provider, Ct);

        await Should.ThrowAsync<InvalidOperationException>(() => TarolStore.IsEmpty(provider, Ct));   // no feed registered
    }
}
