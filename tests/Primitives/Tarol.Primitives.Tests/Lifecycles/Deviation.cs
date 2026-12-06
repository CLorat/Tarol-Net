using Tarol.StronglyTypedId;

namespace Tarol.Primitives.Tests.Lifecycles;

/// <summary>A lifecycle with two entry states (N-26): proposed by the system (initial) or raised by a person (<c>[Entry]</c>).</summary>
[Lifecycle]
public enum DeviationState
{
    [To(Confirmed)] Proposed,
    [Entry, To(Confirmed)] Raised,
    Confirmed,
}

public partial class Deviation : AggregateRoot<Deviation>
{
    public DeviationState State { get; private set; }

    public static Deviation Propose() => Created(new Proposed());

    public static Deviation Raise() => Created(new Raised());

    /// <summary>Forgot the decision: created directly in Confirmed, which is no entry state.</summary>
    public static Deviation ConfirmAtOnce() => Created(new ConfirmedAtOnce());

    private static Deviation Created(Event e)
    {
        var deviation = new Deviation(Id<Deviation>.New());
        deviation.Raise(e);
        return deviation;
    }

    public sealed record Proposed : Event;

    public sealed record Raised : Event;

    public sealed record ConfirmedAtOnce : Event;

    private void On(Proposed e)
    {
        _ = e;
        State = DeviationState.Proposed;
    }

    private void On(Raised e)
    {
        _ = e;
        State = DeviationState.Raised;
    }

    private void On(ConfirmedAtOnce e)
    {
        _ = e;
        State = DeviationState.Confirmed;
    }
}
