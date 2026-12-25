using Tarol.Search.Contract;

namespace Tarol.Search.Npgsql.IntegrationTests;

/// <summary>The PostgreSQL index passes the contract every implementation passes.</summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlContractTests(Postgres postgres) : SearchContract
{
    private string _schema = "";

    protected override Task<ISearchIndex> NewIndex()
    {
        _schema = postgres.Schema();
        return Task.FromResult(Another()!);
    }

    protected override ISearchIndex? Another() => new NpgsqlSearchIndex(postgres.DataSource, _schema);
}
