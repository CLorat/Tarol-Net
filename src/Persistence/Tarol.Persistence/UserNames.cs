using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence;

/// <summary>A user's display name as the users directory knows it (S-15).</summary>
/// <param name="Id">The user's id: the identity provider's subject, as <c>Actor.User</c> records it.</param>
/// <param name="Name">The name to show.</param>
public sealed record UserName(string Id, string Name);

/// <summary>
/// The users directory of a store (S-15): the display name of each user id the application has seen, per tenant, so a UI shows
/// a person's name where events record their id (who raised, decided, annotated). The HTTP edge records a signed-in user's
/// name from the token's claims (<c>AddUserNames</c>, <c>UseTarolUserNames</c> in <c>Tarol.Changes.AspNetCore</c>) and serves
/// it (<c>GET /users</c>). Names are personal data: <see cref="Forget"/> removes one.
/// </summary>
/// <remarks>
/// <see cref="InMemoryUserNames"/> keeps them in the process; <c>Tarol.Persistence.Npgsql</c> in the table <c>user_names</c>.
/// Every call is scoped to one tenant (<see cref="Option.None"/> for an application without tenants).
/// </remarks>
public interface IUserNames
{
    /// <summary>Records (inserts or replaces) the name of a user.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="id">The user's id (at most <see cref="UserNames.MaxIdLength"/> characters).</param>
    /// <param name="name">The name (at most <see cref="UserNames.MaxNameLength"/> characters).</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task.</returns>
    /// <exception cref="ArgumentException">The id or the name is empty or too long.</exception>
    ValueTask Record(Option<Id<ITenant>> tenant, string id, string name, CancellationToken cancellationToken);

    /// <summary>The names of the users of <paramref name="ids"/> the directory knows; unknown ids are left out.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ids">The ids.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The known names, in no particular order.</returns>
    ValueTask<IReadOnlyList<UserName>> Find(Option<Id<ITenant>> tenant, IReadOnlyCollection<string> ids, CancellationToken cancellationToken);

    /// <summary>Removes a user's name (an erasure). A later sign-in records it again.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="id">The user's id.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><see langword="false"/> when the directory did not know the user.</returns>
    ValueTask<bool> Forget(Option<Id<ITenant>> tenant, string id, CancellationToken cancellationToken);
}

/// <summary>The limits of the users directory.</summary>
public static class UserNames
{
    /// <summary>The longest user id (255 characters).</summary>
    public const int MaxIdLength = 255;

    /// <summary>The longest name (200 characters).</summary>
    public const int MaxNameLength = 200;

    /// <summary>Throws unless <paramref name="id"/> and <paramref name="name"/> fit the directory.</summary>
    /// <param name="id">The user's id.</param>
    /// <param name="name">The name.</param>
    /// <exception cref="ArgumentException">Either is empty or too long.</exception>
    public static void Validate(string id, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (id.Length > MaxIdLength)
            throw new ArgumentException($"A user id has at most {MaxIdLength} characters.", nameof(id));
        if (name.Length > MaxNameLength)
            throw new ArgumentException($"A user's name has at most {MaxNameLength} characters.", nameof(name));
    }

    /// <summary>The Guid a tenant is stored under: its id, or <see cref="Guid.Empty"/> for none.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <returns>The Guid.</returns>
    public static Guid Key(Option<Id<ITenant>> tenant) => tenant.TryGetValue(out Id<ITenant> id) ? id.Value : Guid.Empty;
}

/// <summary>The users directory in the process (tests, prototypes, an application without a database).</summary>
public sealed class InMemoryUserNames : IUserNames
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Tenant, string Id), string> _names = new();

    /// <inheritdoc />
    public ValueTask Record(Option<Id<ITenant>> tenant, string id, string name, CancellationToken cancellationToken)
    {
        UserNames.Validate(id, name);
        _names[(UserNames.Key(tenant), id)] = name;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UserName>> Find(Option<Id<ITenant>> tenant, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var key = UserNames.Key(tenant);
        var found = new List<UserName>(ids.Count);
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
            if (id is not null && _names.TryGetValue((key, id), out var name))
                found.Add(new UserName(id, name));
        return ValueTask.FromResult<IReadOnlyList<UserName>>(found);
    }

    /// <inheritdoc />
    public ValueTask<bool> Forget(Option<Id<ITenant>> tenant, string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        return ValueTask.FromResult(_names.TryRemove((UserNames.Key(tenant), id), out _));
    }
}
