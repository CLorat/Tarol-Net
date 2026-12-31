using Tarol.Audit.Tests;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;

namespace Tarol.Audit.Npgsql.IntegrationTests;

/// <summary><see cref="ItemContract"/> in PostgreSQL.</summary>
[Trait("Category", "Integration")]
[Collection(nameof(Postgres))]
public sealed class NpgsqlItemTests(Postgres postgres) : ItemContract
{
    protected override async Task<(IAggregateStore Events, IEventFeed Feed, IAuditStore Log)> Stores(EventCodec codec, TimeProvider time)
    {
        var schema = postgres.Schema();
        var events = new NpgsqlAggregateStore(postgres.DataSource, codec, time, new NpgsqlStoreOptions { Schema = schema });
        await events.EnsureSchema(TestContext.Current.CancellationToken);
        return (events, events, new NpgsqlAuditStore(postgres.DataSource, schema));
    }
}
