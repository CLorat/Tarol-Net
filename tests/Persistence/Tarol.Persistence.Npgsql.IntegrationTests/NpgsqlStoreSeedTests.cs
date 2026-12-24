using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence.Contract;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql.IntegrationTests;

/// <summary>The seed contract on PostgreSQL (DATA-4, table seeds of schema version 7): two stores on one schema are two instances.</summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlStoreSeedContractTests(Postgres postgres) : StoreSeedContract
{
    protected override async Task<(IAggregateStore Store, IStoreSeed Seed, IStoreSeed Other)> Create()
    {
        var store = await postgres.IsolatedStore(TimeProvider.System, (IOutboxReactions?)null);
        return (store, store.Seed, postgres.Upgraded(store.Schema).Seed);
    }
}

/// <summary>The seed contract on upgraded version 1 schemas (version 7 adds seeds).</summary>
[Trait("Category", "Integration")]
public sealed class UpgradedStoreSeedContractTests(Postgres postgres) : StoreSeedContract
{
    protected override async Task<(IAggregateStore Store, IStoreSeed Seed, IStoreSeed Other)> Create()
    {
        var store = await postgres.UpgradedIsolatedStore(TimeProvider.System);
        return (store, store.Seed, postgres.Upgraded(store.Schema).Seed);
    }
}

/// <summary>What only PostgreSQL can show (DATA-4): the feed's horizon, and a seeding process that stopped.</summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlStoreSeedTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ServiceProvider Services(string schema)
    {
        var services = new ServiceCollection();
        _ = new TarolBuilder(services, new JsonSerializerOptions(ContractJson.Default.Options), Postgres.Codec())
            .UseNpgsqlStore(_ => postgres.DataSource, new NpgsqlStoreOptions { Schema = schema });
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task IsEmpty_sees_an_event_the_feed_hides_behind_a_long_running_transaction()
    {
        await using var provider = Services(postgres.NewSchema());
        (await TarolStore.IsEmpty(provider, Ct)).ShouldBeTrue();

        // a session that writes and stays open (idle in transaction) holds the feed's horizon back for the whole cluster
        await using var idle = await postgres.DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await idle.BeginTransactionAsync(Ct);
        await using (var write = new global::Npgsql.NpgsqlCommand("SELECT pg_current_xact_id()", idle, transaction))
            _ = await write.ExecuteScalarAsync(Ct);
        var context = OperationContext.Start(Actor.System("Seed"), Id<ITenant>.New(), TimeProvider.System);
        (await provider.GetRequiredService<IAggregateStore>().Append(Component.Add(Id<Component>.New(), Guid.CreateVersion7(), "Billing"), 0, context,
            Option.None, Ct)).IsSuccess.ShouldBeTrue();

        var shown = 0;
        await foreach (var _ in provider.GetRequiredService<IEventFeed>().ReadAll(GlobalPosition.Start, 1, Ct))
            shown++;
        shown.ShouldBe(0);                                             // what IsEmpty read before: "empty", so a restart seeded again
        (await TarolStore.IsEmpty(provider, Ct)).ShouldBeFalse();
        var runs = 0;
        (await TarolStore.SeedIfEmpty(provider, "Catalogue", _ => { runs++; return Task.CompletedTask; }, Ct)).ShouldBeFalse();
        runs.ShouldBe(0);
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task A_seed_whose_process_stopped_is_refused_at_the_next_start()
    {
        var schema = postgres.NewSchema();
        await using var provider = Services(schema);
        (await TarolStore.IsEmpty(provider, Ct)).ShouldBeTrue();          // creates the schema
        // what a killed process leaves: the start, the steps it committed, no end, no error; its session lock is gone with its connection
        var context = OperationContext.Start(Actor.System("Seed"), Id<ITenant>.New(), TimeProvider.System);
        (await provider.GetRequiredService<IAggregateStore>().Append(Component.Add(Id<Component>.New(), Guid.CreateVersion7(), "Billing"), 0, context,
            Option.None, Ct)).IsSuccess.ShouldBeTrue();
        await postgres.Execute($"INSERT INTO {schema}.seeds (name, started_at) VALUES ('Catalogue', '2026-12-24T10:00:00Z')");

        var refused = await Should.ThrowAsync<SeedIncompleteException>(() => TarolStore.SeedIfEmpty(provider, "Catalogue", _ => Task.CompletedTask, Ct));
        refused.Message.ShouldStartWith("The seed 'Catalogue' started at 2026-12-24T10:00:00.0000000+00:00 and did not finish (the process stopped): the store holds a part of it.");
        refused.Error.ShouldBeNull();

        // the operator keeps the part as it is: without the record the store is data in use, never seeded again
        await postgres.Execute($"DELETE FROM {schema}.seeds");
        (await TarolStore.SeedIfEmpty(provider, "Catalogue", _ => Task.CompletedTask, Ct)).ShouldBeFalse();
    }
}
