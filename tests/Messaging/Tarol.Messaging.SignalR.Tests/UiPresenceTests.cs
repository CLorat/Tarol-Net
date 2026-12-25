using System.Diagnostics;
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

    /// <summary>
    /// A long-polling client that posts <paramref name="subscribes"/> presence subscribes and never polls again: whatever the
    /// hub sends it waits in its transport until SignalR gives the connection up.
    /// </summary>
    /// <returns>Polls again: what the hub has sent since.</returns>
    private static async Task<Func<Task<string>>> Stall(UiEventsHost host, string token, string key, int subscribes = 400)
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        using var negotiated = JsonDocument.Parse(await (await http.PostAsync(host.Hub + "/negotiate?negotiateVersion=1", null, Ct)).Content.ReadAsStringAsync(Ct));
        var url = $"{host.Hub}?id={negotiated.RootElement.GetProperty("connectionToken").GetString()}";
        (await http.GetAsync(url, Ct)).EnsureSuccessStatusCode();                                     // the first poll returns at once
        await Post("""{"protocol":"json","version":1}""" + "\u001e");
        await Post(string.Concat(Enumerable.Repeat(
            $$"""{"type":1,"target":"SubscribeKey","arguments":["{{Presence}}","{{key}}"]}""" + "\u001e", subscribes)));
        await Task.Delay(500, Ct);                                                                    // its transport is full
        return () => http.GetStringAsync(url, Ct);

        async Task Post(string frames) => (await http.PostAsync(url, new StringContent(frames), Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_client_that_does_not_read_delays_nobody_neither_on_its_key_nor_on_another()
    {
        await using var host = await UiEventsHost.Start();
        var (watcher, inbox) = await Join(host, UiEventsHost.Token("root", ["viewer", "admin"]), "s-1");
        await using var _watcher = watcher;
        await inbox.Until(m => m.Count == 2, "root");
        _ = await Stall(host, Editor("mallory", "s-1"), "s-1");
        var clock = Stopwatch.StartNew();

        var (other, others) = await Join(host, Editor("carol", "s-2"), "s-2");                        // another key
        await using var _other = other;
        await others.Until(m => m.Count > 0 && Ids(m[^1]).SequenceEqual(["carol"]), "carol in s-2");
        var (alice, _) = await Join(host, Editor("alice", "s-1"), "s-1", watch: false);               // the staller's key
        await inbox.Until(m => m.Count > 0 && Ids(m[^1]).SequenceEqual(["alice", "root"]), "alice in s-1");
        await alice.DisposeAsync();                                                                   // a disconnect is not held either
        await inbox.Until(m => m.Count > 0 && Ids(m[^1]).SequenceEqual(["root"]), "alice left s-1");

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));                                      // it was the transport's 10 to 14 s
    }

    [Fact]
    public async Task A_client_that_reads_slowly_still_gets_the_last_list()
    {
        await using var host = await UiEventsHost.Start();
        var poll = await Stall(host, Editor("slow", "s-1"), "s-1");
        for (var i = 0; i < 20; i++)
        {
            var (client, _) = await Join(host, Editor("alice", "s-1"), "s-1", watch: false);
            await client.DisposeAsync();
        }
        var (bob, _) = await Join(host, Editor("bob", "s-1"), "s-1", watch: false);
        await using var _bob = bob;

        var lists = new List<string>();
        for (var clock = Stopwatch.StartNew(); lists.Count == 0 || !lists[^1].Contains("\"bob\"", StringComparison.Ordinal);)
        {
            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
            lists.AddRange((await poll()).Split('\u001e').Where(static m => m.Contains(Presence, StringComparison.Ordinal)));
        }

        lists.Count.ShouldBeLessThan(400);                                                            // not one list for each subscribe and change
    }

    [Fact]
    public async Task Unsubscribing_the_presence_topic_ends_its_lists_and_does_not_leave_the_key()
    {
        await using var host = await UiEventsHost.Start();
        await using var root = host.Client(UiEventsHost.Token("root", ["viewer", "admin"]));
        await root.Start(Ct);
        await using var _session = await root.Subscribe(Changed, "s-1", static (_, _) => ValueTask.CompletedTask, Ct);
        var inbox = new Inbox();
        var watching = await root.Subscribe(Presence, "s-1", inbox.Add, Ct);
        await inbox.Until(m => m.Count == 1, "the current list");
        await watching.DisposeAsync();

        var (alice, theirs) = await Join(host, Editor("alice", "s-1"), "s-1");

        await using var _alice = alice;
        await theirs.Until(m => m.Count > 0 && Ids(m[^1]).SequenceEqual(["alice", "root"]), "root is still there");
        await inbox.Quiet(1);
    }

    [Fact]
    public async Task Every_watcher_gets_the_lists_in_order_and_ends_with_the_last_one_while_users_join_and_leave_at_once()
    {
        await using var host = await UiEventsHost.Start();
        var watchers = new List<(MessagePushClient Client, Inbox Inbox)>();
        for (var i = 0; i < 3; i++)
            watchers.Add(await Join(host, UiEventsHost.Token("root", ["viewer", "admin"]), "s-1"));

        await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            var (client, _) = await Join(host, Editor($"user-{i:00}", "s-1"), "s-1", watch: false);
            if (i % 2 == 0)
                await client.DisposeAsync();
            else
                lock (watchers)
                    watchers.Add((client, new Inbox()));
        }));

        string[] there = ["root", .. Enumerable.Range(0, 12).Where(static i => i % 2 == 1).Select(static i => $"user-{i:00}")];
        foreach (var (_, inbox) in watchers.Take(3))
        {
            await inbox.Until(m => m.Count > 0 && Ids(m[^1]).SequenceEqual(there), "the last list");
            inbox.Messages.Select(static m => m.Revision!.Value).ShouldBeInOrder(SortDirection.Ascending);
        }
        foreach (var (client, _) in watchers)
            await client.DisposeAsync();
    }
}
