using System.Data.Common;
using Npgsql;
using Tarol.Persistence;

namespace Tarol.Queries.Npgsql.IntegrationTests;

/// <summary>
/// Hosts that start together where the read models' schema does not exist yet: one creates it while the others wait for the preparation's
/// lock. A session keeps "there is no such schema" in its catalog cache, and waiting for an advisory lock does not refresh it, so
/// <c>CREATE SCHEMA IF NOT EXISTS</c> after the wait would create it a second time (23505 on <c>pg_namespace</c>).
/// </summary>
[Trait("Category", "Integration")]
public sealed class NewSchemaTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, Func<NpgsqlDataSource, string, Task>> Preparations = new(StringComparer.Ordinal)
    {
        ["read table"] = static async (db, schema) => await new NpgsqlReadModels(db, Postgres.Json, schema).Store<AuctionRow>().Prepare(Ct),
        ["rollups"] = static async (db, schema) => await new NpgsqlReadModels(db, Postgres.Json, schema).Store<EstateRow>().Prepare(Ct),
        ["SQL projection"] = static async (db, schema) => await new NpgsqlReadModels(db, Postgres.Json, schema).Prepare(new Nothing(), Ct),
        ["quarantine"] = static async (db, schema) => await new NpgsqlProjectionQuarantine(db, schema).Save(new QuarantineEntry("search", 1,
            new StreamRef(Setup.TenantA.Value, SoftwareSystem.StreamType, Guid.NewGuid()), new GlobalPosition(1, 1), Guid.NewGuid(), 1, "x", Postgres.Now), Ct),
    };

    [Theory]
    [InlineData("read table")]
    [InlineData("rollups")]
    [InlineData("SQL projection")]
    [InlineData("quarantine")]
    public Task A_host_that_waited_while_another_one_created_the_schema_succeeds(string preparation) => Race(preparation, ownRole: false);

    [Theory]
    [InlineData("read table")]
    [InlineData("rollups")]
    [InlineData("SQL projection")]
    [InlineData("quarantine")]
    public Task The_same_when_the_schema_has_the_name_of_the_role(string preparation) => Race(preparation, ownRole: true);   // "$user" of the search path asks for the schema first

    private async Task Race(string preparation, bool ownRole)
    {
        var schema = $"new_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { MaxPoolSize = 1 };      // the session the first preparation warmed
        if (ownRole)
        {
            await postgres.Execute($"CREATE ROLE {schema} LOGIN SUPERUSER PASSWORD 'x'");
            (connection.Username, connection.Password) = (schema, "x");
        }
        await using var db = new NpgsqlSlimDataSourceBuilder(connection.ConnectionString).EnableArrays().Build();
        await Preparations[preparation](db, schema + "_warm");
        await using var pid = db.CreateCommand("SELECT pg_backend_pid()");
        var session = (int)(await pid.ExecuteScalarAsync(Ct))!;
        await using var first = await postgres.DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await first.BeginTransactionAsync(Ct);
        await using (var create = new NpgsqlCommand($"SELECT pg_advisory_xact_lock(hashtext('tarol.read-models:{schema}')); CREATE SCHEMA {schema}", first, transaction))
            await create.ExecuteNonQueryAsync(Ct);

        var second = Task.Run(() => Preparations[preparation](db, schema), Ct);
        while (!second.IsCompleted && (long)(await postgres.Scalar($"SELECT count(*) FROM pg_locks WHERE pid = {session} AND locktype = 'advisory' AND NOT granted"))! == 0)
            await Task.Delay(10, Ct);
        second.IsCompleted.ShouldBeFalse();                                            // it waits for the lock
        await transaction.CommitAsync(Ct);

        await second;
        (await postgres.Scalar($"SELECT to_regclass('{schema}.projections') IS NOT NULL")).ShouldBe(true);
    }

    private sealed class Nothing : ISqlProjection
    {
        public string Name => "nothing";
        public int Version => 1;
        public IReadOnlyCollection<string>? StreamTypes => null;
        public ValueTask Prepare(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask<int> Apply(IReadOnlyList<PositionedEvent> events, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken) => ValueTask.FromResult(0);
    }
}
