using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.StronglyTypedId;

namespace Tarol.Changes.AspNetCore;

/// <summary>How the users directory records names (S-15; <see cref="UserNamesTarolBuilderExtensions.AddUserNames"/>).</summary>
public sealed class UserNameOptions
{
    /// <summary>
    /// The claims a user's name is read from, the first present wins (default <c>name</c>, then <c>preferred_username</c>);
    /// a request without any records nothing (a name a fuller token recorded stays). With ASP.NET's inbound claim mapping on, add the mapped type
    /// (<see cref="ClaimTypes.Name"/>).
    /// </summary>
    public IList<string> NameClaims { get; } = ["name", "preferred_username"];

    /// <summary>After a failed write, how long the user's name is not written again (default 1 minute).</summary>
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How many users a process remembers as written before it forgets them all (default 100,000; a bound, not a cache policy).</summary>
    public int MaxRemembered { get; set; } = 100_000;

    internal void Validate()
    {
        if (NameClaims.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("A name claim is empty.", nameof(NameClaims));
        ArgumentOutOfRangeException.ThrowIfLessThan(RetryAfter, TimeSpan.Zero, nameof(RetryAfter));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRemembered, 1, nameof(MaxRemembered));
    }
}

/// <summary>The users directory on the <see cref="TarolBuilder"/> and in the request pipeline (S-15).</summary>
public static class UserNamesTarolBuilderExtensions
{
    /// <summary>
    /// The users directory: the display name of every signed-in user, recorded by <see cref="UseTarolUserNames"/> and served by
    /// <see cref="UsersEndpoint.MapTarolUsers"/>. Names are stored in the store's <see cref="IUserNames"/> (the PostgreSQL store's
    /// table <c>user_names</c>, the in-memory store's map), or in the process when no store registered one.
    /// Needs <c>AddEndpoints</c> (the actor and tenant rules of the edge).
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">The name claims and the bounds.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">Called twice.</exception>
    public static TarolBuilder AddUserNames(this TarolBuilder builder, Action<UserNameOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        if (services.Any(static d => d.ServiceType == typeof(UserNameOptions)))
            throw new InvalidOperationException("AddUserNames was called twice.");
        var options = new UserNameOptions();
        configure?.Invoke(options);
        options.Validate();
        services.AddSingleton(options);
        services.AddSingleton(static provider => new UserNameRecorder(provider.GetRequiredService<UserNameOptions>(),
            provider.GetService<IUserNames>() ?? new InMemoryUserNames(), provider.GetRequiredService<TimeProvider>(),
            provider.GetService<ILogger<UserNameRecorder>>()));
        return builder;
    }

    /// <summary>
    /// Records the name of each signed-in user (an actor of kind <c>User</c>, by the edge's actor and tenant rules) from the
    /// token's claims (<see cref="UserNameOptions.NameClaims"/>), once per user and process and again when the name changes:
    /// after the first request a user costs one dictionary lookup. A failed write is logged (event 1005) and never fails the
    /// request. Call it after <c>UseAuthentication</c>.
    /// </summary>
    /// <param name="app">The application.</param>
    /// <returns><paramref name="app"/>.</returns>
    /// <exception cref="InvalidOperationException"><c>AddUserNames</c> or <c>AddEndpoints</c> was not called.</exception>
    public static IApplicationBuilder UseTarolUserNames(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var recorder = app.ApplicationServices.GetService<UserNameRecorder>()
                       ?? throw new InvalidOperationException("UseTarolUserNames needs AddUserNames() on the Tarol builder.");
        var entries = app.ApplicationServices.GetService<ChangeEndpoints>()
                      ?? throw new InvalidOperationException("UseTarolUserNames needs AddEndpoints() on the Tarol builder.");
        return app.Use(next => http =>
        {
            var written = recorder.Seen(entries, http.User, http.RequestAborted);
            return written.IsCompletedSuccessfully ? next(http) : After(written, next, http);
        });

        static async Task After(ValueTask written, RequestDelegate next, HttpContext http)
        {
            await written.ConfigureAwait(false);
            await next(http).ConfigureAwait(false);
        }
    }
}

/// <summary>Records names (once per user and process) and reads them for <c>GET /users</c>.</summary>
internal sealed partial class UserNameRecorder(UserNameOptions options, IUserNames store, TimeProvider time, ILogger<UserNameRecorder>? logger)
{
    private readonly ConcurrentDictionary<(Guid Tenant, string Id), Remembered> _seen = new();
    private readonly ILogger _log = logger ?? (ILogger)NullLogger.Instance;

    private readonly record struct Remembered(string Name, bool Written, DateTimeOffset RetryAt);

    public IUserNames Store => store;

    public ValueTask Seen(ChangeEndpoints entries, ClaimsPrincipal? user, CancellationToken cancellationToken)
    {
        if (user?.Identity?.IsAuthenticated != true || !entries.TryCaller(user, out var actor, out var tenant)
            || actor.Kind != ActorKind.User || actor.Id.Length is 0 or > UserNames.MaxIdLength)
            return ValueTask.CompletedTask;
        // without a name claim nothing is written: a token without the profile claims (many access tokens) must not replace the
        // name a fuller token recorded with the id; GET /users leaves the id out, and a client shows the id as it would anyway
        if (NameOf(user) is not { } name)
            return ValueTask.CompletedTask;
        if (name.Length > UserNames.MaxNameLength)
            name = name[..UserNames.MaxNameLength];
        var key = (UserNames.Key(tenant), actor.Id);
        if (_seen.TryGetValue(key, out var known)
            && (known.Written ? known.Name == name : time.GetUtcNow() < known.RetryAt))
            return ValueTask.CompletedTask;
        return Write(key, tenant, actor.Id, name, cancellationToken);
    }

    private string? NameOf(ClaimsPrincipal user)
    {
        foreach (var type in options.NameClaims)
            if (user.FindFirst(type)?.Value is { } value && !string.IsNullOrWhiteSpace(value))
                return value.Trim();
        return null;
    }

    private async ValueTask Write((Guid, string) key, Option<Id<ITenant>> tenant, string id, string name, CancellationToken cancellationToken)
    {
        if (_seen.Count >= options.MaxRemembered)
            _seen.Clear();
        try
        {
            await store.Record(tenant, id, name, cancellationToken).ConfigureAwait(false);
            _seen[key] = new Remembered(name, true, default);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _seen[key] = new Remembered(name, false, time.GetUtcNow() + options.RetryAfter);
            WriteFailed(_log, e);
        }
    }

    [LoggerMessage(EventId = 1005, Level = LogLevel.Warning, Message = "The users directory could not record a user's name; the request goes on")]
    private static partial void WriteFailed(ILogger logger, Exception exception);
}
