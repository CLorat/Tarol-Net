using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

// Tarol Atlas D-21: a space shows the highest protection need of the processes that need it ([Max], [Min], queries.md §26).
// The needs copy the process's ratings ([From]); the spaces roll them up. Types of their own: the rollup registry is per row type.

/// <summary>Declared lowest first; alphabetically HighSecurity would come first, so a test that sorts by name fails.</summary>
public enum Clearance
{
    Public,
    Internal,
    Restricted,
    HighSecurity,
}

public enum DemandState
{
    Active,
    Retired,
}

/// <summary>A process that rates its own protection need and recovery time, and may be taken out of scope.</summary>
public partial class Duty : AggregateRoot<Duty>
{
    public static Duty Create(string name, Clearance clearance, int recoveryHours, decimal cost, bool inScope = true)
    {
        var duty = new Duty(Id<Duty>.New(Now));
        duty.Raise(new Created(name, clearance, recoveryHours, cost, inScope));
        return duty;
    }

    public Result Rate(Clearance clearance, int recoveryHours) => Raise(new Rated(clearance, recoveryHours));

    public Result Scope(bool inScope) => Raise(new Scoped(inScope));

    public sealed record Created(string Name, Clearance Clearance, int RecoveryHours, decimal Cost, bool InScope) : Event;

    public sealed record Rated(Clearance Clearance, int RecoveryHours) : Event;

    public sealed record Scoped(bool InScope) : Event;

#pragma warning disable CA1822 // the duty decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(Rated e) { }

    private void On(Scoped e) { }
#pragma warning restore CA1822
}

/// <summary>A room or site whose protection is the highest of the processes that need it.</summary>
public partial class Room : AggregateRoot<Room>
{
    public static Room Create(string name)
    {
        var room = new Room(Id<Room>.New(Now));
        room.Raise(new Created(name));
        return room;
    }

    public sealed record Created(string Name) : Event;

#pragma warning disable CA1822 // the room decides nothing; its event still needs its On handler
    private void On(Created e) { }
#pragma warning restore CA1822
}

/// <summary>A process needs a room: it moves, it is retired.</summary>
public partial class Demand : AggregateRoot<Demand>
{
    public static Demand Create(Guid duty, Guid room, string code, DateOnly review, DateTimeOffset since)
    {
        var demand = new Demand(Id<Demand>.New(Now));
        demand.Raise(new Created(duty, room, code, review, since));
        return demand;
    }

    public Result Move(Guid room) => Raise(new Moved(room));

    public Result Retire() => Raise(new Retired());

    public sealed record Created(Guid Duty, Guid Room, string Code, DateOnly Review, DateTimeOffset Since) : Event;

    public sealed record Moved(Guid Room) : Event;

    public sealed record Retired : Event;

#pragma warning disable CA1822 // the demand decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(Moved e) { }

    private void On(Retired e) { }
#pragma warning restore CA1822
}

[Projection("duties")]
public sealed partial record DutyRow(Guid Id, string Name, Clearance Clearance, int RecoveryHours, decimal Cost, bool InScope)
{
    public static DutyRow When(Duty.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.Clearance, e.RecoveryHours, e.Cost, e.InScope);

    public DutyRow When(Duty.Rated e) => this with { Clearance = e.Clearance, RecoveryHours = e.RecoveryHours };

    public DutyRow When(Duty.Scoped e) => this with { InScope = e.InScope };
}

/// <summary>The needs list: the process's ratings copied, the filter reading a copy (the process's scope).</summary>
[Projection("demands")]
public sealed partial record DemandRow(Guid Id, Guid Duty, Guid Room, string Code, DateOnly Review, DateTimeOffset Since, DemandState State)
{
    [From<DutyRow>(nameof(Duty), nameof(DutyRow.Clearance))]
    public Clearance DutyClearance { get; init; }

    [From<DutyRow>(nameof(Duty), nameof(DutyRow.RecoveryHours))]
    public int DutyRecovery { get; init; }

    [From<DutyRow>(nameof(Duty), nameof(DutyRow.Cost))]
    public decimal DutyCost { get; init; }

    [From<DutyRow>(nameof(Duty), nameof(DutyRow.InScope))]
    public bool DutyInScope { get; init; }

    /// <summary>Active and its process in scope: a filter over a copied column.</summary>
    public bool Counts => State == DemandState.Active && DutyInScope;

    /// <summary>Active, whatever the process: a filter over the row's own column.</summary>
    public bool IsOpen => State == DemandState.Active;

    public static DemandRow When(Demand.Created e, RecordedEvent r) => new(r.StreamId, e.Duty, e.Room, e.Code, e.Review, e.Since, DemandState.Active);

    public DemandRow When(Demand.Moved e) => this with { Room = e.Room };

    public DemandRow When(Demand.Retired e) => this with { State = DemandState.Retired };
}

/// <summary>Rooms: the highest and lowest rating of their counting needs, and one max or min of every other orderable type.</summary>
[Projection("rooms")]
public sealed partial record RoomRow(Guid Id, [Sort] string Name)
{
    [Max<DemandRow>(nameof(DemandRow.Room), nameof(DemandRow.DutyClearance), Where = nameof(DemandRow.Counts))]
    public Clearance? Clearance { get; init; }

    [Min<DemandRow>(nameof(DemandRow.Room), nameof(DemandRow.DutyClearance), Where = nameof(DemandRow.Counts))]
    public Clearance? LowestClearance { get; init; }

    [Min<DemandRow>(nameof(DemandRow.Room), nameof(DemandRow.DutyRecovery), Where = nameof(DemandRow.Counts))]
    public int? Recovery { get; init; }

    [Max<DemandRow>(nameof(DemandRow.Room), nameof(DemandRow.DutyCost))]
    public decimal? Cost { get; init; }

    [Min<DemandRow>(nameof(DemandRow.Room), nameof(DemandRow.Review), Where = nameof(DemandRow.IsOpen))]
    public DateOnly? NextReview { get; init; }

    [Max<DemandRow>(nameof(DemandRow.Room), nameof(DemandRow.Since), Where = nameof(DemandRow.IsOpen))]
    public DateTimeOffset? Latest { get; init; }

    [Max<DemandRow>(nameof(DemandRow.Room), nameof(DemandRow.Code), Where = nameof(DemandRow.IsOpen))]
    public string? LastCode { get; init; }

    public static RoomRow When(Room.Created e, RecordedEvent r) => new(r.StreamId, e.Name);
}
