using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.StronglyTypedId;

namespace Tarol.Changes.AspNetCore;

/// <summary>How the users directory records people (S-15; <see cref="UserNamesTarolBuilderExtensions.AddUserNames"/>).</summary>
public sealed class UserNameOptions
{
    /// <summary>
    /// The claims a user's name is read from, the first present wins (default <c>name</c>, then <c>preferred_username</c>);
    /// a request without any records nothing (a name a fuller token recorded stays). With ASP.NET's inbound claim mapping on, add the mapped type
    /// (<see cref="ClaimTypes.Name"/>).
    /// </summary>
    public IList<string> NameClaims { get; } = ["name", "preferred_username"];

    /// <summary>The claims of the name a person signs in with, the first present wins (default <c>preferred_username</c>, then <c>upn</c>). Clear a list to not record the value.</summary>
    public IList<string> UserNameClaims { get; } = ["preferred_username", "upn"];

    /// <summary>The claims of the e-mail address (default <c>email</c>). A token that says <c>email_verified: false</c> gives none.</summary>
    public IList<string> EmailClaims { get; } = ["email"];

    /// <summary>The claims of the first name (default <c>given_name</c>).</summary>
    public IList<string> FirstNameClaims { get; } = ["given_name"];

    /// <summary>The claims of the last name (default <c>family_name</c>).</summary>
    public IList<string> LastNameClaims { get; } = ["family_name"];

    /// <summary>
    /// How long after their last request a user is forgotten (default 365 days; <see langword="null"/> = never; configuration
    /// <c>Tarol:Users:ForgetAfterDays</c>, 0 = never; with <c>AddAdminSettings</c> an administrator may set it): the row goes, and with a key store (<c>UseNpgsqlKeyStore</c>) the key of their
    /// profile. What they did stays recorded under their id. Runs as the maintenance task <c>tarol.users</c> of the job host
    /// (<c>AddJobs</c>); without one nobody is forgotten. "Seen" is written once a day per user and process, so at least two days.
    /// </summary>
    public TimeSpan? ForgetAfter { get; set; } = TimeSpan.FromDays(365);

    /// <summary>
    /// The authorization policy whose callers get the whole profile from <c>GET /users</c> (<c>userName</c>, <c>email</c>, <c>firstName</c>,
    /// <c>lastName</c>), e.g. that of the audit log; <see langword="null"/> (default) for nobody. Everybody else gets the name alone.
    /// </summary>
    public string? ProfilePolicy { get; set; }

    /// <summary>After a failed write, how long the user's name is not written again (default 1 minute).</summary>
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How many users a process remembers as written before it forgets them all (default 100,000; a bound, not a cache policy).</summary>
    public int MaxRemembered { get; set; } = 100_000;

    internal void Validate()
    {
        if (NameClaims.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("A name claim is empty.", nameof(NameClaims));
        if (UserNameClaims.Concat(EmailClaims).Concat(FirstNameClaims).Concat(LastNameClaims).Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("A claim of the profile is empty.");
        if (ForgetAfter is { } after && after < TimeSpan.FromDays(2))
            throw new ArgumentException("ForgetAfter is at least 2 days: when a user was last seen is written once a day.");
        if (ProfilePolicy is not null && string.IsNullOrWhiteSpace(ProfilePolicy))
            throw new ArgumentException("ProfilePolicy is empty.");
        ArgumentOutOfRangeException.ThrowIfLessThan(RetryAfter, TimeSpan.Zero, nameof(RetryAfter));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRemembered, 1, nameof(MaxRemembered));
    }
}

/// <summary>The users directory on the <see cref="TarolBuilder"/> and in the request pipeline (S-15).</summary>
public static class UserNamesTarolBuilderExtensions
{
    /// <summary>The maintenance task that forgets users nobody saw for <see cref="UserNameOptions.ForgetAfter"/> (<c>tarol.users</c>, daily).</summary>
    public const string ForgetJob = "tarol.users";

    private const int ForgetBatch = 100;
    private const string ForgetAfterKey = "Tarol:Users:ForgetAfterDays";

    /// <summary>
    /// The users directory: name, user name, e-mail address, first and last name of every signed-in user, recorded by <see cref="UseTarolUserNames"/> and served by
    /// <see cref="UsersEndpoint.MapTarolUsers"/>. They are stored in the store's <see cref="IUserNames"/> (the PostgreSQL store's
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
        services.AddSingleton(provider =>
        {
            if (provider.GetService<IConfiguration>()?[ForgetAfterKey] is { Length: > 0 } days)
            {
                var count = int.Parse(days, NumberStyles.None, CultureInfo.InvariantCulture);
                options.ForgetAfter = count == 0 ? null : TimeSpan.FromDays(count);
                options.Validate();
            }
            return options;
        });
        // 0 = never; the configuration gives the default, an administrator may set it (AddAdminSettings)
        services.AddSingleton(provider => new SettingDefinition(ForgetAfterKey, SettingKind.Number)
        {
            Default = ((long)(provider.GetRequiredService<UserNameOptions>().ForgetAfter ?? TimeSpan.Zero).TotalDays).ToString(CultureInfo.InvariantCulture),
            Min = 2,
            Max = 36_500,
            ZeroTurnsOff = true,
        });
        services.AddSingleton(new MaintenanceTask(ForgetJob, TimeSpan.FromDays(1), static async (provider, at, ct) =>
        {
            var after = provider.GetRequiredService<UserNameOptions>().ForgetAfter;
            if (provider.GetService<TarolSettings>() is { } settings && (await settings.Values("Tarol:Users", ct).ConfigureAwait(false)).TryGetValue(ForgetAfterKey, out var set))
                after = set == "0" ? null : TimeSpan.FromDays(int.Parse(set, NumberStyles.None, CultureInfo.InvariantCulture));
            if (after is not { } unseen)
                return 0;
            var store = provider.GetRequiredService<UserNameRecorder>().Store;
            var forgotten = 0;
            while (true)
            {
                var some = await store.ForgetUnseen(at - unseen, ForgetBatch, ct).ConfigureAwait(false);
                forgotten += some;
                if (some < ForgetBatch)
                    return forgotten;
            }
        }));
        services.AddSingleton(static provider => new UserNameRecorder(provider.GetRequiredService<UserNameOptions>(),
            provider.GetService<IUserNames>() ?? new InMemoryUserNames(provider.GetRequiredService<TimeProvider>()), provider.GetRequiredService<TimeProvider>(),
            provider.GetService<ILogger<UserNameRecorder>>()));
        return builder;
    }

    /// <summary>
    /// Records the profile of each signed-in user (an actor of kind <c>User</c>, by the edge's actor and tenant rules) from the
    /// token's claims (<see cref="UserNameOptions"/>), once per user, process and day, and again when it changes:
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

    // how old "last seen" may get while the user is here
    private static readonly TimeSpan SeenEvery = TimeSpan.FromDays(1);

    private readonly record struct Remembered(UserProfile Profile, bool Written, DateTimeOffset Until);

    public IUserNames Store => store;

    public ValueTask Seen(ChangeEndpoints entries, ClaimsPrincipal? user, CancellationToken cancellationToken)
    {
        if (user?.Identity?.IsAuthenticated != true || !entries.TryCaller(user, out var actor, out var tenant)
            || actor.Kind != ActorKind.User || actor.Id.Length is 0 or > UserNames.MaxIdLength)
            return ValueTask.CompletedTask;
        // a token without the profile claims (many access tokens) only says that the user was here: what a fuller token recorded stays,
        // and an unknown user stays unknown, so GET /users leaves the id out and a client shows the id as it would anyway
        var first = Claim(user, options.FirstNameClaims);
        var last = Claim(user, options.LastNameClaims);
        var name = Claim(user, options.NameClaims) ?? (first is null ? last : last is null ? first : first + " " + last);
        var profile = new UserProfile(actor.Id)
        {
            Name = name?.Length > UserNames.MaxNameLength ? name[..UserNames.MaxNameLength] : name,
            UserName = Claim(user, options.UserNameClaims),
            Email = EmailOf(user),
            FirstName = first,
            LastName = last,
        };
        var key = (UserNames.Key(tenant), actor.Id);
        if (_seen.TryGetValue(key, out var known) && time.GetUtcNow() < known.Until && (!known.Written || known.Profile == profile))
            return ValueTask.CompletedTask;
        return Write(key, tenant, profile, cancellationToken);
    }

    /// <summary>The address the token names, unless it says that nobody verified it.</summary>
    public string? EmailOf(ClaimsPrincipal user) => EmailOf(user, options.EmailClaims);

    /// <summary>The same with the claims to read.</summary>
    public static string? EmailOf(ClaimsPrincipal user, IList<string> claims)
        => string.Equals(user.FindFirst("email_verified")?.Value, "false", StringComparison.OrdinalIgnoreCase) ? null : Claim(user, claims);

    private static string? Claim(ClaimsPrincipal user, IList<string> types)
    {
        foreach (var type in types)
            if (user.FindFirst(type)?.Value is { } value && !string.IsNullOrWhiteSpace(value))
                return value.Trim() is { Length: <= UserNames.MaxValueLength } fits ? fits : value.Trim()[..UserNames.MaxValueLength];
        return null;
    }

    private async ValueTask Write((Guid, string) key, Option<Id<ITenant>> tenant, UserProfile profile, CancellationToken cancellationToken)
    {
        if (_seen.Count >= options.MaxRemembered)
            _seen.Clear();
        try
        {
            await store.Record(tenant, profile, cancellationToken).ConfigureAwait(false);
            _seen[key] = new Remembered(profile, true, time.GetUtcNow() + SeenEvery);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _seen[key] = new Remembered(profile, false, time.GetUtcNow() + options.RetryAfter);
            WriteFailed(_log, e);
        }
    }

    [LoggerMessage(EventId = 1005, Level = LogLevel.Warning, Message = "The users directory could not record a user's name; the request goes on")]
    private static partial void WriteFailed(ILogger logger, Exception exception);
}
