using System.Security.Cryptography;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Queries;
using Tarol.StronglyTypedId;

namespace Tarol.Search.Contract;

/// <summary>
/// The contract every <see cref="ISearchIndex"/> passes (docs/migration/search.md §3, §11): tenant first, types, ranking, AND,
/// phrases, exclusions, OR, prefix, typos, counts, snippets, cursor pages, entities through their aggregate, re-index on change,
/// audience, blind tokens, erasure, retention, export, the fingerprint guard and the checkpoint guard. An implementation's test
/// class derives from it and creates a fresh, empty index per test.
/// </summary>
public abstract class SearchContract
{
    protected static readonly Id<ITenant> TenantA = (Id<ITenant>)Guid.Parse("0196f000-0000-7000-8000-0000000000aa");
    protected static readonly Id<ITenant> TenantB = (Id<ITenant>)Guid.Parse("0196f000-0000-7000-8000-0000000000bb");
    protected static Option<Id<ITenant>> A => TenantA;
    protected static Option<Id<ITenant>> B => TenantB;

    /// <summary>A fresh, empty index.</summary>
    protected abstract Task<ISearchIndex> NewIndex();

    /// <summary>Another process's index on the same storage as the last <see cref="NewIndex"/>; <see langword="null"/>: the index keeps one version.</summary>
    protected virtual ISearchIndex? Another() => null;

    /// <summary>Waits until the index shows what was written (an engine's refresh); in-memory and PostgreSQL: nothing.</summary>
    protected virtual Task Settle(ISearchIndex index) => Task.CompletedTask;

    private InMemoryKeyStore? _keys;

    protected async Task<SearchTest> Test(bool keys = false)
    {
        _keys = keys ? new InMemoryKeyStore(new ConfiguredKeyEncryptionKey("contract", RandomNumberGenerator.GetBytes(32)), TimeProvider.System) : null;
        return SearchTest.Create(s => s.Add<Artwork>().Add<Artist>(), await NewIndex(), _keys, keys ? ContractJson.Codec() : null);
    }

    protected async Task Index(SearchTest test)
    {
        await test.CatchUp();
        await Settle(test.Index);
    }

    protected static async Task<SearchPage> Ok(SearchTest test, SearchQuery query, Option<Id<ITenant>> tenant = default)
        => (await test.Find(query, tenant)).GetValueOrThrow();

    protected static async Task<SearchPage> Ok(SearchTest test, string text, Option<Id<ITenant>> tenant = default) => await Ok(test, new SearchQuery(text), tenant);

    /// <summary>The single hit of a snippet search in tenant A, with a snippet. When it has none, the failure says what the index
    /// answered and what the same search answers again at once: a hit without a snippet that has one on the second search points
    /// at timing, one without both times at the engine's answer (Typesense: its typo fallback returns hits without snippets).</summary>
    protected static async Task<SearchHit> SnippetHit(SearchTest test, SearchQuery query)
    {
        var first = await Ok(test, query, A);
        if (first.Items.Count == 1 && first.Items[0].Snippet is not null)
            return first.Items[0];
        var again = await Ok(test, query, A);
        throw new ShouldAssertException($"'{query.Text}' should find one hit with a snippet.\nfirst:  {Describe(first)}\nagain:  {Describe(again)}");
    }

    private static string Describe(SearchPage page)
        => $"{page.Items.Count} hit(s), version {page.Version} at {page.Position}: " + string.Join("; ", page.Items.Select(static h =>
            $"{h.Type} '{h.Title}' score {h.Score.ToString(System.Globalization.CultureInfo.InvariantCulture)}, snippet {(h.Snippet is null ? "null" : "'" + h.Snippet + "'")}, {h.Highlights.Count} highlight(s)"));

    [Fact]
    public async Task Tenant_first_a_tenant_never_sees_another_tenants_documents()
    {
        var test = await Test();
        var mine = Artwork.Create("Sunset over harbour", "boats at dusk");
        test.Given(mine, A).Given(Artwork.Create("Sunset over harbour", "the same words in B"), B);
        await Index(test);

        var a = await Ok(test, "harbour", A);
        a.Items.ShouldHaveSingleItem().Id.ShouldBe(mine.Id.Value);
        (await Ok(test, "harbour", B)).Items.ShouldHaveSingleItem().Id.ShouldNotBe(mine.Id.Value);
        (await Ok(test, "harbour")).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Another_stream_type_is_not_indexed()
    {
        var test = await Test();
        test.Given(Note.Write("harbour note"), A);
        await Index(test);

        (await Ok(test, "harbour", A)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_entity_is_found_by_its_own_field_and_shown_through_its_aggregate()
    {
        var test = await Test();
        var art = Artwork.Create("Sunset over harbour", "boats");
        var edition = art.AddEdition("museum edition");
        test.Given(art, A);
        await Index(test);

        var hit = (await Ok(test, "museum", A)).Items.ShouldHaveSingleItem();
        hit.Type.ShouldBe(Artwork.StreamType + ".edition");
        hit.Id.ShouldBe(edition.Id.Value);
        hit.Aggregate.ShouldBe(art.Id.Value);
        hit.Title.ShouldBe("Sunset over harbour");
    }

    [Fact]
    public async Task The_type_filter_runs_in_the_index_and_counts_are_exact()
    {
        var test = await Test();
        var art = Artwork.Create("Harbour at noon", "light");
        art.AddEdition("harbour print");
        test.Given(art, A).Given(Artist.Create("Harbour painter", "paints the sea"), A);
        await Index(test);

        var all = await Ok(test, new SearchQuery("harbour") { Counts = true }, A);
        all.Items.Count.ShouldBe(3);
        all.Counts.ShouldNotBeNull();
        all.Counts![Artwork.StreamType].ShouldBe(1);
        all.Counts[Artwork.StreamType + ".edition"].ShouldBe(1);
        all.Counts[Artist.StreamType].ShouldBe(1);
        all.CountsCapped.ShouldBeFalse();
        var artists = await Ok(test, new SearchQuery("harbour") { Types = [Artist.StreamType] }, A);
        artists.Items.ShouldHaveSingleItem().Type.ShouldBe(Artist.StreamType);
        (await test.Find(new SearchQuery("harbour") { Types = ["nope"] }, A)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task A_title_match_ranks_above_a_body_match_and_all_words_must_match()
    {
        var test = await Test();
        var body = Artwork.Create("Lot seven", "a harbour study in light");
        var title = Artwork.Create("Harbour light", "a study");
        test.Given(body, A).Given(title, A).Given(Artwork.Create("Harbour", "night"), A);
        await Index(test);

        var page = await Ok(test, "harbour light", A);
        page.Items.Select(h => h.Id).ShouldBe([title.Id.Value, body.Id.Value]);
    }

    [Fact]
    public async Task Phrases_exclusions_and_or()
    {
        var test = await Test();
        var a = Artwork.Create("Harbour light", "evening");
        var b = Artwork.Create("Light over the harbour", "morning");
        var c = Artwork.Create("Glaciers", "ice");
        test.Given(a, A).Given(b, A).Given(c, A);
        await Index(test);

        (await Ok(test, "\"harbour light\"", A)).Items.ShouldHaveSingleItem().Id.ShouldBe(a.Id.Value);
        (await Ok(test, "harbour -morning", A)).Items.ShouldHaveSingleItem().Id.ShouldBe(a.Id.Value);
        (await Ok(test, "evening OR glaciers", A)).Items.Select(h => h.Id).Order().ShouldBe(new[] { a.Id.Value, c.Id.Value }.Order());
        (await Ok(test, "'); DROP TABLE x; --", A)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_prefix_on_the_last_word()
    {
        var test = await Test();
        var lake = Artwork.Create("Mountain lake", "glaciers");
        test.Given(lake, A);
        await Index(test);

        (await Ok(test, "moun", A)).Items.ShouldBeEmpty();
        (await Ok(test, new SearchQuery("moun") { Prefix = true }, A)).Items.ShouldHaveSingleItem().Id.ShouldBe(lake.Id.Value);
    }

    [Fact]
    public async Task A_typo_still_finds_when_nothing_else_does()
    {
        var test = await Test();
        var art = Artwork.Create("Sunset over harbour", "boats");
        art.AddEdition("museum print");                                          // shows its aggregate's title, but is not found by it
        test.Given(art, A);
        await Index(test);

        (await Ok(test, "harbuor", A)).Items.ShouldHaveSingleItem().Id.ShouldBe(art.Id.Value);
    }

    [Fact]
    public async Task A_snippet_marks_the_matched_word()
    {
        var test = await Test();
        test.Given(Artwork.Create("Mountain lake", "watercolour of a lake below glaciers"), A);
        await Index(test);

        var hit = await SnippetHit(test, new SearchQuery("glaciers") { Snippets = true });
        hit.Snippet.ShouldNotBeNull();
        hit.Snippet!.ShouldContain("glacier", Case.Insensitive);
        hit.Highlights.ShouldNotBeEmpty();
        hit.Highlights.ShouldAllBe(h => hit.Snippet.Substring(h.Start, h.Length).Contains("glacier", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_snippet_is_plain_text_and_markup_in_the_document_stays_text()        // BC-8: no HTML from the server
    {
        var test = await Test();
        test.Given(Artwork.Create("<script>alert(1)</script> Glacier", "a lake <b>below</b> <script>alert(2)</script> glaciers and <img src=x onerror=alert(3)>"), A);
        await Index(test);

        var hit = await SnippetHit(test, new SearchQuery("glaciers") { Snippets = true });
        hit.Title.ShouldBe("<script>alert(1)</script> Glacier");
        var snippet = hit.Snippet.ShouldNotBeNull();
        snippet.ShouldNotContain(SearchSnippets.Open);
        snippet.ShouldNotContain(SearchSnippets.Close);
        hit.Highlights.ShouldNotBeEmpty();
        foreach (var h in hit.Highlights)
        {
            (h.Start >= 0 && h.Length > 0 && h.Start + h.Length <= snippet.Length).ShouldBeTrue($"{h} in '{snippet}'");
            snippet.Substring(h.Start, h.Length).ShouldContain("glacier", Case.Insensitive);
        }
        // whatever markup the engine kept is the document's own text: nothing was added around the matches
        snippet.ShouldNotContain("<b>glacier", Case.Insensitive);
    }

    [Fact]
    public async Task Cursor_pages_have_no_repeat_and_a_foreign_cursor_is_refused()
    {
        var test = await Test();
        for (var i = 0; i < 5; i++)
            test.Given(Artwork.Create($"Harbour {i}", "boats"), A);
        await Index(test);

        var seen = new List<Guid>();
        string? after = null;
        var pages = 0;
        do
        {
            var page = await Ok(test, new SearchQuery("harbour") { Limit = 2, After = after }, A);
            seen.AddRange(page.Items.Select(h => h.Id));
            after = page.Next;
            pages++;
        }
        while (after is not null && pages < 10);
        pages.ShouldBe(3);
        seen.Distinct().Count().ShouldBe(5);
        var first = await Ok(test, new SearchQuery("harbour") { Limit = 2 }, A);
        (await test.Find(new SearchQuery("boats") { Limit = 2, After = first.Next }, A)).IsSuccess.ShouldBeFalse();
        (await test.Find(new SearchQuery("harbour") { Limit = 0 }, A)).IsSuccess.ShouldBeFalse();
        (await test.Find(new SearchQuery("harbour") { After = "not-a-cursor" }, A)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task A_change_reindexes_the_aggregate_and_its_entities()
    {
        var test = await Test();
        var art = Artwork.Create("Sunset over harbour", "boats");
        art.AddEdition("museum edition");
        test.Given(art, A);
        await Index(test);
        art.Rename("Dawn over harbour");
        test.Given(art, A);
        await Index(test);

        (await Ok(test, "sunset", A)).Items.ShouldBeEmpty();
        (await Ok(test, "dawn", A)).Items.ShouldHaveSingleItem();
        (await Ok(test, "museum", A)).Items.ShouldHaveSingleItem().Title.ShouldBe("Dawn over harbour");
    }

    [Fact]
    public async Task The_audience_restricts_documents_that_have_one()
    {
        var test = await Test();
        var ada = Artwork.Create("Harbour private", "boats", seller: "ada");
        var open = Artwork.Create("Harbour public", "boats");
        test.Given(ada, A).Given(open, A);
        await Index(test);

        (await Ok(test, new SearchQuery("harbour") { Audience = ["bob"] }, A)).Items.ShouldHaveSingleItem().Id.ShouldBe(open.Id.Value);
        (await Ok(test, new SearchQuery("harbour") { Audience = ["ada", "role:x"] }, A)).Items.Count.ShouldBe(2);
        (await Ok(test, "harbour", A)).Items.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("alice.smith", "alicesmith")]
    [InlineData("alice.smith", "ALICE.SMITH")]
    [InlineData("alice.smith", "alice smith")]
    [InlineData("alice.smith", "alice")]
    [InlineData("alice", "alice.smith")]
    [InlineData("Admin", "admin")]
    [InlineData("admin", "ad-min")]
    [InlineData("ab", "a`b")]
    [InlineData("a`b", "ab")]
    [InlineData("jose", "josé")]
    [InlineData("a,b", "a")]
    public async Task The_audience_is_compared_exactly(string restricted, string caller)
    {
        var test = await Test();
        var secret = Artwork.Create("Harbour secret", "boats", seller: restricted);
        var open = Artwork.Create("Harbour public", "boats");
        test.Given(secret, A).Given(open, A);
        await Index(test);

        var other = await Ok(test, new SearchQuery("harbour") { Audience = [caller], Counts = true }, A);
        other.Items.ShouldHaveSingleItem().Id.ShouldBe(open.Id.Value);
        other.Counts.ShouldNotBeNull()[Artwork.StreamType].ShouldBe(1);
        (await Ok(test, new SearchQuery("harbour") { Audience = [restricted, caller], Counts = true }, A)).Counts.ShouldNotBeNull()[Artwork.StreamType].ShouldBe(2);
        (await Ok(test, new SearchQuery("harbuor") { Audience = [caller] }, A)).Items.ShouldHaveSingleItem().Id.ShouldBe(open.Id.Value);      // the typo fallback
        (await Ok(test, new SearchQuery("harbuor") { Audience = [restricted] }, A)).Items.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_document_larger_than_an_engine_takes_is_found_by_its_first_text()
    {
        var test = await Test();
        var words = string.Join(' ', Enumerable.Range(0, 200_000).Select(static i => $"w{i:x8}"));      // above a tsvector's 1 MB
        var art = Artwork.Create("Lighthouse " + new string('港', 40_000), "glaciers " + words);          // above a keyword's 32,766 bytes
        var hidden = Artwork.Create("Lighthouse " + new string('港', 40_000), "glaciers " + words, seller: "ada");
        test.Given(art, A).Given(hidden, A).Given(Artwork.Create("Harbour", "boats"), A);
        await Index(test);

        foreach (var text in new[] { "lighthouse", "glaciers", "w00000009" })
            (await Ok(test, new SearchQuery(text) { Audience = ["bob"] }, A)).Items.ShouldHaveSingleItem().Id.ShouldBe(art.Id.Value);
        (await Ok(test, "lighthouse", A)).Items.ShouldAllBe(h => h.Title.StartsWith("Lighthouse 港") && h.Title.Length == SearchLimits.MaxTitle);
        (await Ok(test, "harbour", A)).Items.ShouldHaveSingleItem();
    }

    // the texts that make the most of a tsvector's 1 MB: PostgreSQL stores a hyphenated word and both its parts, and folds a numeral like VIII to more bytes
    [Theory]
    [InlineData("two letters on each side")]
    [InlineData("numerals")]
    public async Task A_text_that_grows_in_an_index_is_found_by_its_first_text(string shape)
    {
        static char Letter(long i) => (char)(0x4E00 + (i % 20_000));
        static string Numerals(int i) => string.Concat(Enumerable.Range(0, 20).Select(bit => (((uint)i * 2654435761U) >> bit & 1) == 0 ? 'ⅷ' : 'Ⅶ'));
        var words = shape == "numerals"
            ? Enumerable.Range(0, 7_000).Select(static i => $"{Numerals(2 * i)}-{Numerals((2 * i) + 1)}")
            : Enumerable.Range(1, 50_000).Select(static i => $"{Letter(i)}{Letter((i * 7919L) + (i / 20_000))}-{Letter(i * 31L)}{Letter((i * 7717L) + (i / 20_000))}");
        var test = await Test();
        var art = Artwork.Create("Lighthouse", "glaciers " + string.Join(' ', words));
        test.Given(art, A);
        await Index(test);

        (await Ok(test, "glaciers", A)).Items.ShouldHaveSingleItem().Id.ShouldBe(art.Id.Value);
    }

    [Fact]
    public async Task After_a_raised_version_an_instance_that_is_not_the_runner_answers_from_the_new_one()
    {
        var ct = TestContext.Current.CancellationToken;
        static SearchRegistry Second() => new SearchRegistry { Version = 2, Loaders = 1 }.Add<Artwork>().Add<Artist>();
        var test = await Test();
        if (Another() is not { } written || Another() is not { } behindTheGate || Another() is not { } withoutHost)
            return;
        test.Given(Artwork.Create("Harbour", "boats"), A);
        await Index(test);
        using var host = new SearchHost(Second(), behindTheGate, test.Store, test.Store, test.Tokens, gate: new ClosedGate());
        await host.StartAsync(ct);
        ISearch[] others = [new SearchService(Second(), behindTheGate, test.Tokens), new SearchService(Second(), withoutHost, test.Tokens)];
        var context = OperationContext.Start(Actor.User("u"), A, TimeProvider.System);
        foreach (var search in others)
            (await search.Search(new SearchQuery("harbour"), context, ct)).GetValueOrThrow().Version.ShouldBe(1);           // the new one is not built

        var runner = new SearchHost(Second(), written, test.Store, test.Store, test.Tokens);
        await runner.CatchUp(ct);
        var later = Artwork.Create("Lighthouse", "boats");
        test.Given(later, A);
        await runner.CatchUp(ct);
        await Settle(written);

        foreach (var search in others)
        {
            var page = (await search.Search(new SearchQuery("lighthouse"), context, ct)).GetValueOrThrow();
            page.Version.ShouldBe(2);
            page.Items.ShouldHaveSingleItem().Id.ShouldBe(later.Id.Value);
        }
        (await behindTheGate.Checkpoint(ct)).ShouldBe(await written.Checkpoint(ct));                                         // Tarol-Read-After waits for it
        await host.StopAsync(ct);
    }

    private sealed class ClosedGate : IProjectionGate
    {
        public TimeSpan RetryEvery => TimeSpan.FromSeconds(5);

        public ValueTask<IProjectionGateLease?> TryEnter(string name, int version, CancellationToken cancellationToken) => ValueTask.FromResult<IProjectionGateLease?>(null);
    }

    [Fact]
    public async Task Personal_data_is_found_only_by_its_exact_value_and_never_as_text()
    {
        var test = await Test(keys: true);
        var art = Artwork.Create("Portrait", "a portrait", owner: "Ada Lovelace");
        test.Given(art, A);
        await Index(test);

        (await Ok(test, "ada lovelace", A)).Items.ShouldHaveSingleItem().Id.ShouldBe(art.Id.Value);
        (await Ok(test, "  ADA   Lovelace ", A)).Items.ShouldHaveSingleItem();
        (await Ok(test, "lovelace", A)).Items.ShouldBeEmpty();
        (await Ok(test, "ada lovelace", B)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_erased_subject_is_no_longer_found_after_the_index_took_part()
    {
        var test = await Test(keys: true);
        var art = Artwork.Create("Portrait", "a portrait", owner: "Ada Lovelace");
        test.Given(art, A);
        await Index(test);

        await _keys!.EraseSubject(TenantA.Value, art.Id.Value, CancellationToken.None);
        (await Ok(test, "ada lovelace", A)).Items.ShouldHaveSingleItem();     // a tombstone alone does not reach the index
        var streams = await test.Store.StreamsOf(TenantA.Value, art.Id.Value, CancellationToken.None);
        (await test.Host.Reindex(streams, CancellationToken.None)).ShouldBe(1);
        await Settle(test.Index);

        (await Ok(test, "ada lovelace", A)).Items.ShouldBeEmpty();
        (await Ok(test, "portrait", A)).Items.ShouldHaveSingleItem();          // the rest stays searchable
    }

    [Fact]
    public async Task An_erasure_and_a_retention_reach_every_stored_version()
    {
        var test = await Test(keys: true);
        var (ada, bob, eve) = (Artwork.Create("Portrait one", "a portrait", owner: "Ada Lovelace"), Artwork.Create("Portrait two", "a portrait", owner: "Bob Hope"),
            Artwork.Create("Portrait three", "a portrait", owner: "Eve Black"));
        test.Given(ada, A).Given(bob, A).Given(eve, A);
        await Index(test);
        if (Another() is not { } second || Another() is not { } first)
            return;
        var quarantine = new InMemoryProjectionQuarantine();
        SearchRegistry Registry(int version) => new SearchRegistry { Version = version, Loaders = 1 }.Add<Artwork>().Add<Artist>();
        SearchHost Host(ISearchIndex index, int version, IProjectionQuarantine? set = null)
            => new(Registry(version), index, test.Store, test.Store, test.Tokens) { Quarantine = set };
        async Task<Guid[]> Find(SearchHost host, string text, int version)
        {
            await Settle(host.Index);
            var token = await test.Tokens.Token(TenantA.Value, text, create: false, CancellationToken.None);
            var page = (await host.Index.Search(new SearchRequest(TenantA.Value, text) { ExactToken = token }, CancellationToken.None)).GetValueOrThrow();
            page.Version.ShouldBe(version);
            return [.. page.Items.Select(static h => h.Id).Order()];
        }
        async Task<IReadOnlyList<StreamRef>> Erase(Artwork art)
        {
            await _keys!.EraseSubject(TenantA.Value, art.Id.Value, CancellationToken.None);
            return await test.Store.StreamsOf(TenantA.Value, art.Id.Value, CancellationToken.None);
        }
        Guid[] all = [.. new[] { ada.Id.Value, bob.Id.Value, eve.Id.Value }.Order()];

        // version 2 is built by the process that erases: version 1 answers meanwhile
        var newer = Host(second, 2, quarantine);
        await second.Prepare(Registry(2).Definition(), CancellationToken.None);
        (await Find(newer, "ada lovelace", 1)).ShouldBe([ada.Id.Value]);
        await newer.Reindex(await Erase(ada), CancellationToken.None);
        (await Find(newer, "ada lovelace", 1)).ShouldBeEmpty();
        (await Find(newer, "portrait", 1)).ShouldBe(all);

        // the erasing process runs version 1: it cannot write version 2, so the documents go and their runner is asked for them
        await newer.CatchUp(CancellationToken.None);
        (await Find(newer, "bob hope", 2)).ShouldBe([bob.Id.Value]);
        var older = Host(first, 1, quarantine);
        await older.Reindex(await Erase(bob), CancellationToken.None);
        (await Find(newer, "bob hope", 2)).ShouldBeEmpty();
        await Host(second, 2, quarantine).CatchUp(CancellationToken.None);
        (await Find(newer, "bob hope", 2)).ShouldBeEmpty();
        (await Find(newer, "portrait", 2)).ShouldBe(all);
        var blind = Host(first, 1);
        var streams = await Erase(eve);
        (await Should.ThrowAsync<InvalidOperationException>(() => blind.Reindex(streams, CancellationToken.None))).Message.ShouldContain("v2");

        // retention
        await newer.Remove([new StreamRef(TenantA.Value, Artwork.StreamType, ada.Id.Value)], CancellationToken.None);
        (await Find(older, "portrait", 1)).ShouldNotContain(ada.Id.Value);
        (await Find(newer, "portrait", 2)).ShouldNotContain(ada.Id.Value);

        // a whole tenant, also the types the running version no longer searches
        (await first.Documents(TenantA.Value, all, CancellationToken.None)).ShouldNotBeEmpty();
        var narrow = new SearchHost(new SearchRegistry { Version = 3, Loaders = 1 }.Add<Artist>(), Another()!, test.Store, test.Store, test.Tokens) { Quarantine = quarantine };
        await new SearchEraser(new Services(narrow, test.Store)).ForgetTenant(TenantA.Value, CancellationToken.None);
        await Settle(first);
        (await first.Documents(TenantA.Value, all, CancellationToken.None)).ShouldBeEmpty();
        (await second.Documents(TenantA.Value, all, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_runner_of_an_older_version_is_asked_for_the_documents_the_erasing_version_does_not_have()
    {
        var test = await Test(keys: true);
        var (ada, lear) = (Artwork.Create("Portrait one", "a portrait", owner: "Ada Lovelace"), Artist.Create("Edward Lear", "a poet"));
        var note = Note.Write("no version searches it");
        test.Given(ada, A).Given(lear, A).Given(note, A);
        await Index(test);                                                          // version 1, which still answers somewhere
        if (Another() is not { } second || Another() is not { } first)
            return;
        var quarantine = new InMemoryProjectionQuarantine();
        // version 2 cannot apply the artwork, and does not search artists any more
        var newer = new SearchHost(new SearchRegistry { Version = 2, Loaders = 1 }.Add<Artwork>(), second, test.Store, test.Store, test.Tokens) { Quarantine = quarantine };
        await newer.CatchUp(CancellationToken.None);
        var art = new StreamRef(TenantA.Value, Artwork.StreamType, ada.Id.Value);
        await quarantine.Save(new QuarantineEntry("search", 2, art, GlobalPosition.Start, Guid.NewGuid(), 1, "refused", TimeProvider.System.GetUtcNow()), CancellationToken.None);
        await _keys!.EraseSubject(TenantA.Value, ada.Id.Value, CancellationToken.None);

        await newer.Reindex([art, new StreamRef(TenantA.Value, Artist.StreamType, lear.Id.Value), new StreamRef(TenantA.Value, Note.StreamType, note.Id.Value)], CancellationToken.None);
        await Settle(first);
        Guid[] both = [ada.Id.Value, lear.Id.Value];
        var older = new SearchHost(new SearchRegistry { Version = 1, Loaders = 1 }.Add<Artwork>().Add<Artist>(), first, test.Store, test.Store, test.Tokens) { Quarantine = quarantine };
        await older.CatchUp(CancellationToken.None);
        await Settle(first);

        (await first.Documents(TenantA.Value, both, CancellationToken.None)).Select(static d => d.Aggregate).Order().ShouldBe(both.Order());
        (await quarantine.Load("search", 1, CancellationToken.None)).ShouldBeEmpty();
    }

    private sealed class Services(params object[] all) : IServiceProvider
    {
        public object? GetService(Type serviceType) => Array.Find(all, serviceType.IsInstanceOfType);
    }

    [Fact]
    public async Task Retention_removes_the_documents_of_deleted_streams_and_export_lists_them_before()
    {
        var test = await Test();
        var art = Artwork.Create("Sunset over harbour", "boats");
        art.AddEdition("museum edition");
        test.Given(art, A);
        await Index(test);

        (await test.Index.Documents(TenantA.Value, [art.Id.Value], CancellationToken.None)).Count.ShouldBe(2);
        await test.Host.Remove([new StreamRef(TenantA.Value, Artwork.StreamType, art.Id.Value)], CancellationToken.None);
        await Settle(test.Index);

        (await Ok(test, "harbour", A)).Items.ShouldBeEmpty();
        (await Ok(test, "museum", A)).Items.ShouldBeEmpty();
        (await test.Index.Documents(TenantA.Value, [art.Id.Value], CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_version_prepared_for_other_members_is_refused()
    {
        var index = await NewIndex();
        var definition = new SearchIndexDefinition(1, "aaaaaaaaaaaaaaaa", [new SearchType("artwork", "Artwork", "artwork")]);
        await index.Prepare(definition, CancellationToken.None);
        await index.Prepare(definition, CancellationToken.None);

        await Should.ThrowAsync<InvalidOperationException>(async () => await index.Prepare(definition with { Fingerprint = "bbbbbbbbbbbbbbbb" }, CancellationToken.None));
    }

    [Fact]
    public async Task The_checkpoint_moves_only_from_where_the_batch_read()
    {
        var test = await Test();
        test.Given(Artwork.Create("Harbour", "boats"), A);
        await Index(test);
        var at = (await test.Index.Checkpoint(CancellationToken.None)).Position;
        at.ShouldNotBe(GlobalPosition.Start);

        (await test.Index.Write(new SearchBatch([], GlobalPosition.Start, at, ProjectionState.Current), CancellationToken.None)).ShouldBeFalse();
        (await test.Index.Checkpoint(CancellationToken.None)).Position.ShouldBe(at);
        (await test.Index.Write(new SearchBatch([], at, at, ProjectionState.Building), CancellationToken.None)).ShouldBeFalse();   // nor back (queries.md §35)
        (await test.Index.Checkpoint(CancellationToken.None)).ShouldBe(new ProjectionCheckpoint(at, ProjectionState.Current));
        test.Host.State.ShouldBe(ProjectionState.Current);
    }
}
