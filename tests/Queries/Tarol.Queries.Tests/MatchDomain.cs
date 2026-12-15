using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Queries.Tests.Match;

// Tarol Atlas upstream suggestion 55 (queries.md §29), shared by the in-memory tests and, linked, the PostgreSQL ones. Types of
// their own: the rollup registry is per row type.
//
// (a) A rollup matched by the row's own columns: an errand (a process) runs at sites; it needs a kind of cell (a space type) at a
// level. Every cell of that kind at one of the errand's sites earns the level, and so do the cells it lies inside. The need's
// row collects its errand's sites through the errand's own id (a rollup through Reference = "Id", On = Errand), so a change of
// the errand's sites reaches the cells through a rollup over a rollup.
//
// (b) A rollup over a rollup: a unit (a technical system) earns the levels of its needs and of its parts; an applet of a unit
// runs on machines (hosts); a unit collects the machines its applets run on, and a machine earns the level of the units on it,
// and of the machines running on it.

/// <summary>A level, rising in declaration order.</summary>
public enum Tier
{
    Low,
    Mid,
    High,
    Top,
}

/// <summary>The clock of the match domain.</summary>
public static class MatchClock
{
    /// <summary>A fixed time.</summary>
    public static readonly DateTimeOffset Now = new(2027, 1, 4, 9, 0, 0, TimeSpan.Zero);
}

/// <summary>A space of a kind at a site, perhaps inside another one; it changes kind, site and parent, and is retired.</summary>
public partial class Cell : AggregateRoot<Cell>
{
    public static Cell Create(string name, Guid kind, Guid site, Guid? parent = null)
    {
        var cell = new Cell(Id<Cell>.New(MatchClock.Now));
        cell.Raise(new Created(name, kind, site, parent));
        return cell;
    }

    public Result Retype(Guid kind) => Raise(new Retyped(kind));

    public Result Relocate(Guid site) => Raise(new Relocated(site));

    public Result Move(Guid? parent) => Raise(new Moved(parent));

    public Result Retire() => Raise(new Retired());

    public sealed record Created(string Name, Guid Kind, Guid Site, Guid? Parent) : Event;

    public sealed record Retyped(Guid Kind) : Event;

    public sealed record Relocated(Guid Site) : Event;

    public sealed record Moved(Guid? Parent) : Event;

    public sealed record Retired : Event;

#pragma warning disable CA1822 // the aggregates of this domain decide nothing; their events still need their On handlers
    private void On(Created e) { }

    private void On(Retyped e) { }

    private void On(Relocated e) { }

    private void On(Moved e) { }

    private void On(Retired e) { }
#pragma warning restore CA1822
}

/// <summary>A process at some sites; its sites change and it stops.</summary>
public partial class Errand : AggregateRoot<Errand>
{
    public static Errand Create(params Guid[] sites)
    {
        var errand = new Errand(Id<Errand>.New(MatchClock.Now));
        errand.Raise(new Created(sites));
        return errand;
    }

    public Result Place(params Guid[] sites) => Raise(new Placed(sites));

    public Result Stop() => Raise(new Stopped());

    public sealed record Created(Guid[] Sites) : Event;

    public sealed record Placed(Guid[] Sites) : Event;

    public sealed record Stopped : Event;

#pragma warning disable CA1822
    private void On(Created e) { }

    private void On(Placed e) { }

    private void On(Stopped e) { }
#pragma warning restore CA1822
}

/// <summary>An errand needs a kind of cell at a tier; it is re-rated, moved to another kind and dropped.</summary>
public partial class CellNeed : AggregateRoot<CellNeed>
{
    public static CellNeed Create(Guid errand, Guid kind, Tier tier)
    {
        var need = new CellNeed(Id<CellNeed>.New(MatchClock.Now));
        need.Raise(new Created(errand, kind, tier));
        return need;
    }

    public Result Rate(Tier tier) => Raise(new Rated(tier));

    public Result Retype(Guid kind) => Raise(new Retyped(kind));

    public Result Drop() => Raise(new Dropped());

    public sealed record Created(Guid Errand, Guid Kind, Tier Tier) : Event;

    public sealed record Rated(Tier Tier) : Event;

    public sealed record Retyped(Guid Kind) : Event;

    public sealed record Dropped : Event;

#pragma warning disable CA1822
    private void On(Created e) { }

    private void On(Rated e) { }

    private void On(Retyped e) { }

    private void On(Dropped e) { }
#pragma warning restore CA1822
}

[Projection("errands")]
public sealed partial record ErrandRow(Guid Id, Guid[] Sites, bool IsActive)
{
    public static ErrandRow When(Errand.Created e, RecordedEvent r) => new(r.StreamId, e.Sites, true);

    public ErrandRow When(Errand.Placed e) => this with { Sites = e.Sites };

    public ErrandRow When(Errand.Stopped e) => this with { IsActive = false };
}

/// <summary>A need of a kind of cell, with its errand's sites while the errand is active: collected through the errand's own id.</summary>
[Projection("cell-needs")]
public sealed partial record CellNeedRow(Guid Id, Guid Errand, Guid Kind, Tier Tier, bool IsOpen)
{
    [Collect<ErrandRow>("Id", nameof(ErrandRow.Sites), Where = nameof(ErrandRow.IsActive), On = nameof(Errand))]
    public Guid[] Sites { get; init; } = [];

    public static CellNeedRow When(CellNeed.Created e, RecordedEvent r) => new(r.StreamId, e.Errand, e.Kind, e.Tier, true);

    public CellNeedRow When(CellNeed.Rated e) => this with { Tier = e.Tier };

    public CellNeedRow When(CellNeed.Retyped e) => this with { Kind = e.Kind };

    public CellNeedRow When(CellNeed.Dropped e) => this with { IsOpen = false };
}

/// <summary>
/// Cells: the highest tier their kind is needed at by an active errand at their site, and of the active cells inside them
/// (<c>Earned</c>); of their own only (<c>Own</c>); and how many open needs name their kind anywhere (<c>Needs</c>).
/// </summary>
[Projection("cells")]
public sealed partial record CellRow(Guid Id, [Sort] string Name, Guid Kind, Guid Site, Guid? Parent, bool IsActive)
{
    [Max<CellNeedRow>(nameof(CellNeedRow.Kind), nameof(CellNeedRow.Tier), Where = nameof(CellNeedRow.IsOpen), On = nameof(Kind),
        AndReference = nameof(CellNeedRow.Sites), AndOn = nameof(Site), Within = nameof(Parent), WithinWhere = nameof(IsActive))]
    public Tier? Earned { get; init; }

    [Max<CellNeedRow>(nameof(CellNeedRow.Kind), nameof(CellNeedRow.Tier), Where = nameof(CellNeedRow.IsOpen), On = nameof(Kind),
        AndReference = nameof(CellNeedRow.Sites), AndOn = nameof(Site))]
    public Tier? Own { get; init; }

    [Count<CellNeedRow>(nameof(CellNeedRow.Kind), Where = nameof(CellNeedRow.IsOpen), On = nameof(Kind))]
    public int Needs { get; init; }

    /// <summary>The higher of two rollups, a computed column: written from the row after its rollups are applied (§29).</summary>
    public Tier? Highest => Earned is null || (Own is { } own && own > Earned) ? Own : Earned;

    public static CellRow When(Cell.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.Kind, e.Site, e.Parent, true);

    public CellRow When(Cell.Retyped e) => this with { Kind = e.Kind };

    public CellRow When(Cell.Relocated e) => this with { Site = e.Site };

    public CellRow When(Cell.Moved e) => this with { Parent = e.Parent };

    public CellRow When(Cell.Retired e) => this with { IsActive = false };
}

/// <summary>A technical system, perhaps a part of another one; it moves and is retired.</summary>
public partial class Unit : AggregateRoot<Unit>
{
    public static Unit Create(string name, Guid? parent = null)
    {
        var unit = new Unit(Id<Unit>.New(MatchClock.Now));
        unit.Raise(new Created(name, parent));
        return unit;
    }

    public Result Move(Guid? parent) => Raise(new Moved(parent));

    public Result Retire() => Raise(new Retired());

    public sealed record Created(string Name, Guid? Parent) : Event;

    public sealed record Moved(Guid? Parent) : Event;

    public sealed record Retired : Event;

#pragma warning disable CA1822
    private void On(Created e) { }

    private void On(Moved e) { }

    private void On(Retired e) { }
#pragma warning restore CA1822
}

/// <summary>A need of a unit at a tier; it is re-rated and dropped.</summary>
public partial class UnitNeed : AggregateRoot<UnitNeed>
{
    public static UnitNeed Create(Guid unit, Tier tier)
    {
        var need = new UnitNeed(Id<UnitNeed>.New(MatchClock.Now));
        need.Raise(new Created(unit, tier));
        return need;
    }

    public Result Rate(Tier tier) => Raise(new Rated(tier));

    public Result Drop() => Raise(new Dropped());

    public sealed record Created(Guid Unit, Tier Tier) : Event;

    public sealed record Rated(Tier Tier) : Event;

    public sealed record Dropped : Event;

#pragma warning disable CA1822
    private void On(Created e) { }

    private void On(Rated e) { }

    private void On(Dropped e) { }
#pragma warning restore CA1822
}

/// <summary>An application of a unit, running on machines; it moves to other machines and is retired.</summary>
public partial class Applet : AggregateRoot<Applet>
{
    public static Applet Create(Guid unit, params Guid[] machines)
    {
        var applet = new Applet(Id<Applet>.New(MatchClock.Now));
        applet.Raise(new Created(unit, machines));
        return applet;
    }

    public Result Host(params Guid[] machines) => Raise(new Hosted(machines));

    public Result Retire() => Raise(new Retired());

    public sealed record Created(Guid Unit, Guid[] Machines) : Event;

    public sealed record Hosted(Guid[] Machines) : Event;

    public sealed record Retired : Event;

#pragma warning disable CA1822
    private void On(Created e) { }

    private void On(Hosted e) { }

    private void On(Retired e) { }
#pragma warning restore CA1822
}

/// <summary>A host, perhaps running on another one; it moves and is retired.</summary>
public partial class Machine : AggregateRoot<Machine>
{
    public static Machine Create(string name, Guid? runsOn = null)
    {
        var machine = new Machine(Id<Machine>.New(MatchClock.Now));
        machine.Raise(new Created(name, runsOn));
        return machine;
    }

    public Result Move(Guid? runsOn) => Raise(new Moved(runsOn));

    public Result Retire() => Raise(new Retired());

    public sealed record Created(string Name, Guid? RunsOn) : Event;

    public sealed record Moved(Guid? RunsOn) : Event;

    public sealed record Retired : Event;

#pragma warning disable CA1822
    private void On(Created e) { }

    private void On(Moved e) { }

    private void On(Retired e) { }
#pragma warning restore CA1822
}

[Projection("unit-needs")]
public sealed partial record UnitNeedRow(Guid Id, Guid Unit, Tier Tier, bool IsOpen)
{
    public static UnitNeedRow When(UnitNeed.Created e, RecordedEvent r) => new(r.StreamId, e.Unit, e.Tier, true);

    public UnitNeedRow When(UnitNeed.Rated e) => this with { Tier = e.Tier };

    public UnitNeedRow When(UnitNeed.Dropped e) => this with { IsOpen = false };
}

[Projection("applets")]
public sealed partial record AppletRow(Guid Id, Guid Unit, Guid[] Machines, bool InUse)
{
    public static AppletRow When(Applet.Created e, RecordedEvent r) => new(r.StreamId, e.Unit, e.Machines, true);

    public AppletRow When(Applet.Hosted e) => this with { Machines = e.Machines };

    public AppletRow When(Applet.Retired e) => this with { InUse = false };
}

/// <summary>Units: the highest tier of their open needs and of their parts in use (<c>Tier</c>), and the machines their applets in use run on.</summary>
[Projection("units")]
public sealed partial record UnitRow(Guid Id, [Sort] string Name, Guid? Parent, bool InUse)
{
    [Max<UnitNeedRow>(nameof(UnitNeedRow.Unit), nameof(UnitNeedRow.Tier), Where = nameof(UnitNeedRow.IsOpen), Within = nameof(Parent), WithinWhere = nameof(InUse))]
    public Tier? Tier { get; init; }

    [Collect<AppletRow>(nameof(AppletRow.Unit), nameof(AppletRow.Machines), Where = nameof(AppletRow.InUse))]
    public Guid[] Machines { get; init; } = [];

    public static UnitRow When(Unit.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.Parent, true);

    public UnitRow When(Unit.Moved e) => this with { Parent = e.Parent };

    public UnitRow When(Unit.Retired e) => this with { InUse = false };
}

/// <summary>Machines: the highest tier of the units in use on them and on the machines in use running on them (a rollup over two rollups).</summary>
[Projection("machines")]
public sealed partial record MachineRow(Guid Id, [Sort] string Name, Guid? RunsOn, bool InUse)
{
    [Max<UnitRow>(nameof(UnitRow.Machines), nameof(UnitRow.Tier), Where = nameof(UnitRow.InUse), Within = nameof(RunsOn), WithinWhere = nameof(InUse))]
    public Tier? Tier { get; init; }

    public static MachineRow When(Machine.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.RunsOn, true);

    public MachineRow When(Machine.Moved e) => this with { RunsOn = e.RunsOn };

    public MachineRow When(Machine.Retired e) => this with { InUse = false };
}

/// <summary>Two projections whose rollups read each other's rollups: refused when registered.</summary>
[Projection("loop-a")]
public sealed partial record LoopARow(Guid Id, Guid Other)
{
    [Max<LoopBRow>(nameof(LoopBRow.Other), nameof(LoopBRow.Value))]
    public int? Value { get; init; }

    public static LoopARow When(Unit.Created e, RecordedEvent r) => new(r.StreamId, Guid.Empty);
}

/// <summary>See <see cref="LoopARow"/>.</summary>
[Projection("loop-b")]
public sealed partial record LoopBRow(Guid Id, Guid Other)
{
    [Max<LoopARow>(nameof(LoopARow.Other), nameof(LoopARow.Value))]
    public int? Value { get; init; }

    public static LoopBRow When(Unit.Created e, RecordedEvent r) => new(r.StreamId, Guid.Empty);
}
