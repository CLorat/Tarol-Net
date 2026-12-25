using Tarol.Search.Contract;
using Tarol.Search.Npgsql;

namespace Tarol.Search.Typesense.IntegrationTests;

/// <summary>The Typesense index passes the contract every implementation passes (checkpoints in PostgreSQL).</summary>
[Trait("Category", "Integration")]
public sealed class TypesenseContractTests(Engine engine) : SearchContract
{
    private int _n;

    protected override Task<ISearchIndex> NewIndex()
    {
        _n = engine.Next();
        return Task.FromResult(Another()!);
    }

    protected override ISearchIndex? Another()
        => new TypesenseIndex(engine.Client(), new NpgsqlSearchCheckpoints(engine.DataSource, $"ts{_n}_{Environment.ProcessId}"),
            new TypesenseOptions { CollectionPrefix = $"contract_{_n}_{Environment.ProcessId}" });
}
