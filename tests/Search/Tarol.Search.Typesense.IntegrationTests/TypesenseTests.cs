using System.Security.Cryptography;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Queries;
using Tarol.Search.Contract;
using Tarol.Search.Npgsql;
using Tarol.StronglyTypedId;

namespace Tarol.Search.Typesense.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class TypesenseTests(Engine engine)
{
    private static readonly Id<ITenant> Tenant = (Id<ITenant>)Guid.Parse("0196f000-0000-7000-8000-0000000000ee");

    private TypesenseIndex Index(int? n = null)
    {
        n ??= engine.Next();
        return new TypesenseIndex(engine.Client(), new NpgsqlSearchCheckpoints(engine.DataSource, $"tst{n}_{Environment.ProcessId}"),
            new TypesenseOptions { CollectionPrefix = $"t_{n}_{Environment.ProcessId}" });
    }

    [Fact]
    public async Task German_and_english_documents_stem_and_fold_accents()
    {
        var test = SearchTest.Create(s => s.Add<Artwork>(), Index());
        var de = Artwork.Create("Café Müller", "Gemälde in Öl, Häuser am Fluss", language: "de");
        var en = Artwork.Create("Cafe Society", "paintings of houses by the river", language: "en");
        test.Given(de, Tenant).Given(en, Tenant);
        await test.CatchUp();

        async Task<Guid[]> Find(string text, string? language)
            => [.. (await test.Find(new SearchQuery(text) { Language = language }, Tenant)).GetValueOrThrow().Items.Select(h => h.Id)];
        (await Find("gemalde", "de")).ShouldBe([de.Id.Value]);
        (await Find("house", "en")).ShouldBe([en.Id.Value]);
        (await Find("cafe", null)).Order().ShouldBe(new[] { de.Id.Value, en.Id.Value }.Order());
    }

    [Fact]
    public async Task A_new_version_builds_while_the_old_one_answers()
    {
        var n = engine.Next();
        var v1 = SearchTest.Create(s => s.Add<Artwork>(), Index(n));
        var art = Artwork.Create("Sunset over harbour", "boats");
        v1.Given(art, Tenant);
        await v1.CatchUp();

        var v2 = Index(n);
        await v2.Prepare(new SearchRegistry { Version = 2 }.Add<Artwork>().Definition(), TestContext.Current.CancellationToken);
        var page = (await v2.Search(new SearchRequest(Tenant.Value, "harbour"), TestContext.Current.CancellationToken)).GetValueOrThrow();

        page.Version.ShouldBe(1);
        page.State.ShouldBe(ProjectionState.Current);
        page.Items.ShouldHaveSingleItem().Id.ShouldBe(art.Id.Value);
    }

    [Fact]
    public async Task A_collection_that_keeps_the_values_themselves_is_compared_exactly_until_a_new_version_answers()
    {
        var ct = TestContext.Current.CancellationToken;
        var n = engine.Next();
        var prefix = $"t_{n}_{Environment.ProcessId}";
        var registry = new SearchRegistry().Add<Artwork>();
        using (var http = engine.Client())
        {
            // what the package before this format wrote: a version record without a format
            (await http.PostAsJsonAsync("/collections", new { name = prefix + "_versions", fields = new[] { new { name = "fingerprint", type = "string", index = false, optional = true } } }, ct)).EnsureSuccessStatusCode();
            (await http.PostAsJsonAsync($"/collections/{prefix}_versions/documents", new { id = "1", fingerprint = registry.Definition().Fingerprint }, ct)).EnsureSuccessStatusCode();
        }
        var test = SearchTest.Create(s => s.Add<Artwork>(), Index(n));
        var mine = Artwork.Create("Harbour mine", "boats", seller: "alicesmith");
        test.Given(mine, Tenant);
        for (var i = 0; i < 300; i++)                                          // more than one page of documents that only look like the caller's
            test.Given(Artwork.Create("Harbour secret", "boats", seller: i % 2 == 0 ? "alice.smith" : "alice`smith"), Tenant);
        await test.CatchUp();

        async Task Check(ISearchIndex index, int version, string caller)
        {
            foreach (var text in new[] { "harbour", "harbuor", "harbour OR boats" })
            {
                var page = (await index.Search(new SearchRequest(Tenant.Value, text) { Audience = [caller], Counts = true, Limit = 50 }, ct)).GetValueOrThrow();
                page.Version.ShouldBe(version);
                page.Items.ShouldHaveSingleItem().Id.ShouldBe(mine.Id.Value);
                page.Counts.ShouldNotBeNull()[Artwork.StreamType].ShouldBe(1);
                page.CountsCapped.ShouldBeFalse();
                page.Next.ShouldBeNull();
            }
        }
        await Check(test.Index, 1, "alicesmith");
        using (var http = engine.Client())
            (await http.GetStringAsync($"/collections/{prefix}_v1/documents/search?q=mine&query_by=a", ct)).ShouldContain("alicesmith");

        // a new version is built with the hashes; until it is current the old one answers, compared as exactly
        var second = Index(n);
        var host = new SearchHost(new SearchRegistry { Version = 2 }.Add<Artwork>(), second, test.Store, test.Store, test.Tokens);
        await second.Prepare(new SearchRegistry { Version = 2 }.Add<Artwork>().Definition(), ct);
        await Check(second, 1, "alicesmith");
        await host.CatchUp(ct);
        await Check(second, 2, "alicesmith");
        using (var http = engine.Client())
            (await http.GetStringAsync($"/collections/{prefix}_v2/documents/search?q=mine&query_by=a", ct)).ShouldNotContain("alicesmith");
    }

    [Fact]
    public async Task A_search_before_the_index_is_first_prepared_loses_no_restricted_document_and_no_exact_value()
    {
        var ct = TestContext.Current.CancellationToken;
        var n = engine.Next();
        await new NpgsqlSearchCheckpoints(engine.DataSource, $"tst{n}_{Environment.ProcessId}").Prepare(1, ct);        // the table exists: another projection of the application uses it
        var (runner, standby) = (Index(n), Index(n));
        foreach (var early in new[] { runner, standby })                         // requests arrive while the first version is prepared
            await Should.ThrowAsync<HttpRequestException>(async () => _ = await early.Search(new SearchRequest(Tenant.Value, "harbour") { Audience = ["ada"] }, ct));
        var keys = new InMemoryKeyStore(new ConfiguredKeyEncryptionKey("test", RandomNumberGenerator.GetBytes(32)), TimeProvider.System);
        var test = SearchTest.Create(s => s.Add<Artwork>(), runner, keys, ContractJson.Codec());
        var art = Artwork.Create("Harbour", "boats", owner: "Ada Lovelace", seller: "ada");
        test.Given(art, Tenant);
        await test.CatchUp();
        var restarted = Index(n);
        await restarted.Prepare(test.Registry.Definition(), ct);

        var context = OperationContext.Start(Actor.User("u"), Tenant, TimeProvider.System);
        foreach (var index in new[] { runner, standby, restarted })
            foreach (var text in new[] { "harbour", "ada lovelace" })
                (await new SearchService(test.Registry, index, test.Tokens).Search(new SearchQuery(text) { Audience = ["ada"] }, context, ct)).GetValueOrThrow()
                    .Items.ShouldHaveSingleItem().Id.ShouldBe(art.Id.Value);
    }

    [Fact]
    public async Task An_unreachable_server_is_a_readiness_problem()
    {
        using var dead = TypesenseTarolBuilderExtensions.Client(new Uri("http://127.0.0.1:1"), "throwaway");
        var index = new TypesenseIndex(dead, new InMemorySearchCheckpoints());

        await Should.ThrowAsync<HttpRequestException>(async () => await index.Prepare(new SearchRegistry().Add<Artwork>().Definition(), TestContext.Current.CancellationToken));

        index.Problem.ShouldNotBeNull().ShouldContain("did not answer");
        Index().Problem.ShouldBeNull();
    }

    [Theory]
    [InlineData("{\"success\":true}\n{\"code\":400,\"document\":\"…\",\"error\":\"Field `title` must be a string.\",\"success\":false}", true)]
    [InlineData("{\"success\":true}\n{\"code\":503,\"error\":\"Not Ready or Lagging\",\"success\":false}", false)]
    [InlineData("{\"code\":400,\"error\":\"x\",\"success\":false}\n{\"error\":\"x\",\"success\":false}", false)]
    public void Only_a_document_refused_with_400_is_refused_for_good(string lines, bool forGood) => TypesenseIndex.RefusedForGood(lines).ShouldBe(forGood);
}
