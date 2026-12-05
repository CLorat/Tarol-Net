using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Queries.Npgsql.IntegrationTests.Setup;

namespace Tarol.Queries.Npgsql.IntegrationTests;

/// <summary>A software system of a landscape catalogue (Tarol Atlas 03).</summary>
public partial class SoftwareSystem : AggregateRoot<SoftwareSystem>
{
    public string Name { get; private set; } = "";

    public static SoftwareSystem Create(string name)
    {
        var system = new SoftwareSystem(Id<SoftwareSystem>.New(Postgres.Now));
        system.Raise(new Created(name));
        return system;
    }

    public Result Rename(string name) => Raise(new Renamed(name));

    public sealed record Created(string Name) : Event;

    public sealed record Renamed(string Name) : Event;

    private void On(Created e) => Name = e.Name;

    private void On(Renamed e) => Name = e.Name;
}

public partial class Component : AggregateRoot<Component>
{
    public Guid System { get; private set; }

    public static Component Add(string name, Guid system)
    {
        var component = new Component(Id<Component>.New(Postgres.Now));
        component.Raise(new Added(name, system));
        return component;
    }

    public sealed record Added(string Name, Guid System) : Event;

    private void On(Added e) => System = e.System;
}

public partial class Link : AggregateRoot<Link>
{
    public static Link Connect(Guid from, Guid to)
    {
        var link = new Link(Id<Link>.New(Postgres.Now));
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

[Projection("components", Version = 2)]
public sealed partial record ComponentRow(Guid Id, [Sort] string Name, Guid System)
{
    [From<SystemRow>(nameof(System), nameof(SystemRow.Name))]
    [Sort] public string SystemName { get; init; } = "";

    public static ComponentRow When(Component.Added e, RecordedEvent r) => new(r.StreamId, e.Name, e.System);
}

[Projection("links")]
public sealed partial record LinkRow(Guid Id, Guid From, Guid To)
{
    [From<ComponentRow>(nameof(From), nameof(ComponentRow.SystemName))]
    public string FromSystem { get; init; } = "";

    [From<ComponentRow>(nameof(To), nameof(ComponentRow.SystemName))]
    public string ToSystem { get; init; } = "";

    public static LinkRow When(Link.Connected e, RecordedEvent r) => new(r.StreamId, e.From, e.To);
}

/// <summary>Columns copied from a referenced row in PostgreSQL (Tarol Atlas 03, queries.md §21).</summary>
[Trait("Category", "Integration")]
public sealed class CopyTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs the systems host, then the components host, until both have passed the last commit.</summary>
    private static async Task CatchUp(Setup setup, params ProjectionHost[] hosts)
    {
        foreach (var host in hosts)
            await setup.CatchUp(host);
    }

    [Fact]
    public async Task Renaming_a_system_updates_the_components_rows_in_the_batch()
    {
        var setup = await postgres.Create();
        var shop = SoftwareSystem.Create("Webshop");
        var crm = SoftwareSystem.Create("CRM");
        await setup.Commit(shop, TenantA);
        await setup.Commit(crm, TenantA);
        var api = Component.Add("shop-api", shop.Id.Value);
        var ui = Component.Add("shop-ui", shop.Id.Value);
        var crmApi = Component.Add("crm-api", crm.Id.Value);
        foreach (var c in new[] { api, ui, crmApi })
            await setup.Commit(c, TenantA);
        var systems = setup.Host<SystemRow>();
        var components = setup.Host<ComponentRow>();
        await CatchUp(setup, systems, components);
        var table = $"{setup.Schema}.rm_components_v2";
        (await postgres.Scalar($"SELECT count(*) FROM {table} WHERE system_name = 'Webshop'")).ShouldBe(2L);

        shop.Rename("Online shop").IsSuccess.ShouldBeTrue();
        await setup.Commit(shop, TenantA);
        await CatchUp(setup, systems, components);

        (await postgres.Scalar($"SELECT count(*) FROM {table} WHERE system_name = 'Online shop' AND doc->>'systemName' = 'Online shop'")).ShouldBe(2L);
        (await setup.ReadModels.Store<ComponentRow>().Find(new RowKey(TenantA.Value, crmApi.Id.Value), Ct)).ShouldNotBeNull().Row.SystemName.ShouldBe("CRM");
        (await postgres.Scalar($"SELECT indexdef FROM pg_indexes WHERE schemaname = '{setup.Schema}' AND indexname = 'rm_components_v2_r2'"))
            .ShouldBe($"CREATE INDEX rm_components_v2_r2 ON {table} USING btree (tenant, system)");
    }

    [Fact]
    public async Task A_component_created_before_its_system_gets_the_name_once_the_system_row_exists()
    {
        var setup = await postgres.Create();
        var system = SoftwareSystem.Create("CRM");
        var component = Component.Add("crm-api", system.Id.Value);
        await setup.Commit(component, TenantA);
        var systems = setup.Host<SystemRow>();
        var components = setup.Host<ComponentRow>();
        await CatchUp(setup, systems, components);
        var store = setup.ReadModels.Store<ComponentRow>();
        (await store.Find(new RowKey(TenantA.Value, component.Id.Value), Ct)).ShouldNotBeNull().Row.SystemName.ShouldBe("");

        await setup.Commit(system, TenantA);
        await CatchUp(setup, systems, components);

        (await store.Find(new RowKey(TenantA.Value, component.Id.Value), Ct)).ShouldNotBeNull().Row.SystemName.ShouldBe("CRM");
    }

    [Fact]
    public async Task The_copied_column_sorts_and_filters_in_SQL_like_the_in_memory_store()
    {
        var setup = await postgres.Create();
        var shop = SoftwareSystem.Create("Webshop");
        var crm = SoftwareSystem.Create("CRM");
        await setup.Commit(shop, TenantA);
        await setup.Commit(crm, TenantA);
        foreach (var (name, system) in new[] { ("a", shop), ("b", crm), ("c", shop), ("d", crm), ("e", shop) })
            await setup.Commit(Component.Add(name, system.Id.Value), TenantA);
        await CatchUp(setup, setup.Host<SystemRow>(), setup.Host<ComponentRow>());
        var memory = ProjectionTest<ComponentRow>.Over(setup.Store);
        await memory.CatchUp();
        var store = setup.ReadModels.Store<ComponentRow>();
        ListQuery[] queries =
        [
            Query(TenantA) with { Sort = "system_name", Limit = 2 },
            Query(TenantA) with { Sort = "system_name", Descending = true, Limit = 2 },
            Query(TenantA) with { Filters = [new ColumnFilter("system_name", "CRM")], Sort = "name" },
            Query(TenantA) with { Sets = [SetFilter.Of("system_name", ["CRM", "nobody"])] },
        ];

        foreach (var query in queries)
            (await store.All(query)).ShouldBe(await memory.ReadModels.All(query), query.ToString());
        (await store.All(queries[0])).Select(r => r.SystemName).ShouldBe(["CRM", "CRM", "Webshop", "Webshop", "Webshop"]);
        (await store.All(queries[2])).Select(r => r.Name).ShouldBe(["b", "d"]);
    }

    [Fact]
    public async Task Rebuilding_the_projection_gives_the_same_rows()
    {
        var setup = await postgres.Create();
        var shop = SoftwareSystem.Create("Webshop");
        var crm = SoftwareSystem.Create("CRM");
        var early = Component.Add("early", crm.Id.Value);
        await setup.Commit(early, TenantA);
        await setup.Commit(shop, TenantA);
        await setup.Commit(crm, TenantA);
        await setup.Commit(Component.Add("api", shop.Id.Value), TenantA);
        await setup.Commit(Component.Add("other tenant", shop.Id.Value), TenantB);
        var systems = setup.Host<SystemRow>(new ProjectionOptions { Batch = 2 });
        var components = setup.Host<ComponentRow>(new ProjectionOptions { Batch = 2 });
        await CatchUp(setup, systems, components);
        shop.Rename("Online shop").IsSuccess.ShouldBeTrue();
        crm.Rename("Customers").IsSuccess.ShouldBeTrue();
        await setup.Commit(shop, TenantA);
        await setup.Commit(Component.Add("late", shop.Id.Value), TenantA);
        await setup.Commit(crm, TenantA);
        await CatchUp(setup, systems, components);

        // the rebuild: the same projection from the start into another schema, reading the current systems rows
        var rebuilt = new NpgsqlReadModelStore<ComponentRow>(postgres.DataSource, Postgres.Json, setup.Schema + "_rebuilt") { ReadModels = setup.ReadModels };
        await setup.CatchUp(new ProjectionHost<ComponentRow>(setup.Store, rebuilt, new ProjectionOptions { Batch = 2 }));

        var original = await setup.ReadModels.Store<ComponentRow>().All(Query(TenantA) with { Sort = "name" });
        (await rebuilt.All(Query(TenantA) with { Sort = "name" })).ShouldBe(original);
        (await rebuilt.All(Query(TenantB))).ShouldBe(await setup.ReadModels.Store<ComponentRow>().All(Query(TenantB)));
        original.Select(r => (r.Name, r.SystemName)).ShouldBe([("api", "Online shop"), ("early", "Customers"), ("late", "Online shop")]);
    }

    [Fact]
    public async Task A_chain_reaches_the_links_and_erasure_clears_the_copies()
    {
        var setup = await postgres.Create();
        var shop = SoftwareSystem.Create("Webshop");
        var crm = SoftwareSystem.Create("CRM");
        var shopApi = Component.Add("shop-api", shop.Id.Value);
        var crmApi = Component.Add("crm-api", crm.Id.Value);
        var link = Link.Connect(shopApi.Id.Value, crmApi.Id.Value);
        await setup.Commit(shop, TenantA);
        await setup.Commit(crm, TenantA);
        await setup.Commit(shopApi, TenantA);
        await setup.Commit(crmApi, TenantA);
        await setup.Commit(link, TenantA);
        var hosts = new ProjectionHost[] { setup.Host<SystemRow>(), setup.Host<ComponentRow>(), setup.Host<LinkRow>() };
        await CatchUp(setup, hosts);
        var links = setup.ReadModels.Store<LinkRow>();
        var key = new RowKey(TenantA.Value, link.Id.Value);

        crm.Rename("Customers").IsSuccess.ShouldBeTrue();
        await setup.Commit(crm, TenantA);
        await CatchUp(setup, hosts);
        (await links.Find(key, Ct)).ShouldNotBeNull().Row.ShouldBe(new LinkRow(link.Id.Value, shopApi.Id.Value, crmApi.Id.Value) { FromSystem = "Webshop", ToSystem = "Customers" });

        (await setup.ReadModels.Store<ComponentRow>().ClearCopies([new RowKey(TenantA.Value, crm.Id.Value)], Ct)).ShouldBe(1);
        (await setup.ReadModels.Store<ComponentRow>().Find(new RowKey(TenantA.Value, crmApi.Id.Value), Ct)).ShouldNotBeNull().Row.SystemName.ShouldBe("");
        (await links.ClearCopies([new RowKey(TenantA.Value, crmApi.Id.Value)], Ct)).ShouldBe(1);
        (await links.Find(key, Ct)).ShouldNotBeNull().Row.ToSystem.ShouldBe("");
        (await links.Find(key, Ct)).ShouldNotBeNull().Row.FromSystem.ShouldBe("Webshop");
    }
}
