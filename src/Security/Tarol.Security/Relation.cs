using System.Security.Claims;
using Tarol.Kernel;

namespace Tarol.Security;

/// <summary>
/// Which aggregates a caller is related to (N-16): "the children assigned to this carer", "the projects this member works on".
/// One relation serves both sides of a row rule over it: <see cref="RoleGrants.MayRelated{TChange, TAggregate, TRelation}"/>
/// grants a change or a view on a related aggregate, and <c>AddRelationScope</c> (Tarol.Changes.AspNetCore) restricts a list
/// to the same ids. Register it as a singleton (the authorization handlers are singletons); read what it needs per call, e.g.
/// from a read model by the caller's subject and tenant.
/// </summary>
public interface IRelation
{
    /// <summary>The ids the caller is related to, in the operation's tenant.</summary>
    /// <param name="user">The caller.</param>
    /// <param name="operation">The operation (actor, tenant).</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The ids; empty for none.</returns>
    ValueTask<IReadOnlySet<Guid>> Related(ClaimsPrincipal user, OperationContext operation, CancellationToken cancellationToken);
}
