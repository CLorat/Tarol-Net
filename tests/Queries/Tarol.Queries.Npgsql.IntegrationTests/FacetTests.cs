using static Tarol.Queries.Npgsql.IntegrationTests.Setup;

namespace Tarol.Queries.Npgsql.IntegrationTests;

/// <summary>
/// Facet counts in PostgreSQL (queries.md §28): GROUP BY per scalar column (null included), unnest per array element with a row
/// counted once, under the page's WHERE; the answer equals the in-memory store's for every facet, filter and scope.
/// </summary>
[Trait("Category", "Integration")]
public sealed class FacetTests(Postgres postgres)
{
    private static readonly Guid Office = Guid.Parse("0196f000-0000-7000-8000-0000000000c1");
    private static readonly Guid Store = Guid.Parse("0196f000-0000-7000-8000-0000000000c2");
    private static readonly Guid Depot = Guid.Parse("0196f000-0000-7000-8000-0000000000c3");
    private static readonly Guid Team = Guid.Parse("0196f000-0000-7000-8000-0000000000d1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Everything = ["state", "staffed", "owner", "categories", "labels", "code"];

    private static async Task<Setup> Seeded(Postgres postgres)
    {
        var setup = await postgres.Create();
        var at = Postgres.Now;
        await setup.Commit(Plant.Open("Berlin", [Office, Store], Team, true, ["north", "B"], 2, at = at.AddMinutes(1)), TenantA);
        await setup.Commit(Plant.Open("Bonn", [Office, Office], Team, false, ["south", "south", "a"], 1, at = at.AddMinutes(1)), TenantA);
        await setup.Commit(Plant.Open("Celle", [Store], null, true, [], 2, at = at.AddMinutes(1)), TenantA);
        await setup.Commit(Plant.Open("Dresden", [], null, true, ["north", "east"], 3, at = at.AddMinutes(1)), TenantA);
        var closed = Plant.Open("Essen", [Office, Depot], Team, false, ["west", "a"], 4, at = at.AddMinutes(1));
        closed.Close().IsSuccess.ShouldBeTrue();
        await setup.Commit(closed, TenantA);
        await setup.Commit(Plant.Open("Graz", [Office], null, true, [], 5, at.AddMinutes(1)), TenantB);
        await setup.CatchUp(setup.Host<PlantRow>());
        return setup;
    }

    private static async Task<Page<PlantRow>> PageOf(IReadModelStore<PlantRow> store, ListQuery query)
    {
        var result = await store.Search(query, Ct);
        result.TryGetValue(out Page<PlantRow>? page).ShouldBeTrue(result.ToString());
        return page!;
    }

    private static string Text(Page<PlantRow> page)
        => string.Join(" | ", page.Facets!.Select(f => f.Column + (f.Capped ? "+" : "") + ": "
            + string.Join(", ", f.Values.Select(v => $"{v.Value ?? "null"}={v.Count} ({v.Value?.GetType().Name})"))));

    [Fact]
    public async Task Facets_answer_like_the_in_memory_store()
    {
        var setup = await Seeded(postgres);
        var store = setup.ReadModels.Store<PlantRow>();
        var memory = ProjectionTest<PlantRow>.Over(setup.Store);
        await setup.CatchUp(memory.Host);
        var plants = Query(TenantA) with { Sort = "name", Limit = 1, Facets = Everything };

        foreach (var query in new[]
        {
            plants, plants with { Filters = [new("state", PlantState.Open)] }, plants with { Count = true, Offset = 2 },
            plants.Within(ListScope.In("categories", [Store])), plants.Within(ListScope.None), Query(TenantB) with { Facets = Everything },
            plants with { Ranges = [new("code", RangeBound.AtLeast, (short)2)] },
        })
        {
            var sql = await PageOf(store, query);
            var mem = await PageOf(memory.ReadModels, query);
            Text(sql).ShouldBe(Text(mem));
            sql.ETag.ShouldBe(mem.ETag);
        }
    }

    [Fact]
    public async Task Each_facet_is_counted_per_value_per_element_and_in_order()
    {
        var setup = await Seeded(postgres);

        var page = await PageOf(setup.ReadModels.Store<PlantRow>(), Query(TenantA) with { Facets = Everything, Limit = 1 });

        Text(page).ShouldBe(
            "state: 0=4 (Int32), 1=1 (Int32) | staffed: True=3 (Boolean), False=2 (Boolean) | owner: " + Team + "=3 (Guid), null=2 () | "
            + "categories: " + Office + "=3 (Guid), " + Store + "=2 (Guid), " + Depot + "=1 (Guid) | "
            + "labels: a=2 (String), north=2 (String), B=1 (String), east=1 (String), south=1 (String), west=1 (String) | "   // equal counts ordinal (B before a)
            + "code: 2=2 (Int16), 1=1 (Int16), 3=1 (Int16), 4=1 (Int16)");
        page.Items.Count.ShouldBe(1);
    }

    [Fact]
    public async Task More_values_than_the_cap_are_cut_to_the_most_frequent()
    {
        var setup = await postgres.Create();
        var at = Postgres.Now;
        for (var i = 0; i < ListQuery.MaxFacetValues + 1; i++)
            await setup.Commit(Plant.Open($"P{i:D4}", [], Guid.CreateVersion7(), true, [$"l{i:D4}", "all"], 1, at = at.AddSeconds(1)), TenantA);
        await setup.CatchUp(setup.Host<PlantRow>());

        var page = await PageOf(setup.ReadModels.Store<PlantRow>(), Query(TenantA) with { Facets = ["labels", "owner"], Limit = 1 });

        var labels = page.Facets![0];
        labels.Capped.ShouldBeTrue();
        labels.Values.Count.ShouldBe(ListQuery.MaxFacetValues);
        labels.Values[0].ShouldBe(new FacetCount("all", ListQuery.MaxFacetValues + 1));
        labels.Values[1].ShouldBe(new FacetCount("l0000", 1));                             // equal counts by value, ordinal
        var owners = page.Facets[1];                                                        // a scalar column: one owner per plant
        owners.Capped.ShouldBeTrue();
        owners.Values.Count.ShouldBe(ListQuery.MaxFacetValues);
    }
}
