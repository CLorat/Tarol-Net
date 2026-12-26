using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence;

/// <summary>A user's display name as the users directory knows it (S-15).</summary>
/// <param name="Id">The user's id: the identity provider's subject, as <c>Actor.User</c> records it.</param>
/// <param name="Name">The name to show.</param>
public sealed record UserName(string Id, string Name);

/// <summary>
/// What the users directory knows of a person, from the claims of their sign-in. Personal data: <c>GET /users</c> shows the name to
/// every signed-in user of the tenant and the rest only to those the application's policy names.
/// </summary>
/// <param name="Id">The user's id: the identity provider's subject, as <c>Actor.User</c> records it.</param>
public sealed record UserProfile(string Id)
{
    /// <summary>The name to show. Without one, <see cref="IUserNames.Record(Option{Id{ITenant}}, UserProfile, CancellationToken)"/> only updates a user the directory knows.</summary>
    public string? Name { get; init; }

    /// <summary>The name the person signs in with.</summary>
    public string? UserName { get; init; }

    /// <summary>The e-mail address.</summary>
    public string? Email { get; init; }

    /// <summary>The first name.</summary>
    public string? FirstName { get; init; }

    /// <summary>The last name.</summary>
    public string? LastName { get; init; }

    /// <summary>Never a person's data in a log.</summary>
    /// <returns>The id.</returns>
    public override string ToString() => $"UserProfile {Id}";

    /// <summary>Throws unless the id and the values fit the directory (<see cref="UserNames"/>).</summary>
    /// <exception cref="ArgumentException">One is blank or too long.</exception>
    public void Validate()
    {
        UserNames.Validate(Id, Name ?? "-");
        foreach (var value in (ReadOnlySpan<string?>)[UserName, Email, FirstName, LastName])
            if (value is not null && (string.IsNullOrWhiteSpace(value) || value.Length > UserNames.MaxValueLength))
                throw new ArgumentException($"A value of a user's profile has 1 to {UserNames.MaxValueLength} characters.");
    }

    /// <summary>This profile, with what it leaves out taken from <paramref name="known"/>: a token may carry only some of the claims.</summary>
    /// <param name="known">What the directory knows.</param>
    /// <returns>The merged profile.</returns>
    public UserProfile Over(UserProfile known)
    {
        ArgumentNullException.ThrowIfNull(known);
        return new UserProfile(Id)
        {
            Name = Name ?? known.Name,
            UserName = UserName ?? known.UserName,
            Email = Email ?? known.Email,
            FirstName = FirstName ?? known.FirstName,
            LastName = LastName ?? known.LastName,
        };
    }
}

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
    /// <summary>
    /// Records what a sign-in says of a user, and that they were seen now. A value the profile leaves out keeps what is known; a profile
    /// without a name updates only a user the directory knows.
    /// </summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="profile">The profile (<see cref="UserProfile.Validate"/>).</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task.</returns>
    /// <exception cref="ArgumentException">A value is blank or too long.</exception>
    ValueTask Record(Option<Id<ITenant>> tenant, UserProfile profile, CancellationToken cancellationToken);

    /// <summary>Records the name of a user, and that they were seen now.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="id">The user's id (at most <see cref="UserNames.MaxIdLength"/> characters).</param>
    /// <param name="name">The name (at most <see cref="UserNames.MaxNameLength"/> characters).</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task.</returns>
    /// <exception cref="ArgumentException">The id or the name is empty or too long.</exception>
    ValueTask Record(Option<Id<ITenant>> tenant, string id, string name, CancellationToken cancellationToken)
    {
        UserNames.Validate(id, name);
        return Record(tenant, new UserProfile(id) { Name = name }, cancellationToken);
    }

    /// <summary>What the directory knows of the users of <paramref name="ids"/>; unknown and forgotten ones are left out.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ids">The ids.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The profiles, in no particular order.</returns>
    ValueTask<IReadOnlyList<UserProfile>> Profiles(Option<Id<ITenant>> tenant, IReadOnlyCollection<string> ids, CancellationToken cancellationToken);

    /// <summary>The names of the users of <paramref name="ids"/> the directory knows; unknown ids are left out.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="ids">The ids.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The known names, in no particular order.</returns>
    async ValueTask<IReadOnlyList<UserName>> Find(Option<Id<ITenant>> tenant, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        => [.. (await Profiles(tenant, ids, cancellationToken).ConfigureAwait(false)).Select(static user => new UserName(user.Id, user.Name!))];

    /// <summary>
    /// Forgets users nobody saw since <paramref name="before"/>: the row goes, and with a key store the user's own key is erased, so a
    /// backup of the table does not give the profile back. A later sign-in records the user anew.
    /// </summary>
    /// <param name="before">The oldest "last seen" to keep.</param>
    /// <param name="batch">The most users to forget in this call.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>How many were forgotten; <paramref name="batch"/> means there may be more.</returns>
    ValueTask<int> ForgetUnseen(DateTimeOffset before, int batch, CancellationToken cancellationToken);

    /// <summary>Forgets a user (an erasure; with a key store their key goes too). A later sign-in records it again.</summary>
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

    /// <summary>The longest other value of a profile: an e-mail address, a first name (320 characters).</summary>
    public const int MaxValueLength = 320;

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
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Tenant, string Id), (UserProfile Profile, DateTimeOffset Seen)> _users = new();
    private readonly TimeProvider _time;

    /// <summary>Creates an empty directory on the system's clock.</summary>
    public InMemoryUserNames()
        : this(TimeProvider.System)
    {
    }

    /// <summary>Creates an empty directory.</summary>
    /// <param name="time">The clock of "last seen".</param>
    public InMemoryUserNames(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <inheritdoc />
    public ValueTask Record(Option<Id<ITenant>> tenant, UserProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        var key = (UserNames.Key(tenant), profile.Id);
        var now = _time.GetUtcNow();
        if (profile.Name is not null)
            _users.AddOrUpdate(key, (profile, now), (_, known) => (profile.Over(known.Profile), now));
        else
            while (_users.TryGetValue(key, out var known) && !_users.TryUpdate(key, (profile.Over(known.Profile), now), known))
            {
            }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc cref="IUserNames.Record(Option{Id{ITenant}}, string, string, CancellationToken)" />
    public ValueTask Record(Option<Id<ITenant>> tenant, string id, string name, CancellationToken cancellationToken)
    {
        UserNames.Validate(id, name);
        return Record(tenant, new UserProfile(id) { Name = name }, cancellationToken);
    }

    /// <inheritdoc cref="IUserNames.Find" />
    public async ValueTask<IReadOnlyList<UserName>> Find(Option<Id<ITenant>> tenant, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        => [.. (await Profiles(tenant, ids, cancellationToken).ConfigureAwait(false)).Select(static user => new UserName(user.Id, user.Name!))];

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UserProfile>> Profiles(Option<Id<ITenant>> tenant, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var key = UserNames.Key(tenant);
        var found = new List<UserProfile>(ids.Count);
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
            if (id is not null && _users.TryGetValue((key, id), out var user))
                found.Add(user.Profile);
        return ValueTask.FromResult<IReadOnlyList<UserProfile>>(found);
    }

    /// <inheritdoc />
    public ValueTask<bool> Forget(Option<Id<ITenant>> tenant, string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        return ValueTask.FromResult(_users.TryRemove((UserNames.Key(tenant), id), out _));
    }

    /// <inheritdoc />
    public ValueTask<int> ForgetUnseen(DateTimeOffset before, int batch, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batch, 1);
        var forgotten = 0;
        foreach (var user in _users)
            if (user.Value.Seen < before && forgotten < batch && _users.TryRemove(user))
                forgotten++;
        return ValueTask.FromResult(forgotten);
    }
}
