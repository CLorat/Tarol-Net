using Tarol.Search.Contract;
using Tarol.Search.Npgsql;

namespace Tarol.Search.OpenSearch.IntegrationTests;

/// <summary>The OpenSearch index passes the contract every implementation passes (checkpoints in PostgreSQL).</summary>
[Trait("Category", "Integration")]
public sealed class OpenSearchContractTests(Engine engine) : SearchContract
{
    private int _n;

    protected override Task<ISearchIndex> NewIndex()
    {
        _n = engine.Next();
        return Task.FromResult(Another()!);
    }

    protected override ISearchIndex? Another()
        => new OpenSearchIndex(engine.Client(), new NpgsqlSearchCheckpoints(engine.DataSource, $"os{_n}_{Environment.ProcessId}"),
            new OpenSearchOptions { IndexPrefix = $"contract-{_n}-{Environment.ProcessId}", Replicas = 0 });

    protected override async Task Settle(ISearchIndex index)
    {
        using var client = engine.Client();
        using var _ = await client.PostAsync("/_refresh", null, TestContext.Current.CancellationToken);
    }
}
