using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace Tarol.Messaging.SignalR.Tests;

/// <summary>
/// Presence (docs/migration/messaging.md §30): the hub lists who is subscribed to a key of a keyed topic on the topic's presence
/// topic, on join, leave and disconnect; a new subscriber gets the current list; authorized as any keyed topic.
/// </summary>
public sealed class UiPresenceTests
{
    private const string Changed = "atlas.session-changed";
    private const string Presence = "atlas.session-presence";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Editor(string user, params string[] sessions) => UiEventsHost.Token(user, ["editor"], sessions);

    private static UiPresence Of(PushedMessage message) => message.Data.Deserialize(SignalRJson.Default.UiPresence)!;

    private static string[] Ids(PushedMessage message) => [.. Of(message).Users.Select(static u => u.Id)];

    /// <summary>A client in session <paramref name="key"/> (subscribed to its changes), optionally watching its presence.</summary>
    private static async Task<(MessagePushClient Client, Inbox Presence)> Join(UiEventsHost host, string token, string key, bool watch = true)
    {
        var client = host.Client(token);
        var inbox = new Inbox();
        await client.Start(Ct);
        if (watch)
            await client.Subscribe(Presence, key, inbox.Add, Ct);
        await client.Subscribe(Changed, key, static (_, _) => ValueTask.CompletedTask, Ct);
        return (client, inbox);
    }

    private static async Task<Inbox> Watch(MessagePushClient client, string key)
    {
        var inbox = new Inbox();
        await client.Subscribe(Presence, key, inbox.Add, Ct);
        return inbox;
    }

    [Fact]
    public async Task A_watcher_gets_the_current_list_then_every_join_with_names_sorted_by_id()
    {
        await using var host = await UiEventsHost.Start();
        var (bob, _) = await Join(host, Editor("bob", "s-1"), "s-1", watch: false);
        await using var _bob = bob;
        await using var alice = host.Client(Editor("alice", "s-1"));
        await alice.Start(Ct);

        var inbox = await Watch(alice, "s-1");
        await inbox.Until(m => m.Count == 1, "the current list");
        Ids(inbox.Messages[0]).ShouldBe(["bob"]);                                                   // watching is not being in it
        await alice.Subscribe(Changed, "s-1", static (_, _) => ValueTask.CompletedTask, Ct);

        await inbox.Until(m => m.Count == 2, "alice joined");
        var message = inbox.Messages[1];
        (message.Topic, message.Key, message.Sender, message.Subject, message.Version).ShouldBe((Presence, "s-1", "atlas", null, 1));
        Of(message).Users.ShouldBe([new UiPresenceUser("alice", "alice"), new UiPresenceUser("bob", "bob")]);
        message.Revision!.Value.ShouldBeGreaterThan(inbox.Messages[0].Revision!.Value);
    }

    [Fact]
    public async Task A_user_with_two_connections_is_listed_once_until_its_last_one_leaves()
    {
        await using var host = await UiEventsHost.Start();
        var (watcher, inbox) = await Join(host, UiEventsHost.Token("root", ["viewer", "admin"]), "s-1");
        await using var _watcher = watcher;
        await inbox.Until(m => m.Count == 2, "empty, then root");
        var (tab1, _) = await Join(host, Editor("alice", "s-1"), "s-1", watch: false);
        await using var _tab1 = tab1;
        await inbox.Until(m => m.Count == 3, "alice joined");
        var (tab2, _) = await Join(host, Editor("alice", "s-1"), "s-1", watch: false);

        await inbox.Quiet(3);                                                                         // the second tab changes nothing
        await tab2.DisposeAsync();
        await inbox.Quiet(3);
        await tab1.Stop(Ct);                                                                          // the last tab: a disconnect

        await inbox.Until(m => m.Count == 4, "alice left");
        Ids(inbox.Messages[3]).ShouldBe(["root"]);
        inbox.Messages.Select(static m => m.Revision!.Value).ShouldBeInOrder(SortDirection.Ascending);
    }

    [Fact]
    public async Task Unsubscribing_the_topics_key_leaves_and_another_key_hears_nothing()
    {
        await using var host = await UiEventsHost.Start();
        var (watcher, inbox1) = await Join(host, UiEventsHost.Token("root", ["viewer", "admin"]), "s-1", watch: true);
        await using var _watcher = watcher;
        var inbox2 = await Watch(watcher, "s-2");
        await inbox1.Until(m => m.Count == 2, "s-1: empty, then root");
        await inbox2.Until(m => m.Count == 1, "s-2: empty");
        Ids(inbox2.Messages[0]).ShouldBeEmpty();
        await using var alice = host.Client(Editor("alice", "s-1"));
        await alice.Start(Ct);
        var session = await alice.Subscribe(Changed, "s-1", static (_, _) => ValueTask.CompletedTask, Ct);
        await inbox1.Until(m => m.Count == 3, "alice joined s-1");

        await session.DisposeAsync();                                                                 // UnsubscribeKey

        await inbox1.Until(m => m.Count == 4, "alice left s-1");
        Ids(inbox1.Messages[3]).ShouldBe(["root"]);
        await inbox2.Quiet(1);
    }

    [Fact]
    public async Task Presence_is_authorized_as_its_keyed_topic()
    {
        await using var host = await UiEventsHost.Start();
        await using var mallory = host.Client(Editor("mallory", "s-9"));
        await mallory.Start(Ct);

        var refused = await Should.ThrowAsync<HubException>(() => mallory.Subscribe(Presence, "s-1", static (_, _) => ValueTask.CompletedTask, Ct));
        HubErrors.CodeOf(refused.Message).ShouldBe(HubErrors.Forbidden);
        var keyless = await Should.ThrowAsync<HubException>(() => mallory.Subscribe(Presence, static (_, _) => ValueTask.CompletedTask, Ct));
        HubErrors.CodeOf(keyless.Message).ShouldBe(HubErrors.Key);
        await Should.ThrowAsync<HubException>(() => mallory.Subscribe(Changed, "s-1", static (_, _) => ValueTask.CompletedTask, Ct));
        await using var root = host.Client(UiEventsHost.Token("root", ["viewer", "admin"]));
        await root.Start(Ct);
        var inbox = await Watch(root, "s-1");
        await inbox.Until(m => m.Count == 1, "the list");
        Ids(inbox.Messages[0]).ShouldBeEmpty();                                                       // a refused subscribe does not join
    }

    [Fact]
    public async Task Neither_a_client_nor_the_application_publishes_presence()
    {
        await using var host = await UiEventsHost.Start(events: e => e.Rules.Publish("atlas.*", "editor"));
        await using var alice = host.Client(Editor("alice", "s-1"));
        await alice.Start(Ct);

        var refused = await Should.ThrowAsync<HubException>(() => alice.Publish(Presence, JsonElement.Parse("""{"users":[]}"""), Ct));
        HubErrors.CodeOf(refused.Message).ShouldBe(HubErrors.Forbidden);
        Should.Throw<InvalidOperationException>(() => host.Events.Publish(new UiPresence([]), "s-1", cancellationToken: Ct))
            .Message.ShouldContain("hub publishes presence");
    }

    [Fact]
    public async Task After_a_server_restart_the_replayed_subscriptions_join_again()
    {
        await using var host = await UiEventsHost.Start();
        var (alice, inbox) = await Join(host, Editor("alice", "s-1"), "s-1");
        await using var _alice = alice;
        await inbox.Until(m => m.Count == 2 && Ids(m[^1]).SequenceEqual(["alice"]), "alice in s-1");

        await host.Stop();
        await host.Restart();                                                                         // a new tracker: nobody is there

        await inbox.Until(m => m.Count > 2 && Ids(m[^1]).SequenceEqual(["alice"]), "alice in s-1 again", seconds: 60);
    }

    [Fact]
    public async Task A_caller_without_an_id_is_not_listed()
    {
        await using var host = await UiEventsHost.Start();
        var (watcher, inbox) = await Join(host, UiEventsHost.Token("root", ["viewer", "admin"]), "s-1");
        await using var _watcher = watcher;
        await inbox.Until(m => m.Count == 2, "root");
        host.Services.GetRequiredService<UiPushOptions>().SubjectClaim = "oid";                      // no token has it, nor NameIdentifier (MapInboundClaims = false)
        var (anonymous, _) = await Join(host, Editor("nobody", "s-1"), "s-1", watch: false);
        await using var _anonymous = anonymous;

        await inbox.Quiet(2);
    }
}
