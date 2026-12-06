namespace Tarol.Primitives;

/// <summary>
/// A further state a new root or entity may start in, on a member of a <see cref="LifecycleAttribute"/> enum, besides the
/// initial state: <c>[Entry, To(Confirmed)] Raised</c> when a deviation is proposed by the system (the initial state) or
/// raised by a person. The creation check accepts it, the generated <c>IsEntry</c> and <c>Entries</c> list it, and states
/// reached from it count as reachable (TPRM017).
/// </summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
public sealed class EntryAttribute : Attribute;
