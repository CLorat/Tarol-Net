using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence.Contract;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Tests;

/// <summary>C-16: a store that keeps unique claims registers the rebuild command and the erasure participant.</summary>
public class UniqueClaimsRegistrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_in_memory_store_registers_its_claims_and_their_erasure_participant()
    {
        var services = new ServiceCollection();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        services.AddSingleton<TimeProvider>(time);
        var json = new System.Text.Json.JsonSerializerOptions(ContractJson.Default.Options);
        _ = new TarolBuilder(services, json, new EventCodec(json).Add<Component>()).UseInMemoryStore();
        await using var provider = services.BuildServiceProvider();

        var store = provider.GetRequiredService<IAggregateStore>();
        provider.GetRequiredService<IUniqueClaims>().ShouldBeSameAs(provider.GetRequiredService<InMemoryAggregateStore>());
        var participant = provider.GetServices<ErasureParticipant>().ShouldHaveSingleItem().ShouldBeOfType<UniqueClaimsEraser>();
        participant.Name.ShouldBe("unique-claims");

        var context = OperationContext.Start(Actor.User("alice"), Id<ITenant>.New(time), time);
        var system = Guid.CreateVersion7();
        (await store.Append(Component.Add(Id<Component>.New(time), system, "Billing"), 0, context, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        (await store.Append(Component.Add(Id<Component>.New(time), system, "Billing"), 0, context, Option.None, Ct)).IsSuccess.ShouldBeFalse();

        await participant.ForgetTenant(context.Tenant.GetValueOrThrow().Value, Ct);

        (await store.Append(Component.Add(Id<Component>.New(time), system, "Billing"), 0, context, Option.None, Ct)).IsSuccess.ShouldBeTrue();
    }
}
