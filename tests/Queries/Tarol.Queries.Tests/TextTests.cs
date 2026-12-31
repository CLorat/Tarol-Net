using Tarol.Results;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

/// <summary>A search by part of a text in memory (queries.md §36); PostgreSQL answers alike: Tarol.Queries.Npgsql.IntegrationTests.</summary>
public sealed class TextTests
{
    private static readonly string[] Both = ["title", nameof(AuctionRow.Seller)];

    private static async Task<ProjectionTest<AuctionRow>> Seeded()
    {
        var test = ProjectionTest<AuctionRow>.Create();
        for (var i = 0; i < TextCases.Titles.Length; i++)
            test.Given(Auction.Open($"Söder {i + 1}", TextCases.Titles[i], Now.AddMinutes(i), Now.AddSeconds(i)), A);
        test.Given(Auction.Open("Söder", "Übung of another tenant", Now, Now), B);
        await test.CatchUp();
        return test;
    }

    private static ListQuery Search(string text, params string[] columns) => Query(A) with { Limit = 200, Texts = [new TextFilter(text, columns)] };

    [Fact]
    public async Task A_text_finds_the_rows_that_contain_it_in_upper_and_lower_case()
    {
        var test = await Seeded();

        foreach (var (text, found) in TextCases.Searches)
            (await test.Page(Search(text, "title"))).Items.Select(static r => r.Title).ShouldBe(found, text);
    }

    [Fact]
    public async Task One_of_several_columns_is_enough_and_a_null_one_never_matches()
    {
        var test = await Seeded();

        (await test.Page(Search("SÖDER 1", Both))).Items.Count.ShouldBe(11);                    // 1 and 10 to 19
        (await test.Page(Search("Ubung", Both))).Items.Count.ShouldBe(1);
        (await test.Page(Search("a", nameof(AuctionRow.Winner), "title"))).Items.Count.ShouldBe((await test.Page(Search("a", "title"))).Items.Count);
        (await test.Page(Search("a", "winner"))).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task It_holds_with_the_other_filters_the_count_the_facets_and_the_scope()
    {
        var test = await Seeded();
        var query = Search("söder", "seller") with { Count = true, Facets = ["title"], Limit = 1 };

        (await test.Page(query)).Total.ShouldBe(TextCases.Titles.Length);
        (await test.Page(query with { Filters = [new("title", "axb")] })).Total.ShouldBe(1);
        (await test.Page(query with { Texts = [.. query.Texts, new TextFilter("übung", ["title"])] })).Total.ShouldBe(2);
        (await test.Page(query with { Texts = [.. query.Texts, new TextFilter("übung", ["title"])] })).Facets![0].Values.Count.ShouldBe(2);
        (await test.Page(query.Within(ListScope.None))).Total.ShouldBe(0);
    }

    [Fact]
    public async Task A_cursor_belongs_to_its_text_and_columns()
    {
        var test = await Seeded();
        var query = Search("Söder", "seller") with { Limit = 5 };
        var next = (await test.Page(query)).Next.ShouldNotBeNull();

        (await test.Page(query with { After = next })).Items.Count.ShouldBe(5);
        foreach (var other in new[] { Search("söde", "seller"), Search("Söder", Both), Query(A) })
            Refused(await test.Search(other with { Limit = 5, After = next })).ShouldBe(("after", "Query.Cursor"));
    }

    [Fact]
    public async Task A_text_too_long_or_with_U0000_is_the_callers_mistake_and_a_wrong_column_the_programmers()
    {
        var test = await Seeded();

        (await test.Search(Search(new string('ü', TextFilter.MaxLength), "title"))).IsSuccess.ShouldBeTrue();
        Refused(await test.Search(Search(new string('ü', TextFilter.MaxLength + 1), "title"))).ShouldBe(("Title", "Length"));
        Refused(await test.Search(Search("a\0", "seller", "title"))).ShouldBe(("Seller", "Format"));
        Refused(await test.Search(Query(A) with { Texts = [new TextFilter("a\0", ["title"]) { Member = "Q" }] })).ShouldBe(("Q", "Format"));
        foreach (var columns in new string[][] { [], ["nope"], ["status"], ["title", "ends_at"] })
            await Should.ThrowAsync<ArgumentException>(async () => _ = await test.Search(Search("a", columns)));
    }

    private static (string Field, string Code) Refused(Result<Page<AuctionRow>> result)
    {
        result.TryGetValue(out Violation? violation).ShouldBeTrue();
        var error = violation.ShouldBeOfType<Invalid>().Errors.ShouldHaveSingleItem();
        return (error.Field, error.Code);
    }
}
