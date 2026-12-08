using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Messaging;
using Tarol.Messaging.SignalR;
using Tarol.StronglyTypedId;

var failures = 0;

void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    if (!ok)
    {
        failures++;
    }
}

var tenant = (Id<ITenant>)Guid.Parse("0193a000-0000-7000-8000-00000000000a");
using var probe = new TcpListener(IPAddress.Loopback, 0);
probe.Start();
var port = ((IPEndPoint)probe.LocalEndpoint).Port;
probe.Stop();

var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.ClearProviders();
builder.Services.AddAuthentication("Smoke").AddScheme<AuthenticationSchemeOptions, SmokeAuthentication>("Smoke", null);
builder.Services.AddAuthorization();
builder.Services.AddTarol(SmokeJson.Default, _ => { })
    .UseInMemoryStore()
    .AddMessaging("smoke", m => m
        .UseInMemoryTransport()
        .PushToUi(o =>
        {
            o.Forward("smoke.updated");
            o.Rules.Subscribe("smoke.*").Publish("smoke.chat");
        }));
await using var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapMessageHub();
await app.StartAsync();

await using var client = MessagePushClient.Connect(new Uri($"http://127.0.0.1:{port}/tarol/messages"), configure: o =>
{
    o.Headers["X-User"] = "alice";
    o.Headers["X-Tenant"] = tenant.Value.ToString("D");
});
var received = new ConcurrentQueue<PushedMessage>();
await using var chat = await client.Subscribe("smoke.chat", (m, _) => { received.Enqueue(m); return ValueTask.CompletedTask; });
await using var updated = await client.Subscribe("smoke.updated", (m, _) => { received.Enqueue(m); return ValueTask.CompletedTask; });
await client.Start();
Check("connected and subscribed", client.State == Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Connected && client.Topics.Count == 2);

await client.Publish("smoke.chat", JsonElement.Parse("{\"text\":\"hi\"}"));
await app.Services.GetRequiredService<IMessageTransport>().Publish(new Message
{
    Id = Guid.CreateVersion7(),
    Source = "smoke",
    Type = "smoke.updated",
    Version = 1,
    Time = TimeProvider.System.GetUtcNow(),
    Tenant = tenant,
    Correlation = Id<ICorrelation>.New(),
    Data = "{\"n\":1}"u8.ToArray(),
}, default);
var waited = Stopwatch.StartNew();
while (received.Count < 2 && waited.Elapsed < TimeSpan.FromSeconds(15))
    await Task.Delay(20);
Check("a publish through the hub, stamped by the server", received.Any(m => m.Topic == "smoke.chat" && m.Sender == "alice" && m.Data.GetProperty("text").GetString() == "hi"));
Check("a message forwarded from the transport", received.Any(m => m.Topic == "smoke.updated" && m.Sender == "smoke" && m.Data.GetProperty("n").GetInt32() == 1));
var refused = false;
try
{
    await using var _ = await client.Subscribe("other.secret", static (_, _) => ValueTask.CompletedTask);
}
catch (HubException e) when (e.Message.Contains("Forbidden", StringComparison.Ordinal))
{
    refused = true;
}
Check("a refused subscribe", refused);
var stop = Stopwatch.StartNew();
await app.StopAsync();
Check("the server stops with a live client", stop.Elapsed < TimeSpan.FromSeconds(5));

// application events without an event store (messaging.md §10.1): AddUiEvents on a plain service collection, a keyed topic
using (var events = new TcpListener(IPAddress.Loopback, 0))
{
    events.Start();
    port = ((IPEndPoint)events.LocalEndpoint).Port;
    events.Stop();
}
var plain = WebApplication.CreateSlimBuilder();
plain.WebHost.UseUrls($"http://127.0.0.1:{port}");
plain.Logging.ClearProviders();
plain.Services.AddAuthentication("Smoke").AddScheme<AuthenticationSchemeOptions, SmokeAuthentication>("Smoke", null);
plain.Services.AddAuthorization();
plain.Services.AddUiEvents("smoke", SmokeJson.Default, e =>
{
    e.Keyed<SessionChanged>("session-changed").Presence("session-presence", of: "session-changed");
    e.FindingsChanged();                                                                            // smoke.findings-changed (N-10)
    e.Hub.TenantClaim = null;                                                                       // single-tenant
    e.Rules.Subscribe("smoke.*");
});
plain.Services.AddScoped<ITopicKeyAuthorizer, OwnSessionOnly>();
await using var eventsApp = plain.Build();
eventsApp.UseAuthentication();
eventsApp.UseAuthorization();
eventsApp.MapMessageHub();
await eventsApp.StartAsync();
await using var editor = MessagePushClient.Connect(new Uri($"http://127.0.0.1:{port}/tarol/messages"), configure: o => o.Headers["X-User"] = "s-1");
var changes = new ConcurrentQueue<PushedMessage>();
await editor.Start();
await using var session = await editor.Subscribe("smoke.session-changed", "s-1", (m, _) => { changes.Enqueue(m); return ValueTask.CompletedTask; });
await eventsApp.Services.GetRequiredService<IUiEvents>().Publish(new SessionChanged("s-1", 3, ["web-01"]), "s-1");
waited.Restart();
while (changes.IsEmpty && waited.Elapsed < TimeSpan.FromSeconds(15))
    await Task.Delay(20);
Check("a keyed application event, typed, with its key", changes.TryPeek(out var change) && change.Key == "s-1" && change.Sender == "smoke"
    && change.Data.Deserialize(SmokeJson.Default.SessionChanged) is { Revision: 3, Changed: ["web-01"] });
var keyRefused = false;
try
{
    await using var _ = await editor.Subscribe("smoke.session-changed", "s-2", static (_, _) => ValueTask.CompletedTask);
}
catch (HubException e) when (HubErrors.CodeOf(e.Message) == HubErrors.Forbidden)
{
    keyRefused = true;
}
Check("a key the key authorizer refuses", keyRefused);
var present = new ConcurrentQueue<PushedMessage>();
await using var presence = await editor.Subscribe("smoke.session-presence", "s-1", (m, _) => { present.Enqueue(m); return ValueTask.CompletedTask; });
waited.Restart();
while (present.IsEmpty && waited.Elapsed < TimeSpan.FromSeconds(15))
    await Task.Delay(20);
Check("presence: the current list of a key", present.TryPeek(out var list) && list.Key == "s-1"
    && list.Data.Deserialize(SignalRJson.Default.UiPresence) is { Users: [{ Id: "s-1", Name: null }] });
// findings changed (N-10): the record's source-generated JSON, and the observer the projection hosts call
var findings = new ConcurrentQueue<PushedMessage>();
await using var findingsSubscription = await editor.Subscribe("smoke.findings-changed", (m, _) => { findings.Enqueue(m); return ValueTask.CompletedTask; });
var observer = eventsApp.Services.GetServices<Tarol.Queries.IProjectionObserver>().Single();
observer.Written(new Tarol.Queries.ProjectionWritten("not-read-by-a-finding", 1, [Guid.Empty], new Tarol.Persistence.GlobalPosition(1, 1), Tarol.Queries.ProjectionState.Current));
await eventsApp.Services.GetRequiredService<IUiEvents>().Publish(new FindingsChanged());
waited.Restart();
while (findings.IsEmpty && waited.Elapsed < TimeSpan.FromSeconds(15))
    await Task.Delay(20);
await Task.Delay(200);
Check("findings changed: an empty message, and none for a projection no finding reads", findings.Count == 1 && findings.TryPeek(out var found)
    && found.Topic == "smoke.findings-changed" && found.Data.ValueKind == JsonValueKind.Object && !found.Data.EnumerateObject().Any());
await eventsApp.StopAsync();

Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : $"{failures} CHECK(S) FAILED");
return failures == 0 ? 0 : 1;

[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(SessionChanged))]
internal sealed partial class SmokeJson : JsonSerializerContext;

internal sealed record SessionChanged(string SessionId, int Revision, IReadOnlyList<string> Changed);

/// <summary>A user sees the session whose id is its name (the smoke's whole access model).</summary>
internal sealed class OwnSessionOnly : ITopicKeyAuthorizer
{
    public ValueTask<bool> Authorize(ClaimsPrincipal principal, TopicOperation operation, string topic, string key, CancellationToken cancellationToken)
        => ValueTask.FromResult(principal.FindFirst("sub")?.Value == key);
}

internal sealed class SmokeAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers["X-User"].ToString() is not { Length: > 0 } user)
            return Task.FromResult(AuthenticateResult.NoResult());
        Claim[] claims = [new("sub", user), new("tenant", Request.Headers["X-Tenant"].ToString())];
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Smoke")), "Smoke")));
    }
}
