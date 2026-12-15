using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

// Tarol Atlas upstream suggestion 45: a space earns the highest level of the spaces inside it (Space.parent, recursively), a
// max or min taken within a hierarchy of the row's own projection (Within, queries.md §27). Types of their own: the rollup
// registry is per row type.

/// <summary>A space inside another one (or none); it moves and is retired.</summary>
public partial class Zone : AggregateRoot<Zone>
{
    public static Zone Create(string name, Guid? parent = null)
    {
        var zone = new Zone(Id<Zone>.New(Now));
        zone.Raise(new Created(name, parent));
        return zone;
    }

    public Result Move(Guid? parent) => Raise(new Moved(parent));

    public Result Retire() => Raise(new Retired());

    public sealed record Created(string Name, Guid? Parent) : Event;

    public sealed record Moved(Guid? Parent) : Event;

    public sealed record Retired : Event;

#pragma warning disable CA1822 // the zone decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(Moved e) { }

    private void On(Retired e) { }
#pragma warning restore CA1822
}

/// <summary>A need of a zone: a level, a review date, and zones it is shared with; it is re-rated, moved and closed.</summary>
public partial class Ward : AggregateRoot<Ward>
{
    public static Ward Create(Guid zone, Clearance level, DateOnly due, params Guid[] shared)
    {
        var ward = new Ward(Id<Ward>.New(Now));
        ward.Raise(new Created(zone, level, due, shared));
        return ward;
    }

    public Result Rate(Clearance level) => Raise(new Rated(level));

    public Result Move(Guid zone) => Raise(new Moved(zone));

    public Result Close() => Raise(new Closed());

    public sealed record Created(Guid Zone, Clearance Level, DateOnly Due, Guid[] Shared) : Event;

    public sealed record Rated(Clearance Level) : Event;

    public sealed record Moved(Guid Zone) : Event;

    public sealed record Closed : Event;

#pragma warning disable CA1822 // the ward decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(Rated e) { }

    private void On(Moved e) { }

    private void On(Closed e) { }
#pragma warning restore CA1822
}

[Projection("wards")]
public sealed partial record WardRow(Guid Id, Guid Zone, Clearance Level, DateOnly Due, IReadOnlyList<Guid> Shared, bool IsOpen)
{
    public static WardRow When(Ward.Created e, RecordedEvent r) => new(r.StreamId, e.Zone, e.Level, e.Due, e.Shared, true);

    public WardRow When(Ward.Rated e) => this with { Level = e.Level };

    public WardRow When(Ward.Moved e) => this with { Zone = e.Zone };

    public WardRow When(Ward.Closed e) => this with { IsOpen = false };
}

/// <summary>
/// Zones: the highest level of their own open needs and of the active zones inside them (<c>Level</c>), of their own only
/// (<c>Own</c>), the earliest review below them whatever their state (<c>NextDue</c>), and the highest level shared with them
/// below (a list reference, <c>Shared</c>).
/// </summary>
[Projection("zones")]
public sealed partial record ZoneRow(Guid Id, [Sort] string Name, Guid? Parent, bool IsActive)
{
    [Max<WardRow>(nameof(WardRow.Zone), nameof(WardRow.Level), Where = nameof(WardRow.IsOpen), Within = nameof(Parent), WithinWhere = nameof(IsActive))]
    public Clearance? Level { get; init; }

    [Max<WardRow>(nameof(WardRow.Zone), nameof(WardRow.Level), Where = nameof(WardRow.IsOpen))]
    public Clearance? Own { get; init; }

    [Min<WardRow>(nameof(WardRow.Zone), nameof(WardRow.Due), Within = nameof(Parent))]
    public DateOnly? NextDue { get; init; }

    [Max<WardRow>(nameof(WardRow.Shared), nameof(WardRow.Level), Within = nameof(Parent), WithinWhere = nameof(IsActive))]
    public Clearance? Shared { get; init; }

    public static ZoneRow When(Zone.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.Parent, true);

    public ZoneRow When(Zone.Moved e) => this with { Parent = e.Parent };

    public ZoneRow When(Zone.Retired e) => this with { IsActive = false };
}
