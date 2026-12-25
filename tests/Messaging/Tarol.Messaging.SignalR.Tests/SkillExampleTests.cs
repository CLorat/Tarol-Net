using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tarol.Changes;

namespace Tarol.Messaging.SignalR.Tests;

/// <summary>The examples of skills/tarol-messaging-signalr/SKILL.md, verbatim (all three blocks).</summary>
public sealed class SkillExampleTests
{
    [Fact]
    public async Task The_skill_example_pushes_a_forwarded_message_to_the_client()
    {
        var tenantA = PushHost.TenantA;
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var baseUrl = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        probe.Stop();
        var token = $"alice@{tenantA.Value:D}";
        var cancellationToken = TestContext.Current.CancellationToken;
        var shown = new ConcurrentQueue<System.Text.Json.JsonElement>();
        void Show(System.Text.Json.JsonElement data) => shown.Enqueue(data);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>("Test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddTarol(PushTestJson.Default, _ => { })
            .UseInMemoryStore()
            .AddMessaging("artflow", m => m
                .Trust("billing", t => t.Tenants(tenantA))
                .UseInMemoryTransport()
                .PushToUi(o =>
                {
                    o.Forward("artflow.auction-settled");
                    o.Rules.Subscribe("artflow.*").Publish("artflow.chat", role: "member");
                }));
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMessageHub();

        app.Urls.Add(baseUrl);
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var running = app;

        await using var push = MessagePushClient.Connect(new Uri(baseUrl + "/tarol/messages"), () => Task.FromResult<string?>(token));
        await using var settled = await push.Subscribe("artflow.auction-settled", (m, ct) => { Show(m.Data); return ValueTask.CompletedTask; }, cancellationToken);
        await push.Start(cancellationToken);

        await app.Services.GetRequiredService<IMessageTransport>().Publish(PushHost.Envelope("artflow.auction-settled", tenantA), TestContext.Current.CancellationToken);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (shown.IsEmpty && waited.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(20, TestContext.Current.CancellationToken);
        shown.ShouldHaveSingleItem().GetProperty("price").GetInt32().ShouldBe(150);
    }

    [Fact]
    public async Task The_skill_example_of_application_events_reaches_the_session()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var baseUrl = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        probe.Stop();
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionId = "s-1";
        var shown = new ConcurrentQueue<System.Text.Json.JsonElement>();
        void Show(System.Text.Json.JsonElement data) => shown.Enqueue(data);
        var users = new ConcurrentQueue<IReadOnlyList<UiPresenceUser>>();
        void ShowUsers(IReadOnlyList<UiPresenceUser> list) => users.Enqueue(list);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>("Test", null);
        builder.Services.AddAuthorization();

        builder.Services.AddUiEvents("atlas", AtlasJson.Default, e =>
        {
            e.Keyed<SessionChanged>("session-changed").Event<LandscapeReloaded>("landscape-reloaded")
             .Presence("session-presence", of: "session-changed");
            e.Rules.Subscribe("atlas.*", "viewer", "editor");
            e.Hub.RequireTenant = false;                           // this application has no tenants
        });
        builder.Services.AddScoped<ITopicKeyAuthorizer, SessionAccess>();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMessageHub();
        app.Urls.Add(baseUrl);
        await app.StartAsync(cancellationToken);
        await using var running = app;
        await using var push = MessagePushClient.Connect(new Uri(baseUrl + "/tarol/messages"), configure: o =>
        {
            o.Headers["X-User"] = "alice";
            o.Headers["X-Roles"] = "editor,admin";
        });
        await push.Start(cancellationToken);
        var events = app.Services.GetRequiredService<IUiEvents>();

        await using var session = await push.Subscribe("atlas.session-changed", sessionId, (m, ct) => { Show(m.Data); return ValueTask.CompletedTask; }, cancellationToken);
        await using var who = await push.Subscribe("atlas.session-presence", sessionId,
            (m, ct) => { ShowUsers(m.Data.Deserialize(SignalRJson.Default.UiPresence)!.Users); return ValueTask.CompletedTask; }, cancellationToken);
        await events.Publish(new SessionChanged(sessionId, 8, "alice", ["web-01"]), key: sessionId, cancellationToken: cancellationToken);

        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (shown.IsEmpty && waited.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(20, cancellationToken);
        shown.ShouldHaveSingleItem().GetProperty("revision").GetInt32().ShouldBe(8);
        while (!users.Any(static l => l.Count == 1) && waited.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(20, cancellationToken);
        users.Last().Select(static u => u.Id).ShouldBe(["alice"]);
    }
}
