using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Kernel;
using Tarol.StronglyTypedId;

namespace Tarol.Messaging.SignalR.Tests;

/// <summary>
/// Application events to UI clients without an event store (docs/migration/messaging.md §22): AddUiEvents on a plain service
/// collection, IUiEvents in-process to the hub, keyed topics, the key authorizer, real JwtBearer tokens without a tenant.
/// </summary>
public sealed class UiEventsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan ReconnectCap = TimeSpan.FromSeconds(60);

    private static string Editor(string user, params string[] sessions) => UiEventsHost.Token(user, ["editor"], sessions);

    private static async Task<(MessagePushClient Client, Inbox Inbox)> Keyed(UiEventsHost host, string token, string topic, string key)
    {
        var client = host.Client(token);
        var inbox = new Inbox();
        await client.Start(Ct);
        await client.Subscribe(topic, key, inbox.Add, Ct);
        return (client, inbox);
    }

    private static SessionChanged Change(string session, int revision = 7) => new(session, revision, "alice", ["web-01", "db-01"]);

    [Fact]
    public async Task A_keyed_event_reaches_the_subscribers_of_its_key_and_no_other_key()
    {
        await using var host = await UiEventsHost.Start();
        var (alice, inboxA) = await Keyed(host, Editor("alice", "s-1"), "atlas.session-changed", "s-1");
        var (bob, inboxB) = await Keyed(host, Editor("bob", "s-1", "s-2"), "atlas.session-changed", "s-2");
        await using var _a = alice;
        await using var _b = bob;

        // a raw connection receives whatever the server sends it (MessagePushClient would drop another key's message itself)
        await using var raw = new HubConnectionBuilder()
            .WithUrl(host.Hub, o => o.AccessTokenProvider = () => Task.FromResult<string?>(Editor("carol", "s-2")))
            .AddJsonProtocol(static o => o.PayloadSerializerOptions.TypeInfoResolverChain.Insert(0, SignalRJson.Default))
            .Build();
        var rawInbox = new Inbox();
        using var _on = raw.On<PushedMessage>(MessageHub.MessageMethod, m => rawInbox.Add(m, Ct).AsTask());
        await raw.StartAsync(Ct);
        await raw.InvokeAsync(nameof(MessageHub.SubscribeKey), "atlas.session-changed", "s-2", Ct);

        await host.Events.Publish(Change("s-1"), key: "s-1", cancellationToken: Ct);

        await inboxA.Until(m => m.Count == 1, "alice's copy of s-1");
        await inboxB.Quiet(0);                                                                       // another key of the same topic
        await rawInbox.Quiet(0);                                                                     // not even sent to it
    }

    [Fact]
    public async Task The_payload_round_trips_typed_with_the_application_as_sender_and_the_key()
    {
        await using var host = await UiEventsHost.Start();
        var (client, inbox) = await Keyed(host, Editor("alice", "s-1"), "atlas.session-changed", "s-1");
        await using var _client = client;
        var sent = Change("s-1", revision: 42);
        var before = TimeProvider.System.GetUtcNow().AddSeconds(-1);

        await host.Events.Publish(sent, "s-1", cancellationToken: Ct);

        await inbox.Until(m => m.Count == 1, "the event");
        var message = inbox.Messages[0];
        (message.Topic, message.Version, message.Sender, message.Key, message.Subject).ShouldBe(("atlas.session-changed", 1, "atlas", "s-1", null));
        (message.Revision, message.Position).ShouldBe((null, null));
        message.Id.Version.ShouldBe(7);                                                              // UUIDv7
        message.Time.ShouldBeGreaterThan(before);
        var received = message.Data.Deserialize(AtlasJson.Default.SessionChanged)!;
        (received.SessionId, received.Revision, received.Author).ShouldBe((sent.SessionId, 42, "alice"));
        received.Changed.ShouldBe(["web-01", "db-01"]);
        message.Data.TryGetProperty("sessionId", out _).ShouldBeTrue();                               // the application's JSON naming
    }

    [Fact]
    public async Task The_registered_version_is_the_messages_version()
    {
        await using var host = await UiEventsHost.Start();
        var (client, inbox) = await Keyed(host, Editor("alice", "s-1"), "atlas.pull-request-status", "s-1");
        await using var _client = client;

        await host.Events.Publish(new PullRequestStatus("s-1", "open", new Uri("https://dev.example/pr/1")), "s-1", cancellationToken: Ct);

        await inbox.Until(m => m.Count == 1, "the status");
        inbox.Messages[0].Version.ShouldBe(2);
    }

    [Fact]
    public async Task A_user_the_key_authorizer_refuses_is_refused_and_keeps_no_handler()
    {
        await using var host = await UiEventsHost.Start();
        await using var mallory = host.Client(Editor("mallory", "s-9"));                             // an editor, but not of s-1
        await mallory.Start(Ct);
        var inbox = new Inbox();

        var refused = await Should.ThrowAsync<HubException>(() => mallory.Subscribe("atlas.session-changed", "s-1", inbox.Add, Ct));
        HubErrors.CodeOf(refused.Message).ShouldBe(HubErrors.Forbidden);
        mallory.Topics.ShouldBeEmpty();
        await host.Events.Publish(Change("s-1"), "s-1", cancellationToken: Ct);
        await inbox.Quiet(0);
    }

    [Fact]
    public async Task A_user_without_a_role_of_the_rules_is_refused_before_the_key_is_asked()
    {
        await using var host = await UiEventsHost.Start();
        await using var guest = host.Client(UiEventsHost.Token("guest", ["guest"], ["s-1"]));       // may see s-1, but no viewer or editor
        await guest.Start(Ct);
        var calls = SessionAccess.CallsOf("guest");

        var refused = await Should.ThrowAsync<HubException>(() => guest.Subscribe("atlas.session-changed", "s-1", (_, _) => ValueTask.CompletedTask, Ct));

        HubErrors.CodeOf(refused.Message).ShouldBe(HubErrors.Forbidden);
        SessionAccess.CallsOf("guest").ShouldBe(calls);
    }

    [Fact]
    public async Task An_unauthenticated_client_cannot_connect()
    {
        await using var host = await UiEventsHost.Start();
        await using var anonymous = MessagePushClient.Connect(host.Hub);

        await Should.ThrowAsync<HttpRequestException>(() => anonymous.Start(Ct));                     // [Authorize]: 401 on negotiate
        await anonymous.Stop(Ct);
    }

    [Fact]
    public async Task A_keyed_topic_needs_a_key_and_an_unkeyed_topic_takes_none()
    {
        await using var host = await UiEventsHost.Start();
        await using var client = host.Client(UiEventsHost.Token("root", ["viewer", "admin"]));
        await client.Start(Ct);

        var noKey = await Should.ThrowAsync<HubException>(() => client.Subscribe("atlas.session-changed", (_, _) => ValueTask.CompletedTask, Ct));
        var aKey = await Should.ThrowAsync<HubException>(() => client.Subscribe("atlas.landscape-reloaded", "s-1", (_, _) => ValueTask.CompletedTask, Ct));
        var badKey = await Should.ThrowAsync<HubException>(() => client.Subscribe("atlas.session-changed", "a\nb", (_, _) => ValueTask.CompletedTask, Ct));

        HubErrors.CodeOf(noKey.Message).ShouldBe(HubErrors.Key);
        HubErrors.CodeOf(aKey.Message).ShouldBe(HubErrors.Key);
        HubErrors.CodeOf(badKey.Message).ShouldBe(HubErrors.Key);
        client.Topics.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unkeyed_event_reaches_every_subscriber()
    {
        await using var host = await UiEventsHost.Start();
        await using var viewer = host.Client(UiEventsHost.Token("vera", ["viewer"]));
        var inbox = new Inbox();
        await viewer.Start(Ct);
        await using var _h = await viewer.Subscribe("atlas.landscape-reloaded", inbox.Add, Ct);

        await host.Events.Publish(new LandscapeReloaded(3), cancellationToken: Ct);

        await inbox.Until(m => m.Count == 1, "the reload");
        inbox.Messages[0].Key.ShouldBeNull();
    }

    [Fact]
    public async Task A_client_cannot_publish_an_application_event_even_when_a_rule_lets_it_publish_the_topic()
    {
        await using var host = await UiEventsHost.Start(events: e => e.Rules.Publish("atlas.*"));
        await using var client = host.Client(Editor("mallory", "s-1"));
        var inbox = new Inbox();
        await client.Start(Ct);
        await using var _h = await client.Subscribe("atlas.landscape-reloaded", inbox.Add, Ct);

        var refused = await Should.ThrowAsync<HubException>(() => client.Publish("atlas.landscape-reloaded", JsonElement.Parse("{\"revision\":1}"), Ct));

        HubErrors.CodeOf(refused.Message).ShouldBe(HubErrors.Forbidden);
        await inbox.Quiet(0);
    }

    [Fact]
    public async Task Disposing_the_last_handler_of_a_key_unsubscribes_that_key_only()
    {
        await using var host = await UiEventsHost.Start();
        await using var client = host.Client(Editor("alice", "s-1", "s-2"));
        await client.Start(Ct);
        var one = new Inbox();
        var two = new Inbox();
        var handleOne = await client.Subscribe("atlas.session-changed", "s-1", one.Add, Ct);
        await using var _two = await client.Subscribe("atlas.session-changed", "s-2", two.Add, Ct);

        await handleOne.DisposeAsync();
        await host.Events.Publish(Change("s-1"), "s-1", cancellationToken: Ct);
        await host.Events.Publish(Change("s-2"), "s-2", cancellationToken: Ct);

        await two.Until(m => m.Count == 1, "s-2 still subscribed");
        await one.Quiet(0);
        client.Topics.ShouldBe(["atlas.session-changed"]);
    }

    [Fact]
    public async Task After_a_reconnect_the_keyed_subscriptions_are_replayed()
    {
        await using var host = await UiEventsHost.Start();
        var (client, inbox) = await Keyed(host, Editor("alice", "s-1"), "atlas.session-changed", "s-1");
        await using var _client = client;

        await host.Stop();
        await host.Restart();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (client.State != HubConnectionState.Connected && waited.Elapsed < ReconnectCap)
            await Task.Delay(50, Ct);
        client.State.ShouldBe(HubConnectionState.Connected);
        // the replay runs on Reconnected; publish until one arrives (bounded), as PushTests.Replayed
        while (inbox.Messages.Count == 0)
        {
            if (waited.Elapsed > ReconnectCap)
                throw new TimeoutException("the keyed subscription was not replayed");
            await host.Events.Publish(Change("s-1", revision: 8), "s-1", cancellationToken: Ct);
            await Task.Delay(200, Ct);
        }
        inbox.Messages[0].Key.ShouldBe("s-1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task A_tenant_claim_scopes_the_group_and_none_or_the_empty_id_is_the_single_tenant_group(string? none)
    {
        var tenant = (Id<ITenant>)Guid.Parse("0193a000-0000-7000-8000-00000000000a");
        await using var host = await UiEventsHost.Start();
        await using var single = host.Client(none is null ? UiEventsHost.Token("vera", ["viewer"]) : UiEventsHost.Token("vera", ["viewer"], null, ("tenant", none)));
        await using var tenanted = host.Client(UiEventsHost.Token("tom", ["viewer"], null, ("tenant", tenant.Value.ToString("D"))));
        var singleInbox = new Inbox();
        var tenantInbox = new Inbox();
        await single.Start(Ct);
        await tenanted.Start(Ct);
        await using var _s = await single.Subscribe("atlas.landscape-reloaded", singleInbox.Add, Ct);
        await using var _t = await tenanted.Subscribe("atlas.landscape-reloaded", tenantInbox.Add, Ct);

        await host.Events.Publish(new LandscapeReloaded(1), tenant: tenant, cancellationToken: Ct);
        await tenantInbox.Until(m => m.Count == 1, "the tenant's copy");
        await singleInbox.Quiet(0);

        await host.Events.Publish(new LandscapeReloaded(2), cancellationToken: Ct);
        await singleInbox.Until(m => m.Count == 1, "the copy without a tenant");
        await tenantInbox.Quiet(1);
    }

    [Fact]
    public async Task Without_a_tenant_claim_type_a_foreign_tenant_claim_is_ignored()
    {
        await using var strict = await UiEventsHost.Start();
        await using var lenient = await UiEventsHost.Start(events: e => e.Hub.TenantClaim = null);
        var token = UiEventsHost.Token("vera", ["viewer"], null, ("tenant", "contoso"));               // an identity provider's own "tenant"

        await using var refusedClient = strict.Client(token);
        await refusedClient.Start(Ct);
        var refused = await Should.ThrowAsync<HubException>(() => refusedClient.Subscribe("atlas.landscape-reloaded", (_, _) => ValueTask.CompletedTask, Ct));
        HubErrors.CodeOf(refused.Message).ShouldBe(HubErrors.Tenant);

        await using var client = lenient.Client(token);
        var inbox = new Inbox();
        await client.Start(Ct);
        await using var _h = await client.Subscribe("atlas.landscape-reloaded", inbox.Add, Ct);
        await lenient.Events.Publish(new LandscapeReloaded(1), cancellationToken: Ct);
        await inbox.Until(m => m.Count == 1, "the event in the single-tenant group");
    }

    [Fact]
    public async Task Every_registered_key_authorizer_must_allow()
    {
        await using var host = await UiEventsHost.Start(services: s => s.AddSingleton<ITopicKeyAuthorizer>(new Nobody()));
        await using var client = host.Client(Editor("alice", "s-1"));
        await client.Start(Ct);

        var refused = await Should.ThrowAsync<HubException>(() => client.Subscribe("atlas.session-changed", "s-1", (_, _) => ValueTask.CompletedTask, Ct));

        HubErrors.CodeOf(refused.Message).ShouldBe(HubErrors.Forbidden);
    }

    private sealed class Nobody : ITopicKeyAuthorizer
    {
        public ValueTask<bool> Authorize(System.Security.Claims.ClaimsPrincipal principal, TopicOperation operation, string topic, string key, CancellationToken cancellationToken)
            => ValueTask.FromResult(false);
    }

    [Fact]
    public async Task Publishing_checks_the_record_and_the_key()
    {
        await using var host = await UiEventsHost.Start();
        var events = host.Events;

        await Should.ThrowAsync<InvalidOperationException>(() => events.Publish(new NotRegistered(1), cancellationToken: Ct));
        await Should.ThrowAsync<ArgumentException>(() => events.Publish(Change("s-1"), cancellationToken: Ct));                  // keyed, no key
        await Should.ThrowAsync<ArgumentException>(() => events.Publish(Change("s-1"), "", cancellationToken: Ct));
        await Should.ThrowAsync<ArgumentException>(() => events.Publish(Change("s-1"), new string('k', 201), cancellationToken: Ct));
        await Should.ThrowAsync<ArgumentException>(() => events.Publish(new LandscapeReloaded(1), "s-1", cancellationToken: Ct)); // not keyed
    }
}
