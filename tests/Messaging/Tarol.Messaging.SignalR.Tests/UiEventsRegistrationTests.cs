using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tarol.Changes;
using Tarol.Options;

namespace Tarol.Messaging.SignalR.Tests;

/// <summary>AddUiEvents: registration checks, one hub with PushToUi, and x-tarol-topics.</summary>
public sealed class UiEventsRegistrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IServiceCollection Services() => new ServiceCollection().AddLogging();

    [Fact]
    public void Registration_refuses_bad_names_unknown_records_and_duplicates()
    {
        Should.Throw<ArgumentException>(() => Services().AddUiEvents("at.las", AtlasJson.Default, _ => { }));                 // the prefix has no '.'
        Should.Throw<ArgumentException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e.Event<LandscapeReloaded>("bad name")));
        Should.Throw<ArgumentException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e.Event<LandscapeReloaded>("x/y")));
        Should.Throw<ArgumentException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e.Event<LandscapeReloaded>(".x")));
        Should.Throw<ArgumentOutOfRangeException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e.Event<LandscapeReloaded>("x", version: 0)));
        Should.Throw<InvalidOperationException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e.Event<NotRegistered>("x")))
            .Message.ShouldContain("[JsonSerializable(typeof(NotRegistered))]");
        Should.Throw<InvalidOperationException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e.Event<LandscapeReloaded>("x").Keyed<SessionChanged>("x")));
        Should.Throw<InvalidOperationException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e.Event<LandscapeReloaded>("x").Event<LandscapeReloaded>("y")));
        Should.Throw<InvalidOperationException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e =>
        {
            e.Event<LandscapeReloaded>("x");
            e.Hub.Forward("atlas.x");                                                                         // one publisher per topic
        }));
    }

    [Fact]
    public void Presence_needs_a_keyed_topic_registered_before_and_one_per_topic()
    {
        Should.Throw<InvalidOperationException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e.Presence("session-presence", of: "session-changed")))
            .Message.ShouldContain("Keyed<T>(\"session-changed\") first");                                  // not registered (yet)
        Should.Throw<InvalidOperationException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e
            .Event<LandscapeReloaded>("landscape-reloaded").Presence("p", of: "landscape-reloaded")));            // not keyed
        Should.Throw<InvalidOperationException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e
            .Keyed<SessionChanged>("session-changed").Presence("p", of: "session-changed").Presence("q", of: "session-changed")));
        Should.Throw<InvalidOperationException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e
            .Keyed<SessionChanged>("session-changed").Presence("p", of: "session-changed").Presence("q", of: "p")));    // presence of presence
        Should.Throw<InvalidOperationException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e
            .Keyed<SessionChanged>("session-changed").Presence("session-changed", of: "session-changed")));
        Should.Throw<ArgumentException>(() => Services().AddUiEvents("atlas", AtlasJson.Default, e => e
            .Keyed<SessionChanged>("session-changed").Presence("bad name", of: "session-changed")));

        var services = Services();
        services.AddUiEvents("atlas", AtlasJson.Default, e => e.Keyed<SessionChanged>("session-changed"));
        services.AddUiEvents("atlas", AtlasJson.Default, e => e.Presence("session-presence", of: "session-changed"));  // a later call sees it
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<UiPushTopics>().Topics.ShouldContain(new UiPushTopic("atlas.session-presence")
        {
            Version = 1,
            ContractType = typeof(UiPresence),
            Event = true,
            Keyed = true,
            PresenceOf = "atlas.session-changed",
            Subscribe = false,
            Publish = false,
        });
    }

    [Fact]
    public void Two_calls_share_one_hub_and_their_events()
    {
        var services = Services();
        services.AddUiEvents("atlas", AtlasJson.Default, e => e.Event<LandscapeReloaded>("landscape-reloaded"));
        services.AddUiEvents("atlas", AtlasJson.Default, e => e.Keyed<SessionChanged>("session-changed"));

        services.Count(static d => d.ServiceType == typeof(UiPushOptions)).ShouldBe(1);
        services.Count(static d => d.ServiceType == typeof(IUiEvents)).ShouldBe(1);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<UiPushTopics>().Topics.ShouldBe([
            new UiPushTopic("atlas.landscape-reloaded") { Version = 1, ContractType = typeof(LandscapeReloaded), Event = true, Subscribe = false, Publish = false },
            new UiPushTopic("atlas.session-changed") { Version = 1, ContractType = typeof(SessionChanged), Event = true, Keyed = true, Subscribe = false, Publish = false },
        ]);
    }

    private static WebApplication App(Action<IServiceCollection> services)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthorization();
        services(builder.Services);
        return builder.Build();
    }

    [Fact]
    public async Task MapMessageHub_refuses_keyed_topics_without_a_key_authorizer()
    {
        await using var app = App(s => s.AddUiEvents("atlas", AtlasJson.Default, e => e.Keyed<SessionChanged>("session-changed")));

        Should.Throw<InvalidOperationException>(() => app.MapMessageHub()).Message.ShouldContain("ITopicKeyAuthorizer");
    }

    [Fact]
    public async Task MapMessageHub_refuses_forwarded_topics_without_PushToUi()
    {
        await using var app = App(s => s.AddUiEvents("atlas", AtlasJson.Default, e => e.Hub.Forward("billing.invoice-paid")));

        Should.Throw<InvalidOperationException>(() => app.MapMessageHub()).Message.ShouldContain("PushToUi");
    }

    [Fact]
    public async Task MapMessageHub_without_any_registration_names_both()
    {
        await using var app = App(_ => { });

        Should.Throw<InvalidOperationException>(() => app.MapMessageHub()).Message.ShouldContain("AddUiEvents");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_AddTarol_and_PushToUi_in_either_order_there_is_one_hub_with_both(bool eventsFirst)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>("Test", null);
        builder.Services.AddAuthorization();
        void Events() => builder.Services.AddUiEvents("artflow", AtlasJson.Default, e =>
        {
            e.Event<LandscapeReloaded>("catalogue-reloaded");
            e.Rules.Subscribe("artflow.catalogue-reloaded");
        });
        if (eventsFirst)
            Events();
        builder.Services.AddTarol(PushTestJson.Default, _ => { })
            .UseInMemoryStore()
            .AddMessaging("artflow", m => m
                .UseInMemoryTransport()
                .PushToUi(o =>
                {
                    o.Forward("artflow.auction-settled");
                    o.Rules.Subscribe("artflow.auction-settled");
                    o.RequireTenant = false;
                }));
        if (!eventsFirst)
            Events();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMessageHub();
        await app.StartAsync(Ct);

        app.Services.GetRequiredService<UiPushTopics>().Topics.Select(static t => (t.Name, t.Forwarded, t.Event))
            .ShouldBe([("artflow.auction-settled", true, false), ("artflow.catalogue-reloaded", false, true)]);
        await using var client = MessagePushClient.Connect(new Uri($"http://127.0.0.1:{port}/tarol/messages"), configure: o => o.Headers["X-User"] = "alice");
        var inbox = new Inbox();
        await client.Start(Ct);
        await using var _settled = await client.Subscribe("artflow.auction-settled", inbox.Add, Ct);
        await using var _reloaded = await client.Subscribe("artflow.catalogue-reloaded", inbox.Add, Ct);

        await app.Services.GetRequiredService<IMessageTransport>().Publish(PushHost.Envelope("artflow.auction-settled", Option.None), Ct);
        await app.Services.GetRequiredService<IUiEvents>().Publish(new LandscapeReloaded(1), cancellationToken: Ct);

        await inbox.Until(m => m.Count == 2, "the forwarded contract and the application event");
        inbox.Messages.Select(static m => m.Topic).Order(StringComparer.Ordinal).ShouldBe(["artflow.auction-settled", "artflow.catalogue-reloaded"]);
    }

    [Fact]
    public async Task AddUiTopics_writes_x_tarol_topics_with_keyed_topics_and_their_schemas()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, AtlasJson.Default));
        builder.Services.AddUiEvents("atlas", AtlasJson.Default, e =>
        {
            e.Keyed<SessionChanged>("session-changed").Event<LandscapeReloaded>("landscape-reloaded", version: 3)
                .Presence("session-presence", of: "session-changed");
            e.Rules.Subscribe("atlas.*", "viewer", "editor");
        });
        builder.Services.AddScoped<ITopicKeyAuthorizer, SessionAccess>();
        builder.Services.AddOpenApi(o => o.AddUiTopics());
        await using var app = builder.Build();
        app.MapOpenApi();
        app.MapMessageHub();
        await app.StartAsync(Ct);

        using var http = new HttpClient();
        var document = JsonNode.Parse(await http.GetStringAsync(new Uri($"http://127.0.0.1:{port}/openapi/v1.json"), Ct))!;

        var topics = document["x-tarol-topics"]!.AsObject();
        topics.Select(static t => t.Key).ShouldBe(["atlas.landscape-reloaded", "atlas.session-changed", "atlas.session-presence"]);
        var changed = topics["atlas.session-changed"]!;
        (changed["version"]!.GetValue<int>(), changed["keyed"]!.GetValue<bool>(), changed["subscribe"]!.GetValue<bool>(), changed["publish"]!.GetValue<bool>())
            .ShouldBe((1, true, true, false));
        changed["schema"]!["$ref"]!.GetValue<string>().ShouldBe("#/components/schemas/SessionChanged");
        document["components"]!["schemas"]!["SessionChanged"]!["properties"]!.AsObject().Select(static p => p.Key)
            .ShouldBe(["sessionId", "revision", "author", "changed"]);
        var reloaded = topics["atlas.landscape-reloaded"]!;
        reloaded["version"]!.GetValue<int>().ShouldBe(3);
        reloaded["keyed"].ShouldBeNull();                                                              // absent, not false: as the other flags
        changed["presence"].ShouldBeNull();
        var presence = topics["atlas.session-presence"]!;                                             // UiPresence's schema: AddUiEvents added its JSON
        (presence["keyed"]!.GetValue<bool>(), presence["presence"]!.GetValue<string>(), presence["publish"]!.GetValue<bool>())
            .ShouldBe((true, "atlas.session-changed", false));
        presence["schema"]!["$ref"]!.GetValue<string>().ShouldBe("#/components/schemas/UiPresence");
        document["components"]!["schemas"]!["UiPresence"]!["properties"]!["users"]!["items"]!["properties"]!.AsObject().Select(static p => p.Key)
            .ShouldBe(["id", "name"]);
    }

    [Fact]
    public void The_wire_has_the_key_of_a_keyed_event_and_none_otherwise()
    {
        var keyed = new PushedMessage("atlas.session-changed", Guid.Empty, 1, null, DateTimeOffset.UnixEpoch, "atlas", JsonElement.Parse("{}"), Key: "s-1");
        var plain = keyed with { Key = null };

        JsonSerializer.Serialize(keyed, SignalRJson.Default.PushedMessage).ShouldEndWith(",\"key\":\"s-1\"}");
        JsonSerializer.Serialize(plain, SignalRJson.Default.PushedMessage).ShouldNotContain("key");
        JsonSerializer.Deserialize("{\"topic\":\"a.b\",\"id\":\"00000000-0000-0000-0000-000000000000\",\"version\":1,\"subject\":null,\"time\":\"1970-01-01T00:00:00+00:00\",\"sender\":\"a\",\"data\":{},\"key\":\"s-1\"}",
            SignalRJson.Default.PushedMessage)!.Key.ShouldBe("s-1");
    }
}
