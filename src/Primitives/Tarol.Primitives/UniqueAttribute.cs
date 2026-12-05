namespace Tarol.Primitives;

/// <summary>
/// Declares a key that is unique across the streams of an aggregate root in a tenant: a name, a name within a parent, a
/// customer number. The generator writes the key extraction (<c>T.UniqueKeys</c>, no reflection); the store claims the key
/// in the same transaction as the events, so a second stream with the same key fails its commit with
/// <see cref="Error"/> (<c>Error.Conflict</c>, 409) instead of racing a projection.
/// <code>
/// [Unique(nameof(Name), Error = "SoftwareSystem.NameTaken")]
/// [Unique(nameof(System), nameof(Name), Error = "Component.NameTakenInSystem", ReleasedIn = [nameof(ComponentState.Decommissioned)])]
/// public partial class Component : AggregateRoot&lt;Component&gt; { … }
/// </code>
/// </summary>
/// <remarks>
/// The key is the members' values after the commit's events, joined (<see cref="UniqueKey.Compose"/>); an empty or
/// <see langword="null"/> member means no key (nothing claimed). A changed key moves the claim, a state in
/// <see cref="ReleasedIn"/> drops it, and so do the retention of the stream and the erasure of its tenant. Only on an aggregate
/// root; members are instance fields or properties of the root that are not <c>[PersonalData]</c> (a personal key is a
/// blind-index lookup, <c>StoreLookups.DefinePersonal</c>), <c>Option&lt;T&gt;</c> or entity containers (TPRM037).
/// </remarks>
/// <param name="members">The members forming the key, in order (<c>nameof(Name)</c>).</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class UniqueAttribute(params string[] members) : Attribute
{
    /// <summary>The members forming the key, in order.</summary>
    public string[] Members { get; } = members;

    /// <summary>
    /// The key's name, unique per aggregate (also the name <c>IAggregateReader.Find</c> takes). Default: the members joined
    /// with <c>+</c> (<c>System+Name</c>; a field <c>_code</c> counts as <c>Code</c>).
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// The code of the conflict a taken key fails the commit with (listed in the change's <c>x-tarol-errors</c>). Default:
    /// <c>&lt;Aggregate&gt;.&lt;Members&gt;Taken</c> (<c>Component.SystemNameTaken</c>).
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// States of a <c>[Lifecycle]</c> member of the root in which the key is released (<c>nameof(ComponentState.Decommissioned)</c>):
    /// a stream in one of them claims nothing, so another stream may take the key.
    /// </summary>
    public string[] ReleasedIn { get; init; } = [];

    /// <summary>How keys are compared: <see cref="UniqueComparison.Ordinal"/> (default) or <see cref="UniqueComparison.OrdinalIgnoreCase"/>.</summary>
    public UniqueComparison Comparison { get; init; }
}

/// <summary>How the keys of a <see cref="UniqueAttribute"/> are compared; the store keeps the key normalized this way.</summary>
public enum UniqueComparison
{
    /// <summary>Character by character: <c>Billing</c> and <c>billing</c> are two keys.</summary>
    Ordinal = 0,

    /// <summary>Ignoring case (invariant upper case): <c>Billing</c> and <c>billing</c> are one key.</summary>
    OrdinalIgnoreCase = 1,
}
