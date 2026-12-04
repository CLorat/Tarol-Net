using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Tarol.Changes;

namespace Tarol.Security;

/// <summary>
/// The application's roles mapped onto the changes and reads each may run (docs/architecture/rest.md §3, R-5). The map is
/// one grant among the row rules: a change is allowed when the map or a rule grants it and no rule denies it; nothing
/// granted is denied. Roles are read with <see cref="ClaimsPrincipal.IsInRole"/> (the identity's role claim type).
/// A grant can carry a condition on the change and its aggregate (<see cref="RoleGrants.May{TChange, TAggregate}"/>, N-5).
/// </summary>
public sealed class ChangeRoles
{
    private readonly Dictionary<string, HashSet<Type>> _grants = new(StringComparer.Ordinal);
    private readonly HashSet<Type> _authenticated = [];
    private readonly Dictionary<string, HashSet<(Type Read, Type View)>> _views = new(StringComparer.Ordinal);
    private readonly HashSet<(Type Read, Type View)> _authenticatedViews = [];
    private readonly Dictionary<string, List<GrantCondition>> _conditions = new(StringComparer.Ordinal);
    private readonly List<GrantCondition> _authenticatedConditions = [];

    /// <summary>The changes and reads <paramref name="role"/> may run.</summary>
    /// <param name="role">The application's role name.</param>
    /// <returns>The role's grants, to add to.</returns>
    public RoleGrants Role(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        if (!_grants.TryGetValue(role, out var set))
            _grants[role] = set = [];
        if (!_views.TryGetValue(role, out var views))
            _views[role] = views = [];
        if (!_conditions.TryGetValue(role, out var conditions))
            _conditions[role] = conditions = [];
        return new RoleGrants(set, views, conditions);
    }

    /// <summary>The changes and reads any authenticated caller may run (row rules still apply).</summary>
    /// <returns>The grants, to add to.</returns>
    public RoleGrants Authenticated() => new(_authenticated, _authenticatedViews, _authenticatedConditions);

    /// <summary>
    /// Whether the role map grants the read <paramref name="read"/> (a <c>Read&lt;T&gt;</c>) of <paramref name="scope"/>'s view (TN-43,
    /// VA-2): its own grant (<c>MayRead&lt;T, TView&gt;</c>), or <c>Read&lt;T&gt;</c> when the view is not restricted.
    /// </summary>
    /// <param name="user">The caller.</param>
    /// <param name="read">The read intent.</param>
    /// <param name="scope">The view.</param>
    /// <returns>Whether a role grants it.</returns>
    public bool Grants(ClaimsPrincipal user, object read, ReadScope scope)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(read);
        if (user.Identity?.IsAuthenticated != true)
            return false;
        var key = (read.GetType(), scope.View);
        if (_authenticatedViews.Contains(key))
            return true;
        foreach (var (role, views) in _views)
            if (views.Contains(key) && user.IsInRole(role))
                return true;
        return !scope.Restricted && Grants(user, read);
    }

    /// <summary>Whether any role (or "authenticated") of the map grants <paramref name="intent"/> (VA-3; no caller involved).</summary>
    /// <param name="intent">The change input type, or <c>Read&lt;T&gt;</c>.</param>
    /// <param name="scope">The view of a read, or <see langword="null"/>.</param>
    /// <returns>Whether some role grants it.</returns>
    public bool GrantsAnyone(Type intent, ReadScope? scope)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (scope is { } read)
        {
            var key = (intent, read.View);
            if (_authenticatedViews.Contains(key) || _views.Values.Any(v => v.Contains(key)))
                return true;
            if (read.Restricted)
                return false;
        }
        return _authenticated.Contains(intent) || _grants.Values.Any(g => g.Contains(intent))
               || _authenticatedConditions.Exists(c => c.Intent == intent) || _conditions.Values.Any(l => l.Exists(c => c.Intent == intent));
    }

    /// <summary>
    /// Whether a conditioned grant of one of the caller's roles (or "authenticated") holds for <paramref name="change"/> on
    /// <paramref name="aggregate"/> (N-5). A read of a <c>Restricted</c> view is not granted by a <c>Read&lt;T&gt;</c> condition.
    /// </summary>
    internal bool GrantsWhen(ClaimsPrincipal user, object change, object aggregate, ReadScope? scope)
    {
        if (user.Identity?.IsAuthenticated != true || scope is { Restricted: true })
            return false;
        foreach (var condition in Conditions(user, change, aggregate))
            if (condition.Test(change, aggregate, user))
                return true;
        return false;
    }

    /// <summary>The code of the first conditioned grant of the caller's roles that did not hold, for the refusal (N-5).</summary>
    internal string? Refusal(ClaimsPrincipal user, object change, object aggregate, ReadScope? scope)
    {
        if (user.Identity?.IsAuthenticated != true || scope is { Restricted: true })
            return null;
        foreach (var condition in Conditions(user, change, aggregate))
            if (!condition.Test(change, aggregate, user))
                return condition.Code;
        return null;
    }

    private IEnumerable<GrantCondition> Conditions(ClaimsPrincipal user, object change, object aggregate)
    {
        var (intent, of) = (change.GetType(), aggregate.GetType());
        foreach (var condition in _authenticatedConditions)
            if (condition.Intent == intent && condition.Aggregate == of)
                yield return condition;
        foreach (var (role, list) in _conditions)
            if (list.Count > 0 && user.IsInRole(role))
                foreach (var condition in list)
                    if (condition.Intent == intent && condition.Aggregate == of)
                        yield return condition;
    }

    /// <summary>Whether the map grants <paramref name="change"/> to <paramref name="user"/>.</summary>
    /// <param name="user">The caller.</param>
    /// <param name="change">The change input (or a <see cref="Read{TAggregate}"/> intent).</param>
    /// <returns>Whether a role of the caller (or "authenticated") grants it.</returns>
    public bool Grants(ClaimsPrincipal user, object change)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(change);
        if (user.Identity?.IsAuthenticated != true)
            return false;
        var type = change.GetType();
        if (_authenticated.Contains(type))
            return true;
        foreach (var (role, set) in _grants)
            if (set.Contains(type) && user.IsInRole(role))
                return true;
        return false;
    }
}

/// <summary>The grants of one role.</summary>
public readonly struct RoleGrants : IEquatable<RoleGrants>
{
    private readonly HashSet<Type> _set;

    private readonly HashSet<(Type Read, Type View)> _views;

    private readonly List<GrantCondition> _conditions;

    internal RoleGrants(HashSet<Type> set, HashSet<(Type Read, Type View)> views, List<GrantCondition> conditions)
    {
        _set = set;
        _views = views;
        _conditions = conditions;
    }

    /// <summary>
    /// Grants one view, list or row query of <typeparamref name="TAggregate"/> (TN-43, owner decision VA-2b): needed for a
    /// <c>Restricted</c> one, and enough without <c>Read&lt;TAggregate&gt;</c> for an unrestricted one. Row rules still run.
    /// </summary>
    /// <typeparam name="TAggregate">The aggregate.</typeparam>
    /// <typeparam name="TView">The view or query record.</typeparam>
    /// <returns>These grants.</returns>
    public RoleGrants MayRead<TAggregate, TView>()
    {
        _views.Add((typeof(Read<TAggregate>), typeof(TView)));
        return this;
    }

    /// <summary>The role may run <typeparamref name="TChange"/> (a change record, or <c>Read&lt;TAggregate&gt;</c>).</summary>
    /// <typeparam name="TChange">The change or read intent.</typeparam>
    /// <returns>The same grants, to chain.</returns>
    public RoleGrants May<TChange>()
    {
        _set.Add(typeof(TChange));
        return this;
    }

    /// <summary>
    /// The role may run <typeparamref name="TChange"/> on an aggregate for which <paramref name="condition"/> holds (N-5): a row
    /// rule as one line, in place of a <see cref="ChangeHandler{TChange, TAggregate}"/> class. When it does not hold, it grants
    /// nothing; if nothing else grants the change either, the refusal is <c>403</c> with <paramref name="code"/> (not
    /// <c>Auth.Forbidden</c>). Unlike <c>Deny</c> it never overrides another grant: a caller whose other role may run the change
    /// still may. With <c>Read&lt;TAggregate&gt;</c> it grants the aggregate's unrestricted views; lists are never granted by a
    /// condition (row rules do not run on lists: use an <c>IListScope</c>).
    /// </summary>
    /// <typeparam name="TChange">The change, or <c>Read&lt;TAggregate&gt;</c>.</typeparam>
    /// <typeparam name="TAggregate">The aggregate the change runs on.</typeparam>
    /// <param name="condition">The change, the loaded (or new) aggregate and the caller; make it <c>static</c> and quick.</param>
    /// <param name="code">The refusal's code when it does not hold, e.g. <c>"Auction.NotSeller"</c>; a constant, so the OpenAPI
    /// document lists it in the change's <c>x-tarol-errors</c>.</param>
    /// <returns>The same grants, to chain.</returns>
    public RoleGrants May<TChange, TAggregate>(Func<TChange, TAggregate, ClaimsPrincipal, bool> condition, string code)
        where TAggregate : Tarol.Primitives.AggregateRoot<TAggregate>, Tarol.Primitives.IAggregateRoot<TAggregate>
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        _conditions.Add(new GrantCondition(typeof(TChange), typeof(TAggregate),
            (change, aggregate, user) => condition((TChange)change, (TAggregate)aggregate, user), code));
        return this;
    }

    /// <inheritdoc />
    public bool Equals(RoleGrants other) => ReferenceEquals(_set, other._set);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is RoleGrants other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _set?.GetHashCode() ?? 0;

    /// <summary>Equality.</summary>
    /// <param name="left">A grant set.</param>
    /// <param name="right">Another.</param>
    /// <returns>Whether both are the same role's grants.</returns>
    public static bool operator ==(RoleGrants left, RoleGrants right) => left.Equals(right);

    /// <summary>Inequality.</summary>
    /// <param name="left">A grant set.</param>
    /// <param name="right">Another.</param>
    /// <returns>Whether they differ.</returns>
    public static bool operator !=(RoleGrants left, RoleGrants right) => !left.Equals(right);
}

/// <summary>The role map as a handler: it grants, it never denies.</summary>
internal sealed class RoleGrantHandler(ChangeRoles roles) : AuthorizationHandler<ChangeRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ChangeRequirement requirement)
    {
        if (requirement.View is { } scope ? roles.Grants(context.User, requirement.Change, scope) : roles.Grants(context.User, requirement.Change))
            context.Succeed(requirement);
        else if (context.Resource is { } aggregate && roles.GrantsWhen(context.User, requirement.Change, aggregate, requirement.View))
            context.Succeed(requirement);                                                   // N-5: a conditioned grant

        return Task.CompletedTask;
    }
}

/// <summary>A conditioned grant (N-5): the intent, its aggregate, the test and the refusal's code.</summary>
internal sealed record GrantCondition(Type Intent, Type Aggregate, Func<object, object, ClaimsPrincipal, bool> Test, string Code);
