using System.Diagnostics.Metrics;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Primitives;
using Tarol.Results;

namespace Tarol.Security;

/// <summary>
/// <see cref="IChangeAuthorization"/> over ASP.NET Core's <see cref="IAuthorizationService"/>: the change is the
/// <see cref="ChangeRequirement"/>, the aggregate the resource. Allowed when a handler (the role map, a row rule) succeeded
/// and none failed; otherwise <c>Error.Unauthorized("Auth.Required")</c> for an anonymous caller, else
/// <c>Error.Forbidden</c> with the first denial's code (<see cref="ChangeHandler{TChange, TAggregate}.Deny"/>), else the code of
/// a conditioned grant that did not hold (<see cref="RoleGrants.May{TChange, TAggregate}"/>), or <c>"Auth.Forbidden"</c> when
/// nothing granted it. Every denial is logged (event 1001, a warning) and counted
/// (<c>tarol.authorization.denied</c> on the meter <see cref="MeterName"/>); neither carries personal data.
/// </summary>
/// <remarks>The pipeline asks only for runs that carry a principal (jobs and reactions are not checked). It is a singleton
/// over the root <see cref="IAuthorizationService"/>: register handlers as singletons.</remarks>
public sealed partial class ChangeAuthorization : IChangeAuthorization
{
    /// <summary>The meter of the denial counter.</summary>
    public const string MeterName = "Tarol.Security";

    /// <summary>The code of a refusal for an anonymous caller.</summary>
    public const string RequiredCode = "Auth.Required";

    /// <summary>The code of a refusal no rule explained (nothing granted the change).</summary>
    public const string ForbiddenCode = "Auth.Forbidden";

    private static readonly Meter SharedMeter = new(MeterName);
    private readonly Counter<long> _denied;

    private readonly IAuthorizationService _authorization;
    private readonly ILogger _log;
    private readonly ChangeRoles? _roles;
    private readonly IAuthorizationHandler[] _handlers = [];
    private readonly AccessObservers? _observers;
    private readonly bool _unknownRules;

    /// <summary>Creates the authorization.</summary>
    /// <param name="authorization">ASP.NET Core's authorization service (<c>AddAuthorizationCore</c>).</param>
    /// <param name="logger">The denial log.</param>
    /// <param name="meters">Creates the meter <see cref="MeterName"/> (the host's <see cref="IMeterFactory"/>, step 15); <see langword="null"/> = a shared meter.</param>
    public ChangeAuthorization(IAuthorizationService authorization, ILogger<ChangeAuthorization>? logger = null, IMeterFactory? meters = null)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        _authorization = authorization;
        _log = (ILogger?)logger ?? NullLogger.Instance;
        _denied = (meters?.Create(MeterName) ?? SharedMeter).CreateCounter<long>("tarol.authorization.denied", "{request}", "Changes and reads refused by authorization.");
    }

    /// <summary>Creates the authorization that also answers <see cref="MayBeGranted"/> from the role map and the row rules (VA-3).</summary>
    /// <param name="authorization">ASP.NET Core's authorization service (<c>AddAuthorizationCore</c>).</param>
    /// <param name="roles">The role map.</param>
    /// <param name="handlers">The registered authorization handlers (the <see cref="ChangeHandler{TChange, TAggregate}"/> row rules among them).</param>
    /// <param name="observers">The access observers (TN-59): every denial, and every granted <c>Sensitive</c> read.</param>
    /// <param name="logger">The denial log.</param>
    /// <param name="meters">Creates the meter <see cref="MeterName"/>; <see langword="null"/> = a shared meter.</param>
    public ChangeAuthorization(IAuthorizationService authorization, ChangeRoles roles, IEnumerable<IAuthorizationHandler> handlers,
        AccessObservers observers, ILogger<ChangeAuthorization>? logger = null, IMeterFactory? meters = null)
        : this(authorization, logger, meters)
    {
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(handlers);
        ArgumentNullException.ThrowIfNull(observers);
        _roles = roles;
        _handlers = [.. handlers];
        _observers = observers.Any ? observers : null;
        _unknownRules = Array.Exists(_handlers, static handler => handler is not (IChangeRule or RoleGrantHandler or PassThroughAuthorizationHandler)
            && MayHandleChanges(handler.GetType()));
    }

    // a handler that is no row rule of ours and may see the change requirement: the application's own
    // AuthorizationHandler<ChangeRequirement> (or of a type the requirement is assignable to), or one that implements
    // IAuthorizationHandler itself and so sees every requirement. It may grant anything, so MayBeGrantedTo cannot tell.
    // An AuthorizationHandler<TOther> never sees a change.
    private static bool MayHandleChanges(Type handler)
    {
        for (var type = handler; type is not null; type = type.BaseType)
            if (type.IsGenericType && type.GetGenericTypeDefinition() is { } definition
                && (definition == typeof(AuthorizationHandler<>) || definition == typeof(AuthorizationHandler<,>)))
                return type.GenericTypeArguments[0].IsAssignableFrom(typeof(ChangeRequirement));
        return true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A role of the map, or a <see cref="ChangeHandler{TChange, TAggregate}"/> / <see cref="ViewHandler{TView, TAggregate}"/> for the
    /// intent (a rule that only denies counts too: the check cannot see inside it). Lists and row queries are granted by the role
    /// map only; this cannot tell them from a view, so a <c>Read&lt;T&gt;</c> rule counts for them too. <see langword="null"/> when built
    /// without the role map.
    /// </remarks>
    public bool? MayBeGranted(Type intent, ReadScope? scope)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (_roles is null)
            return null;
        if (_roles.GrantsAnyone(intent, scope))
            return true;
        foreach (var handler in _handlers)
            if (handler is IChangeRule rule && rule.Covers(intent, scope))
                return true;
        return false;
    }

    /// <inheritdoc />
    /// <remarks>The <see cref="ChangeHandler{TChange, TAggregate}"/>s and <see cref="ViewHandler{TView, TAggregate}"/>s; a handler of the
    /// application's own is not seen.</remarks>
    public IReadOnlyList<Type> ReadRules(Type? intent, Type? view)
        => [.. _handlers.Where(handler => handler is IChangeRule rule && rule.JudgesRead(intent, view)).Select(static handler => handler.GetType())];

    /// <inheritdoc />
    /// <remarks>
    /// <see langword="true"/> when a grant of one of the caller's roles names the intent (a condition or relation counts: it is
    /// judged on the loaded aggregate) or a <see cref="ChangeHandler{TChange, TAggregate}"/> covers it (it may succeed for anyone);
    /// <see langword="false"/> otherwise. <see langword="null"/> when built without the role map, or when the application
    /// registered a handler of its own that may see a <see cref="ChangeRequirement"/> (an <c>AuthorizationHandler</c> of it, or
    /// a class that implements <see cref="IAuthorizationHandler"/> itself), which this cannot see inside.
    /// </remarks>
    public bool? MayBeGrantedTo(Type intent, ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(principal);
        if (_roles is null || _unknownRules)
            return null;
        if (_roles.MayGrant(principal, intent))
            return true;
        foreach (var handler in _handlers)
            if (handler is IChangeRule rule && rule.CoversInput(intent))
                return true;
        return false;
    }

    /// <inheritdoc />
    public async ValueTask<Result> CheckEntry(Type intent, ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(principal);
        cancellationToken.ThrowIfCancellationRequested();
        if (MayBeGrantedTo(intent, principal) is not false)
            return Result.Success();
        // nothing could grant it to this caller: refused before the input is read, so there is no aggregate and no id to name
        var anonymous = principal.Identity?.IsAuthenticated != true;
        var code = anonymous ? RequiredCode : ForbiddenCode;
        var actor = context.Operation.Actor;
        _denied.Add(1, new KeyValuePair<string, object?>("change", intent.Name), new KeyValuePair<string, object?>("reason", code),
            new KeyValuePair<string, object?>("actor.kind", actor.Kind.ToString()));
        EntryRefused(_log, intent.Name, actor.Kind, actor.Id, code);
        if (_observers is not null)
            await _observers.Report(Record(context, intent.Name, "", null, null, AccessDecision.Denied, code), cancellationToken).ConfigureAwait(false);
        return anonymous ? Error.Unauthorized(RequiredCode) : Error.Forbidden(code);
    }

    [LoggerMessage(EventId = 1008, Level = LogLevel.Warning, Message = "Refused {Entry} for {ActorKind} {ActorId} before its input was read: {Reason}")]
    private static partial void EntryRefused(ILogger logger, string entry, ActorKind actorKind, string actorId, string reason);

    /// <inheritdoc />
    public ValueTask<Result> Check<T>(object change, T aggregate, ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => Check(change, aggregate, context, principal, null, cancellationToken);

    /// <inheritdoc />
    public ValueTask<Result> Check<T>(object change, T aggregate, ChangeContext context, ClaimsPrincipal principal, ReadScope scope, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => Check(change, aggregate, context, principal, (ReadScope?)scope, cancellationToken);

    private async ValueTask<Result> Check<T>(object change, T aggregate, ChangeContext context, ClaimsPrincipal principal, ReadScope? scope, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(aggregate);
        ArgumentNullException.ThrowIfNull(principal);
        cancellationToken.ThrowIfCancellationRequested();
        var requirement = new ChangeRequirement(change, context) { View = scope };
        var result = await _authorization.AuthorizeAsync(principal, aggregate, requirement).ConfigureAwait(false);
        if (result.Succeeded)
        {
            if (_observers is not null && scope is { Sensitive: true } sensitive)
                await _observers.Report(Record(context, Name(change), typeof(T).Name, aggregate.Id.Value, sensitive, AccessDecision.Allowed, null), cancellationToken).ConfigureAwait(false);
            return await SignIn(change, typeof(T).Name, aggregate.Id.Value, aggregate.Version > 0, context, principal, cancellationToken).ConfigureAwait(false);
        }
        var reason = result.Failure?.FailureReasons.FirstOrDefault()?.Message ?? requirement.Refusal;   // a Deny, else N-5 / N-16
        var anonymous = principal.Identity?.IsAuthenticated != true;
        var code = anonymous ? RequiredCode : reason ?? ForbiddenCode;
        var name = Name(change);
        var actor = context.Operation.Actor;
        _denied.Add(1, new KeyValuePair<string, object?>("change", name), new KeyValuePair<string, object?>("reason", code),
            new KeyValuePair<string, object?>("actor.kind", actor.Kind.ToString()));
        Refused(_log, name, typeof(T).Name, aggregate.Id.Value, actor.Kind, actor.Id, code);
        if (_observers is not null)
            await _observers.Report(Record(context, name, typeof(T).Name, aggregate.Id.Value, scope, AccessDecision.Denied, code), cancellationToken).ConfigureAwait(false);
        return anonymous ? Error.Unauthorized(RequiredCode) : Error.Forbidden(code);
    }

    /// <inheritdoc />
    public ValueTask<Result> CheckList<T>(ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => CheckList<T>(context, principal, null, cancellationToken);

    /// <inheritdoc />
    public ValueTask<Result> CheckList<T>(ChangeContext context, ClaimsPrincipal principal, ReadScope scope, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => CheckList<T>(context, principal, (ReadScope?)scope, cancellationToken);

    private async ValueTask<Result> CheckList<T>(ChangeContext context, ClaimsPrincipal principal, ReadScope? scope, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(principal);
        cancellationToken.ThrowIfCancellationRequested();
        // no resource: resource handlers (row rules, ChangeHandler<TChange, TAggregate>) never run; the role map may grant Read<T>
        var result = await _authorization.AuthorizeAsync(principal, null, new ChangeRequirement(Read<T>.Instance, context) { View = scope }).ConfigureAwait(false);
        if (result.Succeeded)
        {
            if (_observers is not null && scope is { Sensitive: true } sensitive)
                await _observers.Report(Record(context, "List<" + typeof(T).Name + ">", typeof(T).Name, null, sensitive, AccessDecision.Allowed, null), cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }
        var anonymous = principal.Identity?.IsAuthenticated != true;
        var code = anonymous ? RequiredCode : result.Failure?.FailureReasons.FirstOrDefault()?.Message ?? ForbiddenCode;
        var actor = context.Operation.Actor;
        _denied.Add(1, new KeyValuePair<string, object?>("change", "List<" + typeof(T).Name + ">"), new KeyValuePair<string, object?>("reason", code),
            new KeyValuePair<string, object?>("actor.kind", actor.Kind.ToString()));
        ListRefused(_log, typeof(T).Name, actor.Kind, actor.Id, code);
        if (_observers is not null)
            await _observers.Report(Record(context, "List<" + typeof(T).Name + ">", typeof(T).Name, null, scope, AccessDecision.Denied, code), cancellationToken).ConfigureAwait(false);
        return anonymous ? Error.Unauthorized(RequiredCode) : Error.Forbidden(code);
    }

    /// <inheritdoc />
    public async ValueTask<Result> CheckOperation(object input, ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(principal);
        cancellationToken.ThrowIfCancellationRequested();
        // no resource, like a list: the role map grants May<TInput>; row rules and conditions judge an aggregate
        var result = await _authorization.AuthorizeAsync(principal, null, new ChangeRequirement(input, context)).ConfigureAwait(false);
        if (result.Succeeded)
            return await SignIn(input, "", null, false, context, principal, cancellationToken).ConfigureAwait(false);
        var anonymous = principal.Identity?.IsAuthenticated != true;
        var code = anonymous ? RequiredCode : result.Failure?.FailureReasons.FirstOrDefault()?.Message ?? ForbiddenCode;
        var name = Name(input);
        var actor = context.Operation.Actor;
        _denied.Add(1, new KeyValuePair<string, object?>("change", name), new KeyValuePair<string, object?>("reason", code),
            new KeyValuePair<string, object?>("actor.kind", actor.Kind.ToString()));
        OperationRefused(_log, name, actor.Kind, actor.Id, code);
        if (_observers is not null)
            await _observers.Report(Record(context, name, "", null, null, AccessDecision.Denied, code), cancellationToken).ConfigureAwait(false);
        return anonymous ? Error.Unauthorized(RequiredCode) : Error.Forbidden(code);
    }

    [LoggerMessage(EventId = 1007, Level = LogLevel.Warning, Message = "Refused the operation {Operation} for {ActorKind} {ActorId}: {Reason}")]
    private static partial void OperationRefused(ILogger logger, string operation, ActorKind actorKind, string actorId, string reason);

    // TM-3: after the grants, so nobody signs in again for a change they may not run
    private async ValueTask<Result> SignIn(object change, string aggregate, Guid? id, bool exists, ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        if (_roles?.SignIn.Refusal(change.GetType(), exists ? id : null, principal, context.Now) is not { } refusal)
            return Result.Success();
        var name = Name(change);
        var actor = context.Operation.Actor;
        _denied.Add(1, new KeyValuePair<string, object?>("change", name), new KeyValuePair<string, object?>("reason", refusal.Code),
            new KeyValuePair<string, object?>("actor.kind", actor.Kind.ToString()));
        SignInRefused(_log, name, actor.Kind, actor.Id, refusal.Code);
        if (_observers is not null)
            await _observers.Report(Record(context, name, aggregate, id, null, AccessDecision.Denied, refusal.Code), cancellationToken).ConfigureAwait(false);
        return refusal;
    }

    [LoggerMessage(EventId = 1009, Level = LogLevel.Warning, Message = "Refused {Change} for the sign-in of {ActorKind} {ActorId}: {Reason} (Auth.NoSignInTime: the identity provider puts no auth_time into the access token)")]
    private static partial void SignInRefused(ILogger logger, string change, ActorKind actorKind, string actorId, string reason);

    private static AccessRecord Record(ChangeContext context, string intent, string aggregate, Guid? id, ReadScope? scope, AccessDecision decision, string? code)
        => new(context.Operation.Actor, context.Operation.Tenant, intent, aggregate, id, scope?.View.Name, decision, code, context.Now);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Warning, Message = "Refused a list of {Aggregate} for {ActorKind} {ActorId}: {Reason}")]
    private static partial void ListRefused(ILogger logger, string aggregate, ActorKind actorKind, string actorId, string reason);

    private static string Name(object change) => change.GetType() is { IsGenericType: true } generic && generic.GetGenericTypeDefinition() == typeof(Read<>)
        ? change.ToString()!
        : change.GetType().Name;

    [LoggerMessage(EventId = 1001, Level = LogLevel.Warning, Message = "Refused {Change} on {Aggregate} {Id} for {ActorKind} {ActorId}: {Reason}")]
    private static partial void Refused(ILogger logger, string change, string aggregate, Guid id, ActorKind actorKind, string actorId, string reason);
}
