using Npgsql;
using Tarol.Persistence;

namespace Tarol.Queries.Npgsql.IntegrationTests;

/// <summary>
/// Atlas (Tarol 0.1.0-preview.29): 96 projections held 97 of PostgreSQL's 100 connections at rest. Each batch borrows a pooled
/// connection, all hosts start (and wake on a NOTIFY) at once, and Npgsql keeps the opened connections idle in its pool.
/// <see cref="ProjectionConcurrency"/> bounds the batches running at once, and so the connections.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConnectionCapTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Writes its batch on its own data source (a short transaction, like a read table's write).</summary>
    private sealed class WritingHost(string name, IEventFeed feed, NpgsqlDataSource db)
        : ProjectionHost(name, 1, feed, null, null, null, null, null, null)
    {
        private ProjectionCheckpoint _stored;

        protected override ValueTask Prepare(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        protected override ValueTask<ProjectionCheckpoint> LoadCheckpoint(CancellationToken cancellationToken) => ValueTask.FromResult(_stored);

        protected override async ValueTask<(bool Written, int Rows)> Write(IReadOnlyList<PositionedEvent> events, GlobalPosition from, GlobalPosition through,
            ProjectionState state, CancellationToken cancellationToken)
        {
            await using var write = db.CreateCommand("SELECT pg_sleep(0.1)");
            await write.ExecuteNonQueryAsync(cancellationToken);
            _stored = new ProjectionCheckpoint(through, state);
            return (true, events.Count);
        }
    }

    private async Task<long> Connections(ProjectionConcurrency? concurrency, int projections)
    {
        var setup = await postgres.Create();
        var name = $"cap-{Guid.NewGuid():N}";
        await using var db = new NpgsqlSlimDataSourceBuilder(postgres.ConnectionString + $";Application Name={name}").Build();
        var hosts = Enumerable.Range(0, projections).Select(i => new WritingHost($"p{i}", setup.Store, db) { Concurrency = concurrency }).ToList();
        foreach (var host in hosts)
            await host.StartAsync(Ct);
        (await new ProjectionHosts(hosts).WaitUntilCurrent(TimeSpan.FromSeconds(60), Ct)).ShouldBeTrue();
        var open = (long)(await postgres.Scalar($"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{name}'"))!;   // idle in the pool
        foreach (var host in hosts)
            await host.StopAsync(Ct);
        return open;
    }

    [Fact]
    public async Task Twenty_four_projections_with_a_limit_of_four_keep_at_most_four_connections()
        => (await Connections(new ProjectionConcurrency(4), 24)).ShouldBeLessThanOrEqualTo(4);

    [Fact]
    public async Task Without_a_limit_twenty_four_projections_open_a_connection_each()
        => (await Connections(null, 24)).ShouldBeGreaterThan(12);
}
