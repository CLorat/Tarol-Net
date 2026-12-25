using Microsoft.AspNetCore.Authorization;
using Tarol.Changes;
using Tarol.Primitives;

namespace Tarol.Security;

/// <summary>
/// A row rule for one change on its aggregate: it sees the input and the loaded (or new) aggregate. <see cref="Deny"/>
/// refuses (it wins over every grant, 403 with its code); <c>context.Succeed(requirement)</c> grants (an ownership grant,
/// e.g. "the seller may read their own auction without the reader role"); doing nothing leaves the decision to the others.
/// A rule for <see cref="Read{TAggregate}"/> grants the aggregate's unrestricted views only: on a <c>Restricted</c> one its
/// <c>Succeed</c> counts for nothing and its <see cref="Deny"/> still refuses. That view needs <c>MayRead</c>, or a
/// <see cref="ViewHandler{TView, TAggregate}"/> of its own that succeeds. Register it as a singleton <see cref="IAuthorizationHandler"/>.
/// </summary>
/// <typeparam name="TChange">The change (or <see cref="Read{TAggregate}"/>).</typeparam>
/// <typeparam name="TAggregate">The aggregate.</typeparam>
public abstract class ChangeHandler<TChange, TAggregate> : AuthorizationHandler<ChangeRequirement, TAggregate>, IChangeRule
    where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
{
    /// <inheritdoc />
    protected sealed override Task HandleRequirementAsync(AuthorizationHandlerContext context, ChangeRequirement requirement, TAggregate resource)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        if (requirement.Change is not TChange change)
            return Task.CompletedTask;
        return requirement.View is { Restricted: true } && !GrantsRestricted
            ? RefuseOnly(context, requirement, change, resource)
            : Handle(context, requirement, change, resource);
    }

    // whether a success of this rule may open a restricted view: only that of a rule for the view itself
    private protected virtual bool GrantsRestricted => false;

    // a restricted view is granted by name (VA-2): the rule runs on a context of its own, and only its refusal is taken over
    private async Task RefuseOnly(AuthorizationHandlerContext context, ChangeRequirement requirement, TChange change, TAggregate resource)
    {
        var own = new AuthorizationHandlerContext([requirement], context.User, resource);
        await Handle(own, requirement, change, resource).ConfigureAwait(false);
        if (!own.HasFailed)
            return;
        var reasons = own.FailureReasons.ToArray();
        foreach (var reason in reasons)
            context.Fail(reason);
        if (reasons.Length == 0)
            context.Fail();
    }

    // VA-3: whether this rule may grant the intent (a rule that only denies still counts: the check cannot see inside Handle)
    bool IChangeRule.Covers(Type intent, ReadScope? scope) => Covers(intent, scope);

    private protected virtual bool Covers(Type intent, ReadScope? scope) => intent == typeof(TChange) && scope is not { Restricted: true };

    // WS-26: whether this rule runs for an input of that type, as HandleRequirementAsync decides it (TChange may be a base
    // type or an interface of the input). A rule for reads never does.
    bool IChangeRule.CoversInput(Type input) => typeof(TChange).IsAssignableFrom(input);

    bool IChangeRule.JudgesRead(Type? intent, Type? view) => JudgesRead(intent, view);

    // whether this rule judges reads of the intent's aggregate: every one (view null), or those of one view (a ViewHandler);
    // intent null: whatever the aggregate
    private protected virtual bool JudgesRead(Type? intent, Type? view)
        => view is null && (intent is null || intent == typeof(Read<TAggregate>)) && typeof(TChange).IsAssignableFrom(typeof(Read<TAggregate>));

    /// <summary>Decides for one change on one aggregate.</summary>
    /// <param name="context">The authorization context (<c>context.User</c> is the caller).</param>
    /// <param name="requirement">The requirement to succeed.</param>
    /// <param name="change">The change input.</param>
    /// <param name="aggregate">The aggregate.</param>
    /// <returns>A completed task, or the asynchronous decision.</returns>
    protected abstract Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, TChange change, TAggregate aggregate);

    /// <summary>Refuses with <paramref name="code"/>: the problem details' <c>code</c> and the denial's log reason.</summary>
    /// <param name="context">The authorization context.</param>
    /// <param name="code">A stable code, e.g. <c>"Auction.NotSeller"</c>.</param>
    protected void Deny(AuthorizationHandlerContext context, string code)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        context.Fail(new AuthorizationFailureReason(this, code));
    }
}

/// <summary>
/// A row rule for one view or row query of its aggregate (TN-43, VA-2): it runs for reads of <typeparamref name="TView"/>
/// only, after the role map. <c>ChangeHandler&lt;Read&lt;TAggregate&gt;, TAggregate&gt;</c> rules still run for every view and row query.
/// It names the view, so its <c>Succeed</c> also grants a <c>Restricted</c> one.
/// </summary>
/// <remarks>
/// It judges the loaded aggregate, so it cannot run for a list, nor for a row query of an SQL projection: <c>MapChanges</c>
/// throws for such a <typeparamref name="TView"/>; restrict it with an <c>IListScope&lt;TView&gt;</c>. It throws too when
/// <typeparamref name="TAggregate"/> is not the aggregate <typeparamref name="TView"/> reads. A row query needs its grant in the role map: a rule can refuse the row, not grant it.
/// </remarks>
/// <typeparam name="TView">The view or row query record.</typeparam>
/// <typeparam name="TAggregate">The aggregate.</typeparam>
public abstract class ViewHandler<TView, TAggregate> : ChangeHandler<Read<TAggregate>, TAggregate>
    where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
{
    /// <inheritdoc />
    protected sealed override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, Read<TAggregate> change, TAggregate aggregate)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        return requirement.View?.View == typeof(TView) ? HandleView(context, requirement, aggregate) : Task.CompletedTask;
    }

    private protected override bool GrantsRestricted => true;

    private protected override bool Covers(Type intent, ReadScope? scope) => intent == typeof(Read<TAggregate>) && scope?.View == typeof(TView);

    private protected override bool JudgesRead(Type? intent, Type? view)
        => (intent is null || intent == typeof(Read<TAggregate>)) && view == typeof(TView);

    /// <summary>Decides for a read of <typeparamref name="TView"/>: <c>Deny</c>, <c>context.Succeed(requirement)</c>, or nothing.</summary>
    /// <param name="context">The authorization context.</param>
    /// <param name="requirement">The read requirement (its <see cref="ChangeRequirement.Context"/> has the time and the operation).</param>
    /// <param name="aggregate">The loaded aggregate.</param>
    /// <returns>A task.</returns>
    protected abstract Task HandleView(AuthorizationHandlerContext context, ChangeRequirement requirement, TAggregate aggregate);
}

// the row rules MayBeGranted looks for (VA-3)
internal interface IChangeRule
{
    bool Covers(Type intent, ReadScope? scope);

    bool CoversInput(Type input);

    // for IChangeAuthorization.ReadRules
    bool JudgesRead(Type? intent, Type? view);
}
