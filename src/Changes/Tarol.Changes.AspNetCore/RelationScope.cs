using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tarol.Queries;
using Tarol.Security;

namespace Tarol.Changes.AspNetCore;

/// <summary>
/// The list side of a relation (N-16): an <see cref="IListScope{TQuery}"/> that keeps the rows whose
/// <c>column</c> is one of the ids the caller is related to (<see cref="IRelation.Related"/>), so the list shows the same
/// aggregates <see cref="RoleGrants.MayRelated{TChange, TAggregate, TRelation}"/> grants. Register it with
/// <see cref="RelationScopeServiceCollectionExtensions.AddRelationScope{TQuery, TRelation}"/>.
/// </summary>
/// <typeparam name="TQuery">The list query record.</typeparam>
/// <typeparam name="TRelation">The relation.</typeparam>
public sealed class RelationScope<TQuery, TRelation> : IListScope<TQuery>
    where TQuery : class
    where TRelation : class, IRelation
{
    private readonly TRelation _relation;
    private readonly string _column;

    /// <summary>Creates the scope.</summary>
    /// <param name="relation">The relation.</param>
    /// <param name="column">The row's column holding the related id (<c>id</c> for the row id, or an id or id-array column).</param>
    public RelationScope(TRelation relation, string column)
    {
        ArgumentNullException.ThrowIfNull(relation);
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        (_relation, _column) = (relation, column);
    }

    /// <inheritdoc />
    public async ValueTask<ListScope> Scope(ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var related = await _relation.Related(principal, context.Operation, cancellationToken).ConfigureAwait(false);
        return related.Count == 0 ? ListScope.None : ListScope.In(_column, related.Order());
    }
}

/// <summary>Registers a <see cref="RelationScope{TQuery, TRelation}"/> (N-16).</summary>
public static class RelationScopeServiceCollectionExtensions
{
    /// <summary>
    /// Restricts the list <typeparamref name="TQuery"/> to the rows whose <paramref name="column"/> is an id the caller is
    /// related to by <typeparamref name="TRelation"/>; registers the relation as a singleton if it is not registered yet.
    /// </summary>
    /// <typeparam name="TQuery">The list query record.</typeparam>
    /// <typeparam name="TRelation">The relation.</typeparam>
    /// <param name="services">The services.</param>
    /// <param name="column">The row's column holding the related id (<c>id</c> for the row id).</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddRelationScope<TQuery, [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TRelation>(this IServiceCollection services, string column)
        where TQuery : class
        where TRelation : class, IRelation
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        services.TryAddSingleton<TRelation>();
        services.AddSingleton<IListScope<TQuery>>(provider => new RelationScope<TQuery, TRelation>(provider.GetRequiredService<TRelation>(), column));
        return services;
    }
}
