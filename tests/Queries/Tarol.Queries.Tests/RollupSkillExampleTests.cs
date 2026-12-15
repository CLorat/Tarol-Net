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

[StreamType("rollup_skill_process")]
public partial class Process : AggregateRoot<Process>
{
    public static Process Create(string name, ProtectionLevel protection)
    {
        var process = new Process(Id<Process>.New(Now));
        process.Raise(new Created(name, protection));
        return process;
    }

    public Result Rate(ProtectionLevel protection) => Raise(new Rated(protection));

    public sealed record Created(string Name, ProtectionLevel Protection) : Event;

    public sealed record Rated(ProtectionLevel Protection) : Event;

#pragma warning disable CA1822 // decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(Rated e) { }
#pragma warning restore CA1822
}

[StreamType("rollup_skill_space")]
public partial class Space : AggregateRoot<Space>
{
    public static Space Create(string name, Guid? parent = null)
    {
        var space = new Space(Id<Space>.New(Now));
        space.Raise(new Created(name, parent));
        return space;
    }

    public sealed record Created(string Name, Guid? Parent) : Event;

#pragma warning disable CA1822 // decides nothing; its event still needs its On handler
    private void On(Created e) { }
#pragma warning restore CA1822
}

[StreamType("rollup_skill_need")]
public partial class Need : AggregateRoot<Need>
{
    public static Need Create(Guid process, Guid space)
    {
        var need = new Need(Id<Need>.New(Now));
        need.Raise(new Created(process, space));
        return need;
    }

    public Result Retire() => Raise(new Retired());

    public sealed record Created(Guid Process, Guid Space) : Event;

    public sealed record Retired : Event;

#pragma warning disable CA1822 // decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(Retired e) { }
#pragma warning restore CA1822
}

[Projection("processes")]
public sealed partial record ProcessRow(Guid Id, string Name, ProtectionLevel Protection)
{
    public static ProcessRow When(Process.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.Protection);
    public ProcessRow When(Process.Rated e) => this with { Protection = e.Protection };
}

// the skill's max example verbatim

public enum ProtectionLevel { Public, Internal, Restricted, HighSecurity }    // lowest first

[Projection("needs")]
public sealed partial record NeedRow(Guid Id, Guid Process, Guid Space, bool IsActive)
{
    [From<ProcessRow>(nameof(Process), nameof(ProcessRow.Protection))]
    public ProtectionLevel ProcessProtection { get; init; }

    public static NeedRow When(Need.Created e, RecordedEvent r) => new(r.StreamId, e.Process, e.Space, true);
    public NeedRow When(Need.Retired e) => this with { IsActive = false };
}

[Projection("spaces")]
public sealed partial record SpaceRow(Guid Id, [Sort] string Name, Guid? Parent)
{
    [Max<NeedRow>(nameof(NeedRow.Space), nameof(NeedRow.ProcessProtection), Where = nameof(NeedRow.IsActive))]
    public ProtectionLevel? Protection { get; init; }                         // null: no active need

    [Max<NeedRow>(nameof(NeedRow.Space), nameof(NeedRow.ProcessProtection), Where = nameof(NeedRow.IsActive), Within = nameof(Parent))]
    public ProtectionLevel? Earned { get; init; }                             // and the spaces inside it, to any depth

    public static SpaceRow When(Space.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.Parent);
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

    [Fact]
    public async Task The_skill_max_example_runs()
    {
        var (payroll, intranet) = (Process.Create("payroll", ProtectionLevel.Restricted), Process.Create("intranet", ProtectionLevel.Internal));
        var building = Space.Create("building");
        var (lab, empty) = (Space.Create("lab", building.Id.Value), Space.Create("empty"));
        var need = Need.Create(payroll.Id.Value, lab.Id.Value);
        var spaces = ProjectionTest<SpaceRow>.Create().Given(payroll, A).Given(intranet, A).Given(building, A).Given(lab, A).Given(empty, A)
            .Given(need, A).Given(Need.Create(intranet.Id.Value, lab.Id.Value), A);
        await spaces.CatchUp();
        spaces.Row(lab.Id.Value, A).ShouldNotBeNull().Protection.ShouldBe(ProtectionLevel.Restricted);
        spaces.Row(empty.Id.Value, A).ShouldNotBeNull().Protection.ShouldBeNull();
        spaces.Row(building.Id.Value, A).ShouldNotBeNull().ShouldSatisfyAllConditions(b => b.Protection.ShouldBeNull(), b => b.Earned.ShouldBe(ProtectionLevel.Restricted));

        payroll.Rate(ProtectionLevel.HighSecurity).IsSuccess.ShouldBeTrue();
        spaces.Given(payroll, A);
        await spaces.CatchUp();
        (await spaces.Search(new ListQuery(TenantA.Value) { Filters = [new ColumnFilter("protection", ProtectionLevel.HighSecurity)] })).GetValueOrThrow()
            .Items.Select(r => r.Name).ShouldBe(["lab"]);

        need.Retire().IsSuccess.ShouldBeTrue();
        spaces.Given(need, A);
        await spaces.CatchUp();
        (await spaces.Search(new ListQuery(TenantA.Value) { Ranges = [new RangeFilter("protection", RangeBound.AtLeast, ProtectionLevel.Restricted)] }))
            .GetValueOrThrow().Items.ShouldBeEmpty();
        spaces.Row(lab.Id.Value, A).ShouldNotBeNull().Protection.ShouldBe(ProtectionLevel.Internal);
    }
}
