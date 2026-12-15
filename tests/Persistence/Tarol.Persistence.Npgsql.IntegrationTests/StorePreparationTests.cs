using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence.Contract;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql.IntegrationTests;

/// <summary>
/// N-40 (Tarol Atlas 54): a seed asks whether a new database is empty before the host starts, so before the schema service
/// has created the store's tables.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StorePreparationTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ServiceProvider Services(string schema, bool ensureSchema)
    {
        var services = new ServiceCollection();
        _ = new TarolBuilder(services, new JsonSerializerOptions(ContractJson.Default.Options), Postgres.Codec())
            .UseNpgsqlStore(_ => postgres.DataSource, new NpgsqlStoreOptions { Schema = schema }, ensureSchema);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task IsEmpty_answers_on_a_new_database_before_the_host_starts_and_the_seed_can_write()
    {
        await using var provider = Services(postgres.NewSchema(), ensureSchema: true);
        var feed = provider.GetRequiredService<IEventFeed>();

        // what the generated seed did: the feed alone, before the schema exists
        var missing = await Should.ThrowAsync<PostgresException>(async () =>
        {
            await foreach (var _ in feed.ReadAll(GlobalPosition.Start, 1, Ct))
                break;
        });
        missing.SqlState.ShouldBe(PostgresErrorCodes.UndefinedTable);

        (await TarolStore.IsEmpty(provider, Ct)).ShouldBeTrue();
        var context = OperationContext.Start(Actor.System("Seed"), Id<ITenant>.New(), TimeProvider.System);
        (await provider.GetRequiredService<IAggregateStore>().Append(Component.Add(Id<Component>.New(), Guid.CreateVersion7(), "Billing"), 0, context,
            Option.None, Ct)).IsSuccess.ShouldBeTrue();
        (await TarolStore.IsEmpty(provider, Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task Without_ensureSchema_the_application_prepares_the_store_itself()
    {
        await using var provider = Services(postgres.NewSchema(), ensureSchema: false);

        provider.GetServices<StorePreparation>().ShouldBeEmpty();
        (await Should.ThrowAsync<PostgresException>(() => TarolStore.IsEmpty(provider, Ct))).SqlState.ShouldBe(PostgresErrorCodes.UndefinedTable);
    }
}
