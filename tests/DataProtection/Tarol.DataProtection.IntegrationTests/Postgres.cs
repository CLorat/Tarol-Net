using System.Diagnostics;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Tarol.DataProtection.IntegrationTests.Postgres))]

namespace Tarol.DataProtection.IntegrationTests;

/// <summary>One PostgreSQL 17 container per run; each test uses a schema of its own.</summary>
public sealed class Postgres : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(ContainerImages.Postgres).Build();
    private int _schemas;

    public string ConnectionString => _container.GetConnectionString();

    public string NewSchema() => $"dp{Interlocked.Increment(ref _schemas)}_{Environment.ProcessId}";

    /// <summary>
    /// Waits until the feed shows every commit made so far. Call it before a <c>CatchUp</c>: another test's open transaction hides
    /// later commits from the feed (the xmin horizon, persistence.md §9), and a CatchUp then stops early.
    /// </summary>
    public async Task FeedShowsCommits(CancellationToken cancellationToken)
    {
        await using var db = NpgsqlDataSource.Create(ConnectionString);
        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        await using var next = new NpgsqlCommand("SELECT pg_snapshot_xmax(pg_current_snapshot())::text", connection);
        await using var passed = new NpgsqlCommand("SELECT pg_snapshot_xmin(pg_current_snapshot()) >= $1::text::xid8", connection);
        passed.Parameters.AddWithValue((string)(await next.ExecuteScalarAsync(cancellationToken))!);
        for (var waited = Stopwatch.StartNew(); !(bool)(await passed.ExecuteScalarAsync(cancellationToken))!;)
        {
            waited.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60), "a transaction stays open and hides later commits from the feed");
            await Task.Delay(20, cancellationToken);
        }
    }

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}
