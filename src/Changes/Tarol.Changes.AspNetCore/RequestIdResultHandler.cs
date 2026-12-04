using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;

namespace Tarol.Changes.AspNetCore;

/// <summary>
/// BC-21: the authorization middleware answers a 401 (challenge) or a policy 403 (forbid) before any Tarol code runs; this
/// handler stamps <see cref="TarolHeaders.RequestId"/> on those answers too, so every refusal has a reference a user can
/// quote. It wraps ASP.NET's default handler; <c>AddEndpoints</c> registers it unless the app registered its own handler.
/// </summary>
internal sealed class RequestIdResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _inner = new();

    public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Challenged || authorizeResult.Forbidden)
            ChangeEndpoints.StampRequestId(context);
        return _inner.HandleAsync(next, context, policy, authorizeResult);
    }
}
