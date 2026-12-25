using System.ComponentModel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Changes.AspNetCore;

/// <summary>
/// What a capability link presents (TN-50, owner decision S-1): the entry, the tenant and the token of its route
/// (<c>POST /invitations/{tenant}/{token}/accept</c>). The caller is not signed in; the token is the authorization.
/// </summary>
/// <param name="Entry">The entry's input type name, e.g. <c>AcceptInvitation</c>.</param>
/// <param name="Input">The entry's input type.</param>
/// <param name="Tenant">The tenant of the route.</param>
/// <param name="Token">The token of the route (1 to 512 characters).</param>
public sealed record CapabilityRequest(string Entry, Type Input, Id<ITenant> Tenant, string Token);

/// <summary>
/// What the token of a capability link opens: who acts, and on which aggregate. The caller names the aggregate in the request, so
/// the check says which one the token was made for, and the pipeline refuses every other one (404, as an unknown id).
/// </summary>
public sealed class CapabilityGrant
{
    private CapabilityGrant(Actor actor, Guid? target) => (Actor, Target) = (actor, target);

    /// <summary>The actor the change runs as.</summary>
    public Actor Actor { get; }

    /// <summary>The id of the one aggregate the token opens; <see langword="null"/> for <see cref="ForAny"/>.</summary>
    public Guid? Target { get; }

    /// <summary>The token opens one aggregate, the one it was made for.</summary>
    /// <typeparam name="T">The aggregate the entry changes.</typeparam>
    /// <param name="actor">The actor the change runs as, e.g. <c>Actor.System("Invitations")</c>.</param>
    /// <param name="target">The id stored with the token, never one of the request.</param>
    /// <returns>The grant.</returns>
    public static CapabilityGrant For<T>(Actor actor, Id<T> target)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return new(actor, target.Value);
    }

    /// <summary>
    /// The token opens <b>every</b> aggregate the request may name in the tenant. Only for an entry that creates an aggregate, or
    /// whose change finds or compares its aggregate by the token itself; anywhere else the holder of one link changes every object.
    /// </summary>
    /// <param name="actor">The actor the change runs as.</param>
    /// <returns>The grant.</returns>
    public static CapabilityGrant ForAny(Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return new(actor, null);
    }
}

/// <summary>
/// Checks the token of a capability link (<see cref="EndpointAttribute.Capability"/>, TN-50, S-1) before its change runs: find
/// what the token opens (by a hash of it, never the token itself), whether it is still open, and who acts. Register it as a
/// singleton; the host does not start with a capability entry and no check. Rate-limit the entries (they are anonymous).
/// </summary>
public interface ICapabilityCheck
{
    /// <summary>Checks a link. Runs before the input is bound, so the input may still be refused (400) after it: do not use the
    /// token up here, the change does that.</summary>
    /// <param name="request">The entry, tenant and token.</param>
    /// <param name="cancellationToken">The request's token.</param>
    /// <returns>
    /// The actor the change runs as and the aggregate the token was made for (<see cref="CapabilityGrant.For{T}"/>; the ids in the
    /// request are the caller's word and are compared with it, <c>[Read]</c> members are not), or the refusal to answer (a
    /// <c>Error.NotFound</c> for an unknown or used token, which tells a stranger nothing; <c>Error.Gone</c> for an expired one).
    /// </returns>
    ValueTask<Result<CapabilityGrant>> Check(CapabilityRequest request, CancellationToken cancellationToken);
}

public sealed partial class ChangeEndpoints
{
    /// <summary>The code of a capability link whose tenant or token is malformed: <c>Capability.Invalid</c> (404, as an unknown token).</summary>
    public const string CapabilityInvalidCode = "Capability.Invalid";

    /// <summary>
    /// The operation context and options of a capability link (TN-50, S-1): the tenant from the route, the actor from
    /// <see cref="ICapabilityCheck"/>, only the aggregate the token was made for (<see cref="ChangeOptions.OnlyTarget"/>), no principal
    /// (the token is the authorization; the change is not asked of the role map),
    /// <c>Idempotency-Key</c> scoped to (tenant, <c>capability:&lt;entry&gt;</c>, method and path), <c>If-Match</c>, <c>Tarol-Confirm</c>.
    /// </summary>
    /// <param name="http">The request.</param>
    /// <param name="entry">The entry's input type name.</param>
    /// <param name="input">The entry's input type.</param>
    /// <param name="body">The request body read so far (part of the key's fingerprint).</param>
    /// <returns>The context and options, or the refusal (404 malformed, the check's refusal).</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public async ValueTask<(OperationContext Context, ChangeOptions Options, Violation? Refused)> CapabilityEdge(HttpContext http, string entry, Type input,
        ReadOnlyMemory<byte> body = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry);
        ArgumentNullException.ThrowIfNull(input);
        if (http.Request.RouteValues["tenant"] is not string routed || !TenantOf(routed).TryGetValue(out Id<ITenant> tenant)
            || http.Request.RouteValues["token"] is not string { Length: > 0 and <= 512 } token)
            return (null!, default, Error.NotFound(CapabilityInvalidCode));
        var check = http.RequestServices.GetService<ICapabilityCheck>() ?? throw MissingCheck(entry);
        var checkedToken = await check.Check(new CapabilityRequest(entry, input, tenant, token), http.RequestAborted).ConfigureAwait(false);
        if (checkedToken.TryGetValue(out Violation? refused))
            return (null!, default, refused);
        var grant = checkedToken.GetValueOrThrow();
        var context = OperationContext.Start(grant.Actor, Option.Some(tenant), _time);
        var edge = Headers(http, context, $"capability:{entry}:{http.Request.Method} {http.Request.Path}", body.Span, principal: null);
        return edge with { Options = edge.Options with { OnlyTarget = grant.Target } };
    }

    /// <summary>Fails the start of a host that maps a capability entry without an <see cref="ICapabilityCheck"/> (TN-50).</summary>
    /// <param name="services">The application's services.</param>
    /// <param name="entry">The entry's input type name.</param>
    /// <exception cref="InvalidOperationException">No check is registered.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RequireCapabilityCheck(IServiceProvider services, string entry)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<ICapabilityCheck>() is null)
            throw MissingCheck(entry);
    }

    private static InvalidOperationException MissingCheck(string entry)
        => new($"The capability link {entry} needs an ICapabilityCheck: register one (services.AddSingleton<ICapabilityCheck, …>()).");
}
