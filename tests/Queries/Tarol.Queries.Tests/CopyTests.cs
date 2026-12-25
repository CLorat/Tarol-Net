using Microsoft.Extensions.DependencyInjection;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

/// <summary>A software system of a landscape catalogue (Tarol Atlas 03).</summary>
public partial class SoftwareSystem : AggregateRoot<SoftwareSystem>
{
    public string Name { get; private set; } = "";

    public static SoftwareSystem Create(string name)
    {
        var system = new SoftwareSystem(Id<SoftwareSystem>.New(Now));
        system.Raise(new Created(name));
        return system;
    }

    public Result Rename(string name) => Raise(new Renamed(name));

    public sealed record Created(string Name) : Event;

    public sealed record Renamed(string Name) : Event;

    private void On(Created e) => Name = e.Name;

    private void On(Renamed e) => Name = e.Name;
}

/// <summary>A component of a system; it may move to another one.</summary>
public partial class Component : AggregateRoot<Component>
{
    public Guid System { get; private set; }

    public static Component Add(string name, Guid system)
    {
        var component = new Component(Id<Component>.New(Now));
        component.Raise(new Added(name, system));
        return component;
    }

    public Result Move(Guid system) => Raise(new Moved(system));

    public sealed record Added(string Name, Guid System) : Event;

    public sealed record Moved(Guid System) : Event;

    private void On(Added e) => System = e.System;

    private void On(Moved e) => System = e.System;
}

/// <summary>A link between two components.</summary>
public partial class Link : AggregateRoot<Link>
{
    public static Link Connect(Guid from, Guid to)
    {
        var link = new Link(Id<Link>.New(Now));
        link.Raise(new Connected(from, to));
        return link;
    }

    public sealed record Connected(Guid From, Guid To) : Event;

#pragma warning disable CA1822 // the link decides nothing; its event still needs its On handler
    private void On(Connected e) { }
#pragma warning restore CA1822
}

[Projection("systems")]
public sealed partial record SystemRow(Guid Id, [Sort] string Name)
{
    public static SystemRow When(SoftwareSystem.Created e, RecordedEvent r) => new(r.StreamId, e.Name);

    public SystemRow When(SoftwareSystem.Renamed e) => this with { Name = e.Name };
}

/// <summary>A component with its system's name (the request's example).</summary>
[Projection("components", Version = 2)]
public sealed partial record ComponentRow(Guid Id, [Sort] string Name, Guid System)
{
    [From<SystemRow>(nameof(System), nameof(SystemRow.Name))]
    [Sort] public string SystemName { get; init; } = "";

    public static ComponentRow When(Component.Added e, RecordedEvent r) => new(r.StreamId, e.Name, e.System);

    public ComponentRow When(Component.Moved e) => this with { System = e.System };
}

/// <summary>"link: Webshop/shop-api → CRM/crm-api": copies from a row that copies itself (a chain).</summary>
[Projection("links")]
public sealed partial record LinkRow(Guid Id, Guid From, Guid To)
{
    [From<ComponentRow>(nameof(From), nameof(ComponentRow.Name))]
    public string FromName { get; init; } = "";

    [From<ComponentRow>(nameof(From), nameof(ComponentRow.SystemName))]
    public string FromSystem { get; init; } = "";

    [From<ComponentRow>(nameof(To), nameof(ComponentRow.Name))]
    public string ToName { get; init; } = "";

    [From<ComponentRow>(nameof(To), nameof(ComponentRow.SystemName))]
    public string ToSystem { get; init; } = "";

    public static LinkRow When(Link.Connected e, RecordedEvent r) => new(r.StreamId, e.From, e.To);
}

/// <summary>Two rows copying from each other: each would wait for the other.</summary>
[Projection("cycle-a")]
public sealed partial record CycleARow(Guid Id, Guid Other, string Name)
{
    [From<CycleBRow>(nameof(Other), nameof(CycleBRow.Name))]
    public string OtherName { get; init; } = "";

    public static CycleARow When(Lot.Registered e, RecordedEvent r) => new(r.StreamId, Guid.Empty, "a");
}

[Projection("cycle-b")]
public sealed partial record CycleBRow(Guid Id, Guid Other)
{
    [From<CycleARow>(nameof(Other), nameof(CycleARow.Name))]
    public string Name { get; init; } = "";

    public static CycleBRow When(Lot.Registered e, RecordedEvent r) => new(r.StreamId, Guid.Empty);
}

/// <summary>Columns copied from a referenced row (Tarol Atlas 03, queries.md §21).</summary>
public sealed class CopyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void The_generated_descriptor_names_the_member_the_reference_and_the_referenced_projection()
    {
        var copy = ((IReadOnlyList<ProjectionCopy<ComponentRow>>)CopiesOf<ComponentRow>()).ShouldHaveSingleItem();

        copy.Member.ShouldBe("SystemName");
        copy.Reference.ShouldBe("System");
        copy.Column.Name.ShouldBe("system_name");
        copy.Column.Sortable.ShouldBeTrue();
        copy.ReferenceColumn.Name.ShouldBe("system");
        (copy.FromName, copy.FromVersion).ShouldBe(("systems", 1));
        copy.FromStreamType.ShouldBe(Projections.StreamTypeOf<SoftwareSystem>());
        CopiesOf<SystemRow>().ShouldBeEmpty();
    }

    [Fact]
    public async Task Renaming_a_system_renames_it_in_every_component_row()
    {
        var test = ProjectionTest<ComponentRow>.Create();
        var shop = SoftwareSystem.Create("Webshop");
        var crm = SoftwareSystem.Create("CRM");
        test.Given(shop, A).Given(crm, A);
        var api = Component.Add("shop-api", shop.Id.Value);
        var ui = Component.Add("shop-ui", shop.Id.Value);
        var crmApi = Component.Add("crm-api", crm.Id.Value);
        test.Given(api, A).Given(ui, A).Given(crmApi, A);
        await test.CatchUp();
        test.Rows(A).Select(r => (r.Name, r.SystemName)).ShouldBe([("shop-api", "Webshop"), ("shop-ui", "Webshop"), ("crm-api", "CRM")], ignoreOrder: true);
        var before = (await test.Search(Query(A))).GetValueOrThrow().ETag;

        shop.Rename("Online shop").IsSuccess.ShouldBeTrue();
        test.Given(shop, A);
        await test.CatchUp();

        // the components' streams did not change, their rows did: the page's ETag hashes the copied column too
        (await test.Search(Query(A))).GetValueOrThrow().ETag.ShouldNotBe(before);

        test.Row(api.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("Online shop");
        test.Row(ui.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("Online shop");
        test.Row(crmApi.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("CRM");
    }

    [Fact]
    public async Task A_component_created_before_its_system_gets_the_name_once_the_system_row_exists()
    {
        var test = ProjectionTest<ComponentRow>.Create();
        var system = SoftwareSystem.Create("CRM");
        var component = Component.Add("crm-api", system.Id.Value);
        test.Given(component, A);
        await test.CatchUp();
        test.Row(component.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("");

        test.Given(system, A);
        await test.CatchUp();

        test.Row(component.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("CRM");
    }

    [Fact]
    public async Task A_component_moved_to_another_system_copies_the_other_name()
    {
        var test = ProjectionTest<ComponentRow>.Create();
        var shop = SoftwareSystem.Create("Webshop");
        var crm = SoftwareSystem.Create("CRM");
        var api = Component.Add("api", shop.Id.Value);
        test.Given(shop, A).Given(crm, A).Given(api, A);
        await test.CatchUp();

        api.Move(crm.Id.Value).IsSuccess.ShouldBeTrue();
        test.Given(api, A);
        await test.CatchUp();

        test.Row(api.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("CRM");
    }

    [Fact]
    public async Task The_copy_is_looked_up_in_the_rows_tenant()
    {
        var test = ProjectionTest<ComponentRow>.Create();
        var system = SoftwareSystem.Create("CRM");
        test.Given(system, A);
        var here = Component.Add("here", system.Id.Value);
        var elsewhere = Component.Add("elsewhere", system.Id.Value);
        test.Given(here, A).Given(elsewhere, B);
        await test.CatchUp();

        test.Row(here.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("CRM");
        test.Row(elsewhere.Id.Value, B).ShouldNotBeNull().SystemName.ShouldBe("");
    }

    [Fact]
    public async Task The_host_never_reads_past_the_projection_it_copies_from()
    {
        // without the cap, the component's batch reads the system's row before the systems host has applied the rename,
        // copies "Webshop", and no later event re-copies it
        var test = ProjectionTest<ComponentRow>.Create();
        var system = SoftwareSystem.Create("Webshop");
        test.Given(system, A);
        var systems = test.Referenced.ShouldHaveSingleItem();
        await systems.CatchUp(Ct);
        system.Rename("Online shop").IsSuccess.ShouldBeTrue();
        test.Given(system, A);
        var component = Component.Add("api", system.Id.Value);
        test.Given(component, A);

        await test.Host.CatchUp(Ct);                                             // the systems host is behind
        test.Host.Position.ShouldBe(systems.Position);
        await test.CatchUp();

        test.Row(component.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("Online shop");
    }

    [Fact]
    public async Task Rebuilding_the_projection_gives_the_same_rows()
    {
        var test = ProjectionTest<ComponentRow>.Create(options: new ProjectionOptions { Batch = 3 });
        var shop = SoftwareSystem.Create("Webshop");
        var crm = SoftwareSystem.Create("CRM");
        var early = Component.Add("early", crm.Id.Value);
        test.Given(early, A).Given(shop, A).Given(crm, A);
        var api = Component.Add("api", shop.Id.Value);
        test.Given(api, A);
        await test.CatchUp();
        shop.Rename("Online shop").IsSuccess.ShouldBeTrue();
        crm.Rename("Customers").IsSuccess.ShouldBeTrue();
        api.Move(crm.Id.Value).IsSuccess.ShouldBeTrue();
        test.Given(shop, A).Given(api, A).Given(crm, A);
        test.Given(Component.Add("late", shop.Id.Value), A);
        await test.CatchUp();

        var rebuilt = new InMemoryReadModelStore<ComponentRow> { ReadModels = test.Models };
        await new ProjectionHost<ComponentRow>(test.Feed, rebuilt).CatchUp(Ct);

        Sorted(rebuilt.Rows).ShouldBe(Sorted(test.ReadModels.Rows));
        test.Rows(A).Select(r => (r.Name, r.SystemName)).ShouldBe([("early", "Customers"), ("api", "Customers"), ("late", "Online shop")], ignoreOrder: true);
    }

    [Fact]
    public async Task The_copied_column_filters_and_sorts_like_any_other()
    {
        var test = ProjectionTest<ComponentRow>.Create();
        var shop = SoftwareSystem.Create("Webshop");
        var crm = SoftwareSystem.Create("CRM");
        test.Given(shop, A).Given(crm, A);
        foreach (var (name, system) in new[] { ("a", shop), ("b", crm), ("c", shop), ("d", crm) })
            test.Given(Component.Add(name, system.Id.Value), A);
        await test.CatchUp();

        var sorted = (await test.Search(Query(A) with { Sort = "system_name" })).GetValueOrThrow().Items;
        var filtered = (await test.Search(Query(A) with { Filters = [new ColumnFilter("system_name", "CRM")], Sort = "name", Descending = true })).GetValueOrThrow().Items;

        sorted.Select(r => r.SystemName).ShouldBe(["CRM", "CRM", "Webshop", "Webshop"]);
        filtered.Select(r => r.Name).ShouldBe(["d", "b"]);
    }

    [Fact]
    public async Task A_link_copies_through_a_chain_of_two_projections()
    {
        var test = ProjectionTest<LinkRow>.Create();
        var shop = SoftwareSystem.Create("Webshop");
        var crm = SoftwareSystem.Create("CRM");
        var shopApi = Component.Add("shop-api", shop.Id.Value);
        var crmApi = Component.Add("crm-api", crm.Id.Value);
        var link = Link.Connect(shopApi.Id.Value, crmApi.Id.Value);
        test.Given(link, A).Given(shop, A).Given(crm, A).Given(shopApi, A).Given(crmApi, A);
        await test.CatchUp();
        Shown(test.Row(link.Id.Value, A)).ShouldBe("Webshop/shop-api -> CRM/crm-api");

        crm.Rename("Customers").IsSuccess.ShouldBeTrue();
        test.Given(crm, A);
        await test.CatchUp();

        test.Referenced.Select(h => h.Name).ShouldBe(["systems", "components"]);
        Shown(test.Row(link.Id.Value, A)).ShouldBe("Webshop/shop-api -> Customers/crm-api");
    }

    [Fact]
    public async Task Retention_of_a_referenced_stream_clears_the_copy()
    {
        var test = ProjectionTest<ComponentRow>.Create();
        var system = SoftwareSystem.Create("CRM");
        var other = SoftwareSystem.Create("Webshop");
        var api = Component.Add("api", system.Id.Value);
        var ui = Component.Add("ui", other.Id.Value);
        test.Given(system, A).Given(other, A).Given(api, A).Given(ui, A);
        await test.CatchUp();
        var eraser = Eraser(test);

        await eraser.Deleted([new StreamRef(TenantA.Value, Projections.StreamTypeOf<SoftwareSystem>(), system.Id.Value)], Ct);

        test.Row(api.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("");
        test.Row(ui.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("Webshop");
    }

    [Fact]
    public async Task Erasing_a_referenced_stream_clears_the_copy_and_a_refold_of_the_row_fills_it()
    {
        var test = ProjectionTest<ComponentRow>.Create();
        var system = SoftwareSystem.Create("CRM");
        var other = SoftwareSystem.Create("Webshop");
        var api = Component.Add("api", system.Id.Value);
        var ui = Component.Add("ui", other.Id.Value);
        test.Given(system, A).Given(other, A).Given(api, A).Given(ui, A);
        await test.CatchUp();
        var eraser = Eraser(test);
        var type = Projections.StreamTypeOf<SoftwareSystem>();

        await eraser.Forget(TenantA.Value, Guid.NewGuid(), [new StreamRef(TenantA.Value, type, system.Id.Value)], Ct);
        test.Row(api.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("");

        // the re-fold of a component (its own subject erased) keeps the copy of a system that was not erased
        await eraser.Forget(TenantA.Value, Guid.NewGuid(), [new StreamRef(TenantA.Value, Projections.StreamTypeOf<Component>(), ui.Id.Value)], Ct);
        test.Row(ui.Id.Value, A).ShouldNotBeNull().SystemName.ShouldBe("Webshop");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task An_erasure_and_a_retention_reach_the_copy_of_a_copy_whatever_the_order_and_keep_the_rest(bool linksFirst, bool retention)
    {
        var test = ProjectionTest<LinkRow>.Create();
        var shop = SoftwareSystem.Create("Webshop");
        var crm = SoftwareSystem.Create("CRM");
        var shopApi = Component.Add("shop-api", shop.Id.Value);
        var crmApi = Component.Add("crm-api", crm.Id.Value);
        var link = Link.Connect(shopApi.Id.Value, crmApi.Id.Value);
        var other = Link.Connect(shopApi.Id.Value, shopApi.Id.Value);
        test.Given(shop, A).Given(crm, A).Given(shopApi, A).Given(crmApi, A).Given(link, A).Given(other, A);
        await test.CatchUp();
        var services = new ServiceCollection().AddSingleton<IReadModels>(test.Models).AddSingleton<IDataProtectionStore>(test.Store!).BuildServiceProvider();
        ErasureParticipant[] erasers = [new ProjectionEraser<ComponentRow>(services), new ProjectionEraser<LinkRow>(services)];
        StreamRef[] erased = [new StreamRef(TenantA.Value, Projections.StreamTypeOf<SoftwareSystem>(), crm.Id.Value)];

        foreach (var eraser in linksFirst ? erasers.Reverse() : erasers)
            await (retention ? eraser.Deleted(erased, Ct) : eraser.Forget(TenantA.Value, Guid.NewGuid(), erased, Ct));

        Shown(test.Row(link.Id.Value, A)).ShouldBe("Webshop/shop-api -> /crm-api");
        Shown(test.Row(other.Id.Value, A)).ShouldBe("Webshop/shop-api -> Webshop/shop-api");
    }

    [Fact]
    public async Task A_store_that_cannot_read_the_referenced_rows_is_refused()
    {
        var host = new ProjectionHost<ComponentRow>(new InMemoryAggregateStore(TimeProvider.System), new InMemoryReadModelStore<ComponentRow>());

        (await Should.ThrowAsync<InvalidOperationException>(() => host.RunOnce(Ct))).Message.ShouldContain("its store must come from IReadModels");
        await Should.ThrowAsync<NotSupportedException>(() => ((IReadModelStore<ComponentRow>)new PlainStore()).ClearCopies([new RowKey(Guid.Empty, Guid.NewGuid())], Ct).AsTask());
    }

    [Fact]
    public void Copies_that_wait_on_each_other_are_refused_at_registration()
    {
        var builder = new ProjectionsBuilder(new ServiceCollection());

        Should.Throw<InvalidOperationException>(() => builder.Add<CycleARow>()).Message.ShouldContain("'cycle-a' v1 -> 'cycle-b' v1 -> 'cycle-a' v1");
        Should.NotThrow(() => builder.Add<LinkRow>());
    }

    private static IReadOnlyList<ProjectionCopy<TRow>> CopiesOf<TRow>()
        where TRow : class, IProjection<TRow>
        => TRow.Copies;

    private static string Shown(LinkRow? link)
    {
        link.ShouldNotBeNull();
        return $"{link.FromSystem}/{link.FromName} -> {link.ToSystem}/{link.ToName}";
    }

    private static List<Versioned<ComponentRow>> Sorted(IEnumerable<Versioned<ComponentRow>> rows)
        => [.. rows.OrderBy(r => r.Key.Id)];

    private static ProjectionEraser<ComponentRow> Eraser(ProjectionTest<ComponentRow> test)
    {
        var services = new ServiceCollection()
            .AddSingleton<IReadModels>(test.Models)
            .AddSingleton<IDataProtectionStore>(test.Store!)
            .BuildServiceProvider();
        return new ProjectionEraser<ComponentRow>(services);
    }

    /// <summary>A store of another package that does not implement copies.</summary>
    private sealed class PlainStore : IReadModelStore<ComponentRow>
    {
        public ValueTask Prepare(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask<ProjectionCheckpoint> Checkpoint(CancellationToken cancellationToken) => default;
        public ValueTask<IReadOnlyDictionary<RowKey, Versioned<ComponentRow>>> Load(IReadOnlyCollection<RowKey> keys, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<bool> Write(ProjectionBatch<ComponentRow> batch, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<Versioned<ComponentRow>?> Find(RowKey key, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<Result<Page<ComponentRow>>> Search(ListQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask Replace(IReadOnlyList<Versioned<ComponentRow>> rows, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<int> Remove(IReadOnlyCollection<RowKey> keys, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
