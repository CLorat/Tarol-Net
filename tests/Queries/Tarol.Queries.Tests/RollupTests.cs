using Microsoft.Extensions.DependencyInjection;
using Tarol.Options;
using Tarol.Persistence;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

/// <summary>Rollups: columns computed from the rows that reference a row (Tarol Atlas 07, queries.md §23), in memory.</summary>
public sealed class RollupTests
{
    private static readonly string[] Names = ["a", "b", "c", "d"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Systems with their components (and the links between those) hosted over one store.</summary>
    private sealed class Catalogue
    {
        public Catalogue(ProjectionOptions? options = null, InMemoryAggregateStore? store = null)
        {
            Store = store ?? new InMemoryAggregateStore(TimeProvider.System);
            Platforms = new ProjectionHost<PlatformRow>(Store, Models.Store<PlatformRow>(), options);
            Parts = new ProjectionHost<PartRow>(Store, Models.Store<PartRow>(), options);
            Wires = new ProjectionHost<WireRow>(Store, Models.Store<WireRow>(), options);
            Suppliers = new ProjectionHost<SupplierRow>(Store, Models.Store<SupplierRow>(), options);
        }

        public InMemoryAggregateStore Store { get; }

        public InMemoryReadModels Models { get; } = new();

        public ProjectionHost<PlatformRow> Platforms { get; }

        public ProjectionHost<PartRow> Parts { get; }

        public ProjectionHost<WireRow> Wires { get; }

        public ProjectionHost<SupplierRow> Suppliers { get; }

        public Catalogue Given<T>(T aggregate)
            where T : Tarol.Primitives.AggregateRoot<T>, Tarol.Primitives.IAggregateRoot<T>
        {
            var expected = aggregate.Version - aggregate.UncommittedChanges.Length;
            Store.Append(aggregate, expected, Context(A), Option.None, CancellationToken.None).AsTask().GetAwaiter().GetResult().IsSuccess.ShouldBeTrue();
            Tarol.Primitives.AggregateChanges.Committed(aggregate);
            return this;
        }

        /// <summary>Every host to the head, in rounds (the parts' copy waits for the platforms).</summary>
        public async Task CatchUp()
        {
            while (await Platforms.CatchUp(Ct) + await Parts.CatchUp(Ct) + await Wires.CatchUp(Ct) + await Suppliers.CatchUp(Ct) > 0)
            {
            }
        }

        public PlatformRow Platform(Platform platform) => Models.Store<PlatformRow>().Rows.Single(r => r.Key.Id == platform.Id.Value).Row;

        public PartRow Part(Part part) => Models.Store<PartRow>().Rows.Single(r => r.Key.Id == part.Id.Value).Row;

        public SupplierRow Supplier(Supplier supplier) => Models.Store<SupplierRow>().Rows.Single(r => r.Key.Id == supplier.Id.Value).Row;
    }

    [Fact]
    public void The_generated_descriptors_name_the_referencing_projection_and_its_columns()
    {
        var rollups = RollupsOf<PlatformRow>();

        rollups.Select(r => (r.Member, r.Kind, r.FromName, r.Reference, r.ReferenceColumn, r.ReferenceIsArray, r.Of, r.OfColumn, r.WhereColumn))
            .ShouldBe([
                ("Parts", RollupKind.Count, "parts", "Platform", "platform", false, null, null, "is_active"),
                ("Frameworks", RollupKind.Collect, "parts", "Platform", "platform", false, "Frameworks", "frameworks", "is_active"),
            ]);
        rollups[0].Column.Sortable.ShouldBeTrue();
        rollups[1].Column.IsArray.ShouldBeTrue();
        rollups[1].OfIsArray.ShouldBeTrue();
        RollupsOf<SupplierRow>().Select(r => (r.ReferenceIsArray, r.OfColumn, r.WhereColumn)).ShouldBe([(true, null, null), (true, "id", null)]);
        RollupsOf<WireRow>().ShouldBeEmpty();
        ProjectionRollups<PlatformRow>.Sources.ShouldBe([("parts", 1)]);
    }

    [Fact]
    public async Task Adding_decommissioning_and_moving_components_change_the_count_and_the_list()
    {
        var catalogue = new Catalogue();
        var shop = global::Tarol.Queries.Tests.Platform.Create("Webshop");
        var crm = global::Tarol.Queries.Tests.Platform.Create("CRM");
        catalogue.Given(shop).Given(crm);
        var api = global::Tarol.Queries.Tests.Part.Add("shop-api", shop.Id.Value, "dotnet 8", "postgres 17");
        var ui = global::Tarol.Queries.Tests.Part.Add("shop-ui", shop.Id.Value, "svelte 5", "dotnet 8");
        catalogue.Given(api).Given(ui);
        await catalogue.CatchUp();

        Shown(catalogue.Platform(shop)).ShouldBe("Webshop 2 [dotnet 8, postgres 17, svelte 5]");          // add two
        Shown(catalogue.Platform(crm)).ShouldBe("CRM 0 []");

        ui.Decommission().IsSuccess.ShouldBeTrue();
        catalogue.Given(ui);
        await catalogue.CatchUp();
        Shown(catalogue.Platform(shop)).ShouldBe("Webshop 1 [dotnet 8, postgres 17]");                   // decommission one

        api.Move(crm.Id.Value).IsSuccess.ShouldBeTrue();
        catalogue.Given(api);
        await catalogue.CatchUp();
        Shown(catalogue.Platform(shop)).ShouldBe("Webshop 0 []");                                         // move: both sides
        Shown(catalogue.Platform(crm)).ShouldBe("CRM 1 [dotnet 8, postgres 17]");
        catalogue.Part(api).PlatformName.ShouldBe("CRM");                                                 // the copy, the other direction
    }

    [Fact]
    public async Task A_component_added_before_its_system_is_counted_once_the_system_row_is_written()
    {
        var catalogue = new Catalogue();
        var crm = global::Tarol.Queries.Tests.Platform.Create("CRM");
        var api = global::Tarol.Queries.Tests.Part.Add("crm-api", crm.Id.Value, "java 21");
        catalogue.Given(api);
        await catalogue.CatchUp();
        catalogue.Models.Store<PlatformRow>().Rows.ShouldBeEmpty();

        catalogue.Given(crm);
        await catalogue.CatchUp();

        Shown(catalogue.Platform(crm)).ShouldBe("CRM 1 [java 21]");
    }

    [Fact]
    public async Task Retention_of_a_component_removes_it_from_its_systems_rollups()
    {
        var catalogue = new Catalogue();
        var shop = global::Tarol.Queries.Tests.Platform.Create("Webshop");
        var api = global::Tarol.Queries.Tests.Part.Add("api", shop.Id.Value, "go 1");
        var ui = global::Tarol.Queries.Tests.Part.Add("ui", shop.Id.Value, "elm 0");
        catalogue.Given(shop).Given(api).Given(ui);
        await catalogue.CatchUp();
        var eraser = Eraser<PartRow>(catalogue);

        await eraser.Deleted([new StreamRef(TenantA.Value, Projections.StreamTypeOf<Part>(), ui.Id.Value)], Ct);

        Shown(catalogue.Platform(shop)).ShouldBe("Webshop 1 [go 1]");

        // an erasure's re-fold of a component keeps what it references: the rollup stays
        await eraser.Forget(TenantA.Value, Guid.NewGuid(), [new StreamRef(TenantA.Value, Projections.StreamTypeOf<Part>(), api.Id.Value)], Ct);
        Shown(catalogue.Platform(shop)).ShouldBe("Webshop 1 [go 1]");
    }

    [Fact]
    public async Task A_link_whose_target_changes_moves_between_the_components_lists()
    {
        var catalogue = new Catalogue();
        var shop = global::Tarol.Queries.Tests.Platform.Create("Webshop");
        var api = global::Tarol.Queries.Tests.Part.Add("api", shop.Id.Value);
        var crm = global::Tarol.Queries.Tests.Part.Add("crm", shop.Id.Value);
        var erp = global::Tarol.Queries.Tests.Part.Add("erp", shop.Id.Value);
        var wire = Wire.Connect(api.Id.Value, crm.Id.Value);
        catalogue.Given(shop).Given(api).Given(crm).Given(erp).Given(wire);
        await catalogue.CatchUp();
        catalogue.Part(crm).NeededBy.ShouldBe([api.Id.Value]);
        catalogue.Part(api).Needs.ShouldBe([crm.Id.Value]);

        wire.Retarget(erp.Id.Value).IsSuccess.ShouldBeTrue();
        catalogue.Given(wire);
        await catalogue.CatchUp();

        catalogue.Part(crm).NeededBy.ShouldBeEmpty();
        catalogue.Part(erp).NeededBy.ShouldBe([api.Id.Value]);
        catalogue.Part(api).Needs.ShouldBe([erp.Id.Value]);

        wire.Remove().IsSuccess.ShouldBeTrue();                                                        // the filter: no longer active
        catalogue.Given(wire);
        await catalogue.CatchUp();
        catalogue.Part(erp).NeededBy.ShouldBeEmpty();
        catalogue.Part(api).Needs.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_list_of_ids_that_drops_an_id_leaves_that_vendors_rollups()
    {
        var catalogue = new Catalogue();
        var acme = global::Tarol.Queries.Tests.Supplier.Create("Acme");
        var initech = global::Tarol.Queries.Tests.Supplier.Create("Initech");
        catalogue.Given(acme).Given(initech);
        var shop = global::Tarol.Queries.Tests.Platform.Create("Webshop", acme.Id.Value, initech.Id.Value, acme.Id.Value);   // listed twice: counted once
        var crm = global::Tarol.Queries.Tests.Platform.Create("CRM", acme.Id.Value);
        catalogue.Given(shop).Given(crm);
        await catalogue.CatchUp();
        catalogue.Supplier(acme).Supports.ShouldBe(2);
        catalogue.Supplier(acme).Platforms.ShouldBe(Sorted(shop.Id.Value, crm.Id.Value));
        catalogue.Supplier(initech).Platforms.ShouldBe([shop.Id.Value]);

        shop.Support(initech.Id.Value).IsSuccess.ShouldBeTrue();
        catalogue.Given(shop);
        await catalogue.CatchUp();

        catalogue.Supplier(acme).Supports.ShouldBe(1);
        catalogue.Supplier(acme).Platforms.ShouldBe([crm.Id.Value]);
        catalogue.Supplier(initech).Supports.ShouldBe(1);
    }

    [Fact]
    public async Task Two_runners_of_the_referencing_projection_do_not_count_twice()
    {
        var catalogue = new Catalogue();
        var shop = global::Tarol.Queries.Tests.Platform.Create("Webshop");
        catalogue.Given(shop);
        await catalogue.CatchUp();
        catalogue.Given(global::Tarol.Queries.Tests.Part.Add("a", shop.Id.Value)).Given(global::Tarol.Queries.Tests.Part.Add("b", shop.Id.Value));
        await catalogue.Platforms.CatchUp(Ct);                                                    // the parts' copy reads no further than the platforms
        var second = new ProjectionHost<PartRow>(catalogue.Store, catalogue.Models.Store<PartRow>());

        // both runners read the same batch; the second one writes while the first is between its read and its write
        catalogue.Parts.CrashBeforeWrite = _ =>
        {
            second.RunOnce(Ct).GetAwaiter().GetResult().ShouldBe(2);
            return false;
        };
        await catalogue.Parts.RunOnce(Ct);
        catalogue.Parts.CrashBeforeWrite = null;
        await catalogue.CatchUp();

        catalogue.Models.Store<PartRow>().Refused.ShouldBe(1);
        catalogue.Platform(shop).Parts.ShouldBe(2);
    }

    [Fact]
    public async Task A_rollup_column_filters_and_sorts_like_any_other()
    {
        var test = ProjectionTest<PlatformRow>.Create();
        var platforms = Names.Select(n => global::Tarol.Queries.Tests.Platform.Create(n)).ToList();
        foreach (var platform in platforms)
            test.Given(platform, A);
        foreach (var (platform, count) in platforms.Zip([2, 0, 3, 0]))
            for (var i = 0; i < count; i++)
                test.Given(global::Tarol.Queries.Tests.Part.Add($"{platform.Id.Value}-{i}", platform.Id.Value, i == 0 ? "go 1" : "rust 1"), A);
        await test.CatchUp();

        var none = (await test.Search(Query(A) with { Filters = [new ColumnFilter("parts", 0)], Sort = "name" })).GetValueOrThrow().Items;
        var sorted = (await test.Search(Query(A) with { Sort = "parts", Descending = true })).GetValueOrThrow().Items;
        var some = (await test.Search(Query(A) with { Ranges = [new RangeFilter("parts", RangeBound.AtLeast, 1)], Sort = "name" })).GetValueOrThrow().Items;
        var rust = (await test.Search(Query(A) with { Sets = [SetFilter.Of("frameworks", ["rust 1"])] })).GetValueOrThrow().Items;

        none.Select(r => r.Name).ShouldBe(["b", "d"]);
        sorted.Select(r => r.Parts).ShouldBe([3, 2, 0, 0]);                                     // ties: by id, descending too
        sorted.Take(2).Select(r => r.Name).ShouldBe(["c", "a"]);
        some.Select(r => r.Name).ShouldBe(["a", "c"]);
        rust.Select(r => r.Name).ShouldBe(["a", "c"], ignoreOrder: true);
        test.Referenced.Select(h => h.Name).ShouldBe(["parts"]);
    }

    [Fact]
    public async Task Rebuilding_the_referenced_projection_while_the_referencing_one_is_current_gives_the_same_rows()
    {
        var catalogue = await History(new ProjectionOptions { Batch = 2 });

        // the components rebuilt alone, from the start, while the links stay current and keep changing
        var rebuild = new Catalogue(new ProjectionOptions { Batch = 2 }, catalogue.Store);
        while (await rebuild.Platforms.CatchUp(Ct) > 0)
        {
        }
        await rebuild.Wires.CatchUp(Ct);
        var (erp, api) = (IdOf(catalogue, "erp"), IdOf(catalogue, "api"));
        var wire = Wire.Connect(erp, api);
        var first = true;
        while (await rebuild.Parts.RunOnce(Ct) > 0)
        {
            if (!first)
                continue;
            first = false;
            catalogue.Given(wire);                                                                // a link written in the middle of the rebuild
            await rebuild.Wires.CatchUp(Ct);
            await rebuild.Platforms.CatchUp(Ct);
        }
        await catalogue.CatchUp();
        await rebuild.CatchUp();

        Rows(rebuild.Models.Store<PartRow>()).ShouldBe(Rows(catalogue.Models.Store<PartRow>()));
        Rows(rebuild.Models.Store<PlatformRow>()).ShouldBe(Rows(catalogue.Models.Store<PlatformRow>()));
        catalogue.Models.Store<PartRow>().Rows.Single(r => r.Key.Id == api).Row.NeededBy.ShouldBe([erp]);
    }

    [Fact]
    public async Task Rebuilding_the_referencing_projection_while_the_referenced_one_is_current_gives_the_same_rows()
    {
        var catalogue = await History(new ProjectionOptions { Batch = 2 });

        // the platforms and components current, then the links rebuilt alone from the start
        var rebuild = new Catalogue(new ProjectionOptions { Batch = 2 }, catalogue.Store);
        while (await rebuild.Platforms.CatchUp(Ct) + await rebuild.Parts.CatchUp(Ct) > 0)
        {
        }
        rebuild.Models.Store<PartRow>().Rows.ShouldAllBe(r => r.Row.NeededBy.Count == 0);
        await rebuild.Wires.CatchUp(Ct);

        Rows(rebuild.Models.Store<PartRow>()).ShouldBe(Rows(catalogue.Models.Store<PartRow>()));
        catalogue.Models.Store<PartRow>().Rows.ShouldContain(r => r.Row.NeededBy.Count > 0);
    }

    [Fact]
    public async Task A_referencing_projection_that_becomes_current_recomputes_every_rollup_over_it()
    {
        var catalogue = await History(new ProjectionOptions { Batch = 2 });
        var rebuild = new Catalogue(new ProjectionOptions { Batch = 2 }, catalogue.Store);
        while (await rebuild.Platforms.CatchUp(Ct) + await rebuild.Parts.CatchUp(Ct) > 0)
        {
        }

        // the links' rebuild reads the whole feed in one batch that leaves the components stale (as an old version's writer would:
        // a batch of exactly Batch events stays building) ...
        var events = 0;
        await foreach (var _ in catalogue.Store.ReadAll(GlobalPosition.Start, 10_000, Ct))
            events++;
        var store = rebuild.Models.Store<WireRow>();
        var wires = new ProjectionHost<WireRow>(catalogue.Store, store, new ProjectionOptions { Batch = events });
        store.SkipDependents = true;
        (await wires.RunOnce(Ct)).ShouldBe(events);
        wires.State.ShouldBe(ProjectionState.Building);
        store.SkipDependents = false;
        Rows(rebuild.Models.Store<PartRow>()).ShouldNotBe(Rows(catalogue.Models.Store<PartRow>()));

        // ... and the batch that makes the links current (no events) recomputes every component's rollups
        (await wires.RunOnce(Ct)).ShouldBe(0);
        wires.State.ShouldBe(ProjectionState.Current);
        Rows(rebuild.Models.Store<PartRow>()).ShouldBe(Rows(catalogue.Models.Store<PartRow>()));
    }

    [Fact]
    public async Task Without_the_recompute_the_rollups_go_stale()
    {
        // the keep-in-step code switched off in a test-only way: the same steps as above leave the old count
        var catalogue = new Catalogue();
        var shop = global::Tarol.Queries.Tests.Platform.Create("Webshop");
        var api = global::Tarol.Queries.Tests.Part.Add("api", shop.Id.Value);
        catalogue.Given(shop).Given(api);
        await catalogue.CatchUp();
        catalogue.Platform(shop).Parts.ShouldBe(1);
        catalogue.Models.Store<PartRow>().SkipDependents = true;

        api.Decommission().IsSuccess.ShouldBeTrue();
        catalogue.Given(api);
        await catalogue.CatchUp();

        catalogue.Platform(shop).Parts.ShouldBe(1);
    }

    [Fact]
    public async Task A_list_with_rollups_is_building_while_the_referencing_projection_builds()
    {
        var catalogue = new Catalogue();
        var shop = global::Tarol.Queries.Tests.Platform.Create("Webshop");
        catalogue.Given(shop).Given(global::Tarol.Queries.Tests.Part.Add("api", shop.Id.Value));
        await catalogue.Platforms.CatchUp(Ct);
        var positions = new ProjectionPositions(catalogue.Models);

        (await catalogue.Models.Store<PlatformRow>().Checkpoint(Ct)).State.ShouldBe(ProjectionState.Current);
        (await positions.Checkpoint<PlatformRow>(Ct)).State.ShouldBe(ProjectionState.Building);           // the parts are not built yet

        await catalogue.CatchUp();
        (await positions.Checkpoint<PlatformRow>(Ct)).State.ShouldBe(ProjectionState.Current);
        (await positions.Checkpoint<WireRow>(Ct)).State.ShouldBe(ProjectionState.Current);
    }

    [Fact]
    public async Task A_read_after_a_change_waits_for_the_referencing_projection_too()
    {
        var catalogue = new Catalogue();
        var shop = global::Tarol.Queries.Tests.Platform.Create("Webshop");
        catalogue.Given(shop);
        await catalogue.CatchUp();
        catalogue.Given(global::Tarol.Queries.Tests.Part.Add("api", shop.Id.Value));
        var position = GlobalPosition.Start;
        await foreach (var e in catalogue.Store.ReadAll(GlobalPosition.Start, 10_000, Ct))
            position = e.Position;
        await catalogue.Platforms.CatchUp(Ct);                                                    // the platforms passed the part's commit
        var positions = new ProjectionPositions(catalogue.Models);

        (await positions.WaitFor<PlatformRow>(position, TimeSpan.FromMilliseconds(50), Ct)).ShouldBeFalse();   // the count is not there yet
        catalogue.Platform(shop).Parts.ShouldBe(0);

        await catalogue.Parts.CatchUp(Ct);
        (await positions.WaitFor<PlatformRow>(position, TimeSpan.FromMilliseconds(50), Ct)).ShouldBeTrue();
        catalogue.Platform(shop).Parts.ShouldBe(1);
        (await positions.WaitFor<WireRow>(position, TimeSpan.FromMilliseconds(50), Ct)).ShouldBeFalse();       // no rollups: its own position
    }

    [Fact]
    public async Task A_pages_ETag_changes_with_a_rollup_and_not_without_a_change()
    {
        var test = ProjectionTest<PlatformRow>.Create();
        var shop = global::Tarol.Queries.Tests.Platform.Create("Webshop");
        test.Given(shop, A);
        await test.CatchUp();
        var before = (await test.Search(Query(A))).GetValueOrThrow().ETag;
        (await test.Search(Query(A))).GetValueOrThrow().ETag.ShouldBe(before);

        test.Given(global::Tarol.Queries.Tests.Part.Add("api", shop.Id.Value, "go 1"), A);         // the platform's stream is unchanged
        await test.CatchUp();

        test.Row(shop.Id.Value, A).ShouldNotBeNull().Parts.ShouldBe(1);
        (await test.Search(Query(A))).GetValueOrThrow().ETag.ShouldNotBe(before);
    }

    [Fact]
    public async Task A_store_that_cannot_read_the_referencing_rows_is_refused()
    {
        var host = new ProjectionHost<PlatformRow>(new InMemoryAggregateStore(TimeProvider.System), new InMemoryReadModelStore<PlatformRow>());

        (await Should.ThrowAsync<InvalidOperationException>(() => host.RunOnce(Ct))).Message.ShouldContain("rolls up the rows of other projections");
    }

    /// <summary>Components moved, decommissioned, links retargeted and removed, a vendor dropped: every hosts current.</summary>
    private static async Task<Catalogue> History(ProjectionOptions options)
    {
        var catalogue = new Catalogue(options);
        var shop = global::Tarol.Queries.Tests.Platform.Create("Webshop");
        var crm = global::Tarol.Queries.Tests.Platform.Create("CRM");
        var parts = new[] { ("api", shop, "dotnet 8"), ("ui", shop, "svelte 5"), ("crm", crm, "java 21"), ("erp", crm, "java 17") }
            .Select(p => global::Tarol.Queries.Tests.Part.Add(p.Item1, p.Item2.Id.Value, p.Item3)).ToList();
        var early = Wire.Connect(parts[0].Id.Value, parts[2].Id.Value);
        catalogue.Given(early).Given(shop).Given(crm);
        foreach (var part in parts)
            catalogue.Given(part);
        var other = Wire.Connect(parts[1].Id.Value, parts[0].Id.Value);
        catalogue.Given(other);
        await catalogue.CatchUp();
        parts[1].Move(crm.Id.Value).IsSuccess.ShouldBeTrue();
        parts[3].Decommission().IsSuccess.ShouldBeTrue();
        early.Retarget(parts[3].Id.Value).IsSuccess.ShouldBeTrue();
        other.Remove().IsSuccess.ShouldBeTrue();
        catalogue.Given(parts[1]).Given(early).Given(parts[3]).Given(other);
        catalogue.Given(Wire.Connect(parts[2].Id.Value, parts[1].Id.Value));
        await catalogue.CatchUp();
        return catalogue;
    }

    private static Guid[] Sorted(params Guid[] ids) => [.. ids.Order(Comparer<Guid>.Create(ColumnValues.CompareIds))];

    private static Guid IdOf(Catalogue catalogue, string name) => catalogue.Models.Store<PartRow>().Rows.Single(r => r.Row.Name == name).Key.Id;

    private static string Shown(PlatformRow row) => $"{row.Name} {row.Parts} [{string.Join(", ", row.Frameworks)}]";

    private static List<string> Rows<TRow>(InMemoryReadModelStore<TRow> store)
        where TRow : class, IProjection<TRow>
        => [.. store.Rows.OrderBy(r => r.Key.Id).Select(r => $"{r.Key} v{r.Version}: " + string.Join("; ", TRow.Columns.Select(c => $"{c.Name}={Text(c.Value(r.Row))}")))];

    private static string Text(object? value) => value is System.Collections.IEnumerable items and not string
        ? "[" + string.Join(", ", items.Cast<object>()) + "]"
        : value?.ToString() ?? "null";

    private static IReadOnlyList<ProjectionRollup<TRow>> RollupsOf<TRow>()
        where TRow : class, IProjection<TRow>
        => TRow.Rollups;

    private static ProjectionEraser<TRow> Eraser<TRow>(Catalogue catalogue)
        where TRow : class, IProjection<TRow>
    {
        var services = new ServiceCollection()
            .AddSingleton<IReadModels>(catalogue.Models)
            .AddSingleton<IDataProtectionStore>(catalogue.Store)
            .BuildServiceProvider();
        return new ProjectionEraser<TRow>(services);
    }
}
