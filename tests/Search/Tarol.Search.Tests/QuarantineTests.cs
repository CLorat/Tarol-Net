using Tarol.Kernel;
using Tarol.Queries;
using Tarol.Results;
using Tarol.Search.Contract;
using Tarol.StronglyTypedId;

namespace Tarol.Search.Tests;

/// <summary>A stream the index refuses is set aside by the search host as by every projection (docs/migration/queries.md §31, search.md §24).</summary>
public sealed class QuarantineTests
{
    private static readonly Id<ITenant> TenantA = Id<ITenant>.New();
    private static readonly Id<ITenant> TenantB = Id<ITenant>.New();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An index that refuses documents whose title starts with "Refused".</summary>
    private sealed class RefusingIndex : ISearchIndex
    {
        private readonly InMemorySearchIndex _inner = new();

        public ValueTask Prepare(SearchIndexDefinition definition, CancellationToken cancellationToken) => _inner.Prepare(definition, cancellationToken);

        public ValueTask<ProjectionCheckpoint> Checkpoint(CancellationToken cancellationToken) => _inner.Checkpoint(cancellationToken);

        public ValueTask<bool> Write(SearchBatch batch, CancellationToken cancellationToken)
        {
            Check(batch.Streams);
            return _inner.Write(batch, cancellationToken);
        }

        public ValueTask Replace(IReadOnlyList<StreamDocuments> streams, CancellationToken cancellationToken)
        {
            Check(streams);
            return _inner.Replace(streams, cancellationToken);
        }

        public ValueTask<Result<SearchPage>> Search(SearchRequest request, CancellationToken cancellationToken) => _inner.Search(request, cancellationToken);

        public ValueTask<IReadOnlyList<SearchHit>> Documents(Guid tenant, IReadOnlyCollection<Guid> aggregates, CancellationToken cancellationToken)
            => _inner.Documents(tenant, aggregates, cancellationToken);

        private static void Check(IReadOnlyList<StreamDocuments> streams)
        {
            if (streams.Any(static s => s.Documents.Any(static d => d.Title.StartsWith("Refused", StringComparison.Ordinal))))
                throw new ProjectionDataException("refused");
        }
    }

    [Fact]
    public async Task A_refused_document_is_set_aside_erased_and_indexed_again_once_it_fits()
    {
        var test = SearchTest.Create(static s => s.Add<Artwork>(), new RefusingIndex());
        var quarantine = new InMemoryProjectionQuarantine();
        var host = new SearchHost(test.Registry, test.Index, test.Store, test.Store, test.Tokens) { Quarantine = quarantine };
        var art = Artwork.Create("Quay", "boats");
        test.Given(art, TenantA);
        await host.CatchUp(Ct);
        _ = art.Rename("Refused quay");
        test.Given(art, TenantA).Given(Artwork.Create("Harbour", "boats"), TenantB);

        await host.CatchUp(Ct);

        host.State.ShouldBe(ProjectionState.Current);
        (await Titles(test, TenantB)).ShouldBe(["Harbour"]);
        (await Titles(test, TenantA)).ShouldBe(["Quay"]);                              // as it was before the refused event
        var stream = (await quarantine.Load("search", 1, Ct)).ShouldHaveSingleItem().Stream;
        stream.Id.ShouldBe(art.Id.Value);

        await host.Reindex([stream], Ct);                                              // an erasure: nothing outdated stays
        (await Titles(test, TenantA)).ShouldBeEmpty();
        (await quarantine.Load("search", 1, Ct)).ShouldHaveSingleItem().RetryRequested.ShouldBeTrue();

        _ = art.Rename("Pier");
        test.Given(art, TenantA);
        await host.CatchUp(Ct);

        (await Titles(test, TenantA)).ShouldBe(["Pier"]);
        (await quarantine.Load("search", 1, Ct)).ShouldBeEmpty();
    }

    private static async Task<string[]> Titles(SearchTest test, Id<ITenant> tenant)
        => [.. (await test.Find("boats", tenant)).GetValueOrThrow().Items.Select(static h => h.Title)];
}
