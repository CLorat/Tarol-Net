using System.Globalization;
using Tarol.Queries.Tests;
using static Tarol.Queries.Npgsql.IntegrationTests.Setup;

namespace Tarol.Queries.Npgsql.IntegrationTests;

/// <summary>A search by part of a text in PostgreSQL (queries.md §36): it finds what the in-memory store finds.</summary>
[Trait("Category", "Integration")]
public sealed class TextTests(Postgres postgres)
{
    private static ListQuery Search(string text, params string[] columns) => Query(TenantA) with { Limit = 200, Texts = [new TextFilter(text, columns)] };

    private async Task<(IReadModelStore<AuctionRow> Sql, IReadModelStore<AuctionRow> Memory)> Seeded(IReadOnlyList<string> titles)
    {
        var setup = await postgres.Create();
        for (var i = 0; i < titles.Count; i++)
            await setup.Commit(Auction.Open($"Söder {i + 1}", titles[i], Postgres.Now, Postgres.Now.AddSeconds(i)), TenantA);
        await setup.Commit(Auction.Open("Söder", "Übung of another tenant", Postgres.Now, Postgres.Now), TenantB);
        await setup.CatchUp(setup.Host<AuctionRow>());
        var memory = ProjectionTest<AuctionRow>.Over(setup.Store);
        await setup.CatchUp(memory.Host);
        return (setup.ReadModels.Store<AuctionRow>(), memory.ReadModels);
    }

    [Fact]
    public async Task A_text_finds_the_rows_that_contain_it_like_the_in_memory_store()
    {
        var (sql, memory) = await Seeded(TextCases.Titles);

        foreach (var (text, found) in TextCases.Searches)
            (await sql.All(Search(text, "title"))).Select(static r => r.Title).ShouldBe(found, text);
        foreach (var query in new[]
        {
            Search("SÖDER 1", "title", "seller") with { Count = true, Limit = 3, Facets = ["title"] },
            Search("a", "winner", "title") with { Count = true, Sort = "ends_at", Descending = true },
            Search("a", "winner"),
            Search("söder", "seller") with { Texts = [new TextFilter("söder", ["seller"]), new TextFilter("ÜBUNG", ["title"])] },
            Search("söder", "seller") with { Filters = [new("title", "axb")], Ranges = [new("title", RangeBound.AtLeast, "a")] },
            Search("söder", "seller").Within(ListScope.None),
        })
        {
            var (page, expected) = ((await sql.Search(query, TestContext.Current.CancellationToken)).Ok(), (await memory.Search(query, TestContext.Current.CancellationToken)).Ok());
            page.Items.ShouldBe(expected.Items);
            (page.Total, page.Next, page.ETag).ShouldBe((expected.Total, expected.Next, expected.ETag));
        }
    }

    [Fact]
    public async Task Every_letter_is_found_by_its_other_case()
    {
        var blocks = TextCases.Alphabet().ToList();
        var (sql, memory) = await Seeded(blocks);

        blocks.Count.ShouldBeGreaterThan(80);
        foreach (var block in blocks)
            foreach (var (text, lower) in new[] { (block.ToLowerInvariant(), true), (block.ToUpperInvariant(), false) })
            {
                var found = (await sql.All(Search(text, "title"))).Select(static r => r.Title).ToList();
                found.ShouldBe((await memory.All(Search(text, "title"))).Select(static r => r.Title), string.Create(CultureInfo.InvariantCulture, $"{text} (U+{(int)block[0]:x4})"));
                if (lower)
                    found.ShouldContain(block);
            }
    }
}
