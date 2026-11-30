namespace Tarol.Persistence;

/// <summary>
/// Marks an <see cref="IEventUpcaster"/> of an event of <typeparamref name="TAggregate"/>: the generated module
/// (<c>[assembly: GenerateTarolModule]</c>) registers it with the codec (<c>codec.Upcast&lt;TAggregate&gt;(new TUpcaster())</c>), so a
/// host of modules needs no registration of its own (N-18). The upcaster has a public parameterless constructor.
/// </summary>
/// <typeparam name="TAggregate">The aggregate whose stream holds the event.</typeparam>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class UpcastsAttribute<TAggregate> : Attribute;
