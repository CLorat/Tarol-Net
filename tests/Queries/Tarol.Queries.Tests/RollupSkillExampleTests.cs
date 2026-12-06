using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests.RollupSkill;

// skills/tarol-queries-rollups/SKILL.md: the example's rows verbatim, with the aggregates and the link row it assumes

[StreamType("rollup_skill_system")] // CopyTests has a SoftwareSystem too: one stream type per compilation (TPRM028)
public partial class SoftwareSystem : AggregateRoot<SoftwareSystem>
{
    public static SoftwareSystem Create(string name, params Guid[] supportedBy)
    {
        var system = new SoftwareSystem(Id<SoftwareSystem>.New(Now));
        system.Raise(new Created(name, supportedBy));
        return system;
    }

    public sealed record Created(string Name, Guid[] SupportedBy) : Event;

#pragma warning disable CA1822 // decides nothing; its event still needs its On handler
    private void On(Created e) { }
#pragma warning restore CA1822
}

[StreamType("rollup_skill_component")]
public partial class Component : AggregateRoot<Component>
{
    public static Component Add(string name, Guid system, params string[] frameworks)
    {
        var component = new Component(Id<Component>.New(Now));
        component.Raise(new Added(name, system, frameworks));
        return component;
    }

    public Result Decommission() => Raise(new Decommissioned());

    public sealed record Added(string Name, Guid System, string[] Frameworks) : Event;

    public sealed record Decommissioned : Event;

#pragma warning disable CA1822 // decides nothing; its events still need their On handlers
    private void On(Added e) { }

    private void On(Decommissioned e) { }
#pragma warning restore CA1822
}

[StreamType("rollup_skill_link")]
public partial class Link : AggregateRoot<Link>
{
    public static Link Connect(Guid source, Guid target)
    {
        var link = new Link(Id<Link>.New(Now));
        link.Raise(new Connected(source, target));
        return link;
    }

    public sealed record Connected(Guid Source, Guid Target) : Event;

#pragma warning disable CA1822 // decides nothing; its event still needs its On handler
    private void On(Connected e) { }
#pragma warning restore CA1822
}

[StreamType("rollup_skill_vendor")]
public partial class Vendor : AggregateRoot<Vendor>
{
    public static Vendor Create(string name)
    {
        var vendor = new Vendor(Id<Vendor>.New(Now));
        vendor.Raise(new Created(name));
        return vendor;
    }

    public sealed record Created(string Name) : Event;

#pragma warning disable CA1822 // decides nothing; its event still needs its On handler
    private void On(Created e) { }
#pragma warning restore CA1822
}

[Projection("systems", Version = 2)]
public sealed partial record SystemRow(Guid Id, [Sort] string Name, IReadOnlyList<Guid> SupportedBy)
{
    [Count<ComponentRow>(nameof(ComponentRow.System), Where = nameof(ComponentRow.IsActive))]
    [Sort] public int Components { get; init; }

    [Collect<ComponentRow>(nameof(ComponentRow.System), nameof(ComponentRow.Frameworks), Where = nameof(ComponentRow.IsActive))]
    public IReadOnlyList<string> Frameworks { get; init; } = [];

    public static SystemRow When(SoftwareSystem.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.SupportedBy);
}

[Projection("components")]
public sealed partial record ComponentRow(Guid Id, string Name, Guid System, string[] Frameworks, bool IsActive)
{
    [Collect<LinkRow>(nameof(LinkRow.Target), nameof(LinkRow.Source))]       // the components that need this one
    public IReadOnlyList<Guid> NeededBy { get; init; } = [];

    public static ComponentRow When(Component.Added e, RecordedEvent r) => new(r.StreamId, e.Name, e.System, e.Frameworks, true);
    public ComponentRow When(Component.Decommissioned e) => this with { IsActive = false };
}

[Projection("vendors")]
public sealed partial record VendorRow(Guid Id, string Name)
{
    [Count<SystemRow>(nameof(SystemRow.SupportedBy))]                          // a list-of-ids reference
    [Sort] public int Supports { get; init; }

    public static VendorRow When(Vendor.Created e, RecordedEvent r) => new(r.StreamId, e.Name);
}

[Projection("links")]
public sealed partial record LinkRow(Guid Id, Guid Source, Guid Target)
{
    public static LinkRow When(Link.Connected e, RecordedEvent r) => new(r.StreamId, e.Source, e.Target);
}

public sealed class RollupSkillExampleTests
{
    [Fact]
    public async Task The_skill_example_runs()
    {
        var acme = Vendor.Create("Acme");
        var shop = SoftwareSystem.Create("Webshop", acme.Id.Value);
        var crm = SoftwareSystem.Create("CRM", acme.Id.Value);
        var api = Component.Add("api", shop.Id.Value, "dotnet 8");
        var ui = Component.Add("ui", shop.Id.Value, "svelte 5");
        var old = Component.Add("old", shop.Id.Value, "php 5");
        old.Decommission().IsSuccess.ShouldBeTrue();

        var systems = ProjectionTest<SystemRow>.Create().Given(shop, A).Given(crm, A).Given(api, A).Given(ui, A).Given(old, A);
        await systems.CatchUp();
        var query = new ListQuery(TenantA.Value) { Sort = "components", Descending = true, Ranges = [new RangeFilter("components", RangeBound.AtLeast, 1)] };
        var page = (await systems.Search(query)).GetValueOrThrow();

        page.Items.Select(r => (r.Name, r.Components, string.Join(", ", r.Frameworks))).ShouldBe([("Webshop", 2, "dotnet 8, svelte 5")]);

        // a test commits what it is given: the other tests get aggregates of their own
        var initech = Vendor.Create("Initech");
        var vendors = ProjectionTest<VendorRow>.Create().Given(initech, A)
            .Given(SoftwareSystem.Create("ERP", initech.Id.Value), A).Given(SoftwareSystem.Create("HR", initech.Id.Value, initech.Id.Value), A);
        await vendors.CatchUp();
        vendors.Row(initech.Id.Value, A).ShouldNotBeNull().Supports.ShouldBe(2);

        var (db, app) = (Component.Add("db", shop.Id.Value), Component.Add("app", shop.Id.Value));
        var components = ProjectionTest<ComponentRow>.Create().Given(db, A).Given(app, A).Given(Link.Connect(app.Id.Value, db.Id.Value), A);
        await components.CatchUp();
        components.Row(db.Id.Value, A).ShouldNotBeNull().NeededBy.ShouldBe([app.Id.Value]);
    }
}
