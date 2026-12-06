using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

// Tarol Atlas 07: the catalogue's lists with rollups (queries.md §23). Types of their own: the rollup registry is per row type.

public enum PartState
{
    Active,
    Decommissioned,
}

/// <summary>A vendor that supplies or supports systems.</summary>
public partial class Supplier : AggregateRoot<Supplier>
{
    public static Supplier Create(string name)
    {
        var supplier = new Supplier(Id<Supplier>.New(Now));
        supplier.Raise(new Created(name));
        return supplier;
    }

    public sealed record Created(string Name) : Event;

#pragma warning disable CA1822 // the supplier decides nothing; its event still needs its On handler
    private void On(Created e) { }
#pragma warning restore CA1822
}

/// <summary>A system supported by a list of vendors (a list-of-ids reference).</summary>
public partial class Platform : AggregateRoot<Platform>
{
    public static Platform Create(string name, params Guid[] supportedBy)
    {
        var platform = new Platform(Id<Platform>.New(Now));
        platform.Raise(new Created(name, supportedBy));
        return platform;
    }

    public Result Support(params Guid[] supportedBy) => Raise(new SupportChanged(supportedBy));

    public sealed record Created(string Name, Guid[] SupportedBy) : Event;

    public sealed record SupportChanged(Guid[] SupportedBy) : Event;

#pragma warning disable CA1822 // the platform decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(SupportChanged e) { }
#pragma warning restore CA1822
}

/// <summary>A component of a platform: it moves, and it is decommissioned.</summary>
public partial class Part : AggregateRoot<Part>
{
    public static Part Add(string name, Guid platform, params string[] frameworks)
    {
        var part = new Part(Id<Part>.New(Now));
        part.Raise(new Added(name, platform, frameworks));
        return part;
    }

    public Result Move(Guid platform) => Raise(new Moved(platform));

    public Result Decommission() => Raise(new Decommissioned());

    public sealed record Added(string Name, Guid Platform, string[] Frameworks) : Event;

    public sealed record Moved(Guid Platform) : Event;

    public sealed record Decommissioned : Event;

#pragma warning disable CA1822 // the part decides nothing; its events still need their On handlers
    private void On(Added e) { }

    private void On(Moved e) { }

    private void On(Decommissioned e) { }
#pragma warning restore CA1822
}

/// <summary>A link from a component that needs another one.</summary>
public partial class Wire : AggregateRoot<Wire>
{
    public static Wire Connect(Guid source, Guid target)
    {
        var wire = new Wire(Id<Wire>.New(Now));
        wire.Raise(new Connected(source, target));
        return wire;
    }

    public Result Retarget(Guid target) => Raise(new Retargeted(target));

    public Result Remove() => Raise(new Removed());

    public sealed record Connected(Guid Source, Guid Target) : Event;

    public sealed record Retargeted(Guid Target) : Event;

    public sealed record Removed : Event;

#pragma warning disable CA1822 // the wire decides nothing; its events still need their On handlers
    private void On(Connected e) { }

    private void On(Retargeted e) { }

    private void On(Removed e) { }
#pragma warning restore CA1822
}

/// <summary>Vendors: the systems that list them (a list-of-ids reference), counted and collected.</summary>
[Projection("suppliers")]
public sealed partial record SupplierRow(Guid Id, [Sort] string Name)
{
    [Count<PlatformRow>(nameof(PlatformRow.SupportedBy))]
    [Sort] public int Supports { get; init; }

    [Collect<PlatformRow>(nameof(PlatformRow.SupportedBy), nameof(PlatformRow.Id))]
    public IReadOnlyList<Guid> Platforms { get; init; } = [];

    public static SupplierRow When(Supplier.Created e, RecordedEvent r) => new(r.StreamId, e.Name);
}

/// <summary>Systems: their active components counted, the frameworks of those components collected (a union of arrays).</summary>
[Projection("platforms")]
public sealed partial record PlatformRow(Guid Id, [Sort] string Name, IReadOnlyList<Guid> SupportedBy)
{
    [Count<PartRow>(nameof(PartRow.Platform), Where = nameof(PartRow.IsActive))]
    [Sort] public int Parts { get; init; }

    [Collect<PartRow>(nameof(PartRow.Platform), nameof(PartRow.Frameworks), Where = nameof(PartRow.IsActive))]
    public IReadOnlyList<string> Frameworks { get; init; } = [];

    public static PlatformRow When(Platform.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.SupportedBy);

    public PlatformRow When(Platform.SupportChanged e) => this with { SupportedBy = e.SupportedBy };
}

/// <summary>Components: a copy of their system's name next to the links' rollups (the two directions together).</summary>
[Projection("parts")]
public sealed partial record PartRow(Guid Id, [Sort] string Name, Guid Platform, string[] Frameworks, PartState State)
{
    /// <summary>A column, so the store filters on it.</summary>
    public bool IsActive => State == PartState.Active;

    [From<PlatformRow>(nameof(Platform), nameof(PlatformRow.Name))]
    public string PlatformName { get; init; } = "";

    [Collect<WireRow>(nameof(WireRow.Target), nameof(WireRow.Source), Where = nameof(WireRow.IsActive))]
    public IReadOnlyList<Guid> NeededBy { get; init; } = [];

    [Collect<WireRow>(nameof(WireRow.Source), nameof(WireRow.Target), Where = nameof(WireRow.IsActive))]
    public Guid[] Needs { get; init; } = [];

    public static PartRow When(Part.Added e, RecordedEvent r) => new(r.StreamId, e.Name, e.Platform, e.Frameworks, PartState.Active);

    public PartRow When(Part.Moved e) => this with { Platform = e.Platform };

    public PartRow When(Part.Decommissioned e) => this with { State = PartState.Decommissioned };
}

[Projection("wires")]
public sealed partial record WireRow(Guid Id, Guid Source, Guid Target, bool IsActive)
{
    public static WireRow When(Wire.Connected e, RecordedEvent r) => new(r.StreamId, e.Source, e.Target, true);

    public WireRow When(Wire.Retargeted e) => this with { Target = e.Target };

    public WireRow When(Wire.Removed e) => this with { IsActive = false };
}
