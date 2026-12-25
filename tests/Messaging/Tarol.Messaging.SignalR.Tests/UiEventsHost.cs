using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Tarol.Messaging.SignalR.Tests;

/// <summary>Tarol Atlas's events (ADR-003 §2): an edit session changed, its pull request (who is in it: presence).</summary>
public sealed record SessionChanged(string SessionId, int Revision, string Author, IReadOnlyList<string> Changed);

public sealed record PullRequestStatus(string SessionId, string Status, Uri Url);

public sealed record LandscapeReloaded(int Revision);

public sealed record NotRegistered(int N);

[JsonSerializable(typeof(SessionChanged))]
[JsonSerializable(typeof(PullRequestStatus))]
[JsonSerializable(typeof(LandscapeReloaded))]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
public sealed partial class AtlasJson : JsonSerializerContext;

/// <summary>
/// "May this user see session X?": a scoped service (a hub call's scope), as an application's session store would be. A
/// user sees the sessions of its <c>session</c> claims; <c>admin</c> sees every one.
/// </summary>
public sealed class SessionAccess : ITopicKeyAuthorizer
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> CallsByUser = new(StringComparer.Ordinal);

    /// <summary>How often <paramref name="user"/> was asked about (per user: the tests run in parallel).</summary>
    public static int CallsOf(string user) => CallsByUser.GetValueOrDefault(user);

    public ValueTask<bool> Authorize(ClaimsPrincipal principal, TopicOperation operation, string topic, string key, CancellationToken cancellationToken)
    {
        CallsByUser.AddOrUpdate(principal.FindFirst("sub")?.Value ?? "", 1, static (_, n) => n + 1);
        return ValueTask.FromResult(principal.IsInRole("admin") || principal.FindAll("session").Any(c => c.Value == key));
    }
}

/// <summary>
/// A Kestrel server with application events only: no AddTarol, no store, no transport. Real JwtBearer tokens (HS256) without a
/// tenant claim, as a single-tenant application with Zitadel or Entra ID has them; restartable on the same port.
/// </summary>
public sealed class UiEventsHost : IAsyncDisposable
{
    private static readonly SymmetricSecurityKey SigningKey = new(RandomNumberGenerator.GetBytes(32));
    private readonly Action<IServiceCollection>? _services;
    private readonly Action<UiEventsBuilder>? _events;
    private WebApplication? _app;

    private UiEventsHost(int port, Action<IServiceCollection>? services, Action<UiEventsBuilder>? events)
    {
        Port = port;
        _services = services;
        _events = events;
    }

    public int Port { get; }

    public Uri Hub => new($"http://127.0.0.1:{Port}/tarol/messages");

    public IServiceProvider Services => _app!.Services;

    public IUiEvents Events => Services.GetRequiredService<IUiEvents>();

    public static async Task<UiEventsHost> Start(Action<IServiceCollection>? services = null, Action<UiEventsBuilder>? events = null)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var host = new UiEventsHost(port, services, events);
        await host.Restart();
        return host;
    }

    public async Task Restart()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{Port}");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
        {
            o.MapInboundClaims = false;
            o.TokenValidationParameters = new TokenValidationParameters
            {
                IssuerSigningKey = SigningKey,
                ValidIssuer = "https://idp.test",
                ValidAudience = "atlas",
                RoleClaimType = "role",
                NameClaimType = "name",
            };
            o.Events = new JwtBearerEvents
            {
                // browsers send the token as ?access_token= on the hub's path (README, Token expiry)
                OnMessageReceived = c =>
                {
                    if (c.Request.Path.StartsWithSegments("/tarol/messages") && c.Request.Query["access_token"].ToString() is { Length: > 0 } token)
                        c.Token = token;
                    return Task.CompletedTask;
                },
            };
        });
        builder.Services.AddAuthorization();
        builder.Services.AddUiEvents("atlas", AtlasJson.Default, e =>
        {
            e.Keyed<SessionChanged>("session-changed")
                .Keyed<PullRequestStatus>("pull-request-status", version: 2)
                .Event<LandscapeReloaded>("landscape-reloaded")
                .Presence("session-presence", of: "session-changed");
            e.Rules.Subscribe("atlas.*", "viewer", "editor");
            e.Hub.RequireTenant = false;                                                               // an application without tenants
            _events?.Invoke(e);
        });
        builder.Services.AddScoped<ITopicKeyAuthorizer, SessionAccess>();
        _services?.Invoke(builder.Services);
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapMessageHub();
        await _app.StartAsync();
    }

    public async Task Stop()
    {
        if (_app is { } app)
        {
            await app.StopAsync();
            await app.DisposeAsync();
            _app = null;
        }
    }

    /// <summary>A signed token for <paramref name="user"/> with roles and the sessions it may see (and more claims).</summary>
    public static string Token(string user, string[]? roles = null, string[]? sessions = null, params (string Type, string Value)[] more)
    {
        var claims = new Dictionary<string, object> { ["sub"] = user, ["name"] = user };
        if (roles is not null)
            claims["role"] = roles;
        if (sessions is not null)
            claims["session"] = sessions;
        foreach (var (type, value) in more)
            claims[type] = value;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims,
            Issuer = "https://idp.test",
            Audience = "atlas",
            Expires = TimeProvider.System.GetUtcNow().UtcDateTime.AddHours(1),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
    }

    /// <summary>A client with the bearer token of <paramref name="token"/>.</summary>
    public MessagePushClient Client(string token) => MessagePushClient.Connect(Hub, () => Task.FromResult<string?>(token));

    public ValueTask DisposeAsync() => new(Stop());
}
