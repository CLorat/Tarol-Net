using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

/// <summary>
/// Facet counts on the in-memory store (queries.md §28): per value of an enum, a boolean and a nullable reference, per element of
/// an array, under the query's filters and scope, never limited by the page; ordered by count, capped, covered by the ETag.
/// </summary>
public sealed class FacetTests
{
    internal static readonly Guid Office = Guid.Parse("0196f000-0000-7000-8000-0000000000c1");
    internal static readonly Guid Store = Guid.Parse("0196f000-0000-7000-8000-0000000000c2");
    internal static readonly Guid Depot = Guid.Parse("0196f000-0000-7000-8000-0000000000c3");
    internal static readonly Guid Team = Guid.Parse("0196f000-0000-7000-8000-0000000000d1");

    /// <summary>Five plants in tenant A (one closed), one in tenant B.</summary>
    private static async Task<ProjectionTest<PlantRow>> Seeded()
    {
        var test = ProjectionTest<PlantRow>.Create();
        var at = Now;
        test.Given(Plant.Open("Berlin", [Office, Store], Team, true, ["north"], 10.5, at = at.AddMinutes(1)), A);
        test.Given(Plant.Open("Bonn", [Office, Office], Team, false, ["south", "south"], 1, at = at.AddMinutes(1)), A);   // a category held twice
        test.Given(Plant.Open("Celle", [Store], null, true, [], 2, at = at.AddMinutes(1)), A);
        test.Given(Plant.Open("Dresden", [], null, true, ["north", "east"], 3, at = at.AddMinutes(1)), A);
        var closed = Plant.Open("Essen", [Office, Depot], Team, false, ["west"], 4, at = at.AddMinutes(1));
        closed.Close().IsSuccess.ShouldBeTrue();
        test.Given(closed, A);
        test.Given(Plant.Open("Graz", [Office], null, true, [], 5, at.AddMinutes(1)), B);
        await test.CatchUp();
        return test;
    }

    private static ListQuery Plants => Query(A) with { Sort = "name", Limit = 1 };

    private static async Task<Page<PlantRow>> PageOf(ProjectionTest<PlantRow> test, ListQuery query)
    {
        var result = await test.Search(query);
        result.TryGetValue(out Page<PlantRow>? page).ShouldBeTrue(result.ToString());
        return page!;
    }

    internal static Dictionary<string, List<(object? Value, long Count)>> Counts(Page<PlantRow> page)
        => page.Facets!.ToDictionary(f => f.Column, f => f.Values.Select(v => (v.Value, v.Count)).ToList());

    [Fact]
    public async Task A_facet_counts_every_row_of_the_filters_not_the_page()
    {
        var test = await Seeded();

        var page = await PageOf(test, Plants with { Facets = ["state", nameof(PlantRow.Staffed), "owner"] });

        page.Items.Count.ShouldBe(1);                                                       // the page holds one row…
        var counts = Counts(page);                                                         // …the counts cover all five
        counts["state"].ShouldBe([(0, 4L), (1, 1L)]);                                      // the enum as its stored number
        counts["staffed"].ShouldBe([(true, 3L), (false, 2L)]);
        counts["owner"].ShouldBe([(Team, 3L), (null, 2L)]);                                // a null column is a value of its own
        page.Facets!.Select(f => f.Column).ShouldBe(["state", "staffed", "owner"]);         // the query's order, columns by their name
        page.Facets!.ShouldAllBe(f => !f.Capped);
    }

    [Fact]
    public async Task An_array_facet_counts_each_row_once_per_element()
    {
        var test = await Seeded();

        var counts = Counts(await PageOf(test, Plants with { Facets = ["categories", "labels"] }));

        counts["categories"].ShouldBe([(Office, 3L), (Store, 2L), (Depot, 1L)]);           // Bonn holds Office twice: once
        counts["labels"].ShouldBe([("north", 2L), ("east", 1L), ("south", 1L), ("west", 1L)]);   // equal counts by value; no null bucket
    }

    [Fact]
    public async Task The_filters_and_the_scope_apply_to_the_counts()
    {
        var test = await Seeded();

        var open = Counts(await PageOf(test, Plants with { Filters = [new("state", PlantState.Open)], Facets = ["categories"] }));
        var scoped = Counts(await PageOf(test, (Plants with { Facets = ["categories"] }).Within(ListScope.In("categories", [Store]))));
        var nobody = await PageOf(test, (Plants with { Facets = ["categories", "state"] }).Within(ListScope.None));
        var other = Counts(await PageOf(test, Query(B) with { Facets = ["categories"] }));

        open["categories"].ShouldBe([(Office, 2L), (Store, 2L)]);                          // Essen is closed
        scoped["categories"].ShouldBe([(Store, 2L), (Office, 1L)]);                        // only the rows the caller may read
        nobody.Facets!.ShouldAllBe(f => f.Values.Count == 0);                               // no row, no count; never an unfiltered one
        other["categories"].ShouldBe([(Office, 1L)]);                                      // the tenant's rows only
    }

    [Fact]
    public async Task The_counts_do_not_depend_on_the_cursor_or_the_offset()
    {
        var test = await Seeded();
        var first = await PageOf(test, Plants with { Facets = ["state"] });

        var second = await PageOf(test, Plants with { Facets = ["state"], After = first.Next });
        var offset = await PageOf(test, Plants with { Facets = ["state"], Offset = 3 });

        Counts(second)["state"].ShouldBe(Counts(first)["state"]);
        Counts(offset)["state"].ShouldBe(Counts(first)["state"]);
        first.Next.ShouldNotBeNull();
    }

    [Fact]
    public async Task No_facet_asked_gives_no_facets_and_the_tag_of_before()
    {
        var test = await Seeded();

        var plain = await PageOf(test, Plants);
        var faceted = await PageOf(test, Plants with { Facets = ["state"] });

        plain.Facets.ShouldBeNull();
        faceted.Items.Select(r => r.Id).ShouldBe(plain.Items.Select(r => r.Id));
        faceted.ETag.ShouldNotBe(plain.ETag);                                               // the tag covers the counts
        plain.ETag.ShouldBe(Cursor.ETag(plain.Items.Select(r => (r.Id, 1L)), plain.Next, null));
    }

    [Fact]
    public async Task A_change_of_a_count_on_another_page_changes_the_tag()
    {
        var test = await Seeded();
        var before = await PageOf(test, Plants with { Facets = ["state"] });                // Berlin is the first row

        var dresden = Plant.Open("Zwickau", [], null, false, [], 1, Now.AddHours(1));
        dresden.Close().IsSuccess.ShouldBeTrue();
        test.Given(dresden, A);
        await test.CatchUp();
        var after = await PageOf(test, Plants with { Facets = ["state"] });

        after.Items.Select(r => r.Id).ShouldBe(before.Items.Select(r => r.Id));
        Counts(after)["state"].ShouldBe([(0, 4L), (1, 2L)]);
        after.ETag.ShouldNotBe(before.ETag);
    }

    [Fact]
    public async Task A_facet_is_an_id_a_text_a_boolean_or_an_integer_column()
    {
        var test = await Seeded();

        await Should.ThrowAsync<ArgumentException>(async () => _ = await test.Search(Plants with { Facets = ["area"] }));    // a double
        await Should.ThrowAsync<ArgumentException>(async () => _ = await test.Search(Plants with { Facets = ["nope"] }));
        var tooMany = await test.Search(Plants with { Facets = [.. Enumerable.Repeat("state", ListQuery.MaxFacets + 1)] });
        tooMany.TryGetValue(out Tarol.Results.Violation? violation).ShouldBeTrue();
        violation.ShouldBeOfType<Tarol.Results.Invalid>().Errors.Single().Field.ShouldBe("facets");
        Counts(await PageOf(test, Plants with { Facets = ["state", "State"] })).Count.ShouldBe(1);   // a column once, by name or member
    }

    [Fact]
    public void A_facet_keeps_the_most_frequent_values_and_says_it_is_capped()
    {
        var counts = Enumerable.Range(0, ListQuery.MaxFacetValues + 2).Select(i => new FacetCount(i, i % 3 + 1)).ToList();

        var facet = Facet.Of("n", ColumnType.Int4, counts);

        facet.Capped.ShouldBeTrue();
        facet.Values.Count.ShouldBe(ListQuery.MaxFacetValues);
        facet.Values[0].ShouldBe(new FacetCount(2, 3));                                     // count first, then the value
        facet.Values.Select(v => v.Count).ShouldBeInOrder(SortDirection.Descending);
        Facet.Of("n", ColumnType.Int4, counts.Take(3)).Capped.ShouldBeFalse();
        Facet.Of("n", ColumnType.Int4, [new(1, 0)]).Values.ShouldBeEmpty();                 // a zero count is no value
    }
}
