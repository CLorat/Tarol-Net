---
name: tarol-messaging-signalr
description: >-
  Use when a Tarol app pushes messages to browsers or .NET clients over SignalR, or a client listens: PushToUi
  (UiPushOptions: Forward, Rules, Name, HubPath, TenantClaim, RequireTenant, Tenant, SubjectClaim), MapMessageHub, MessageHub
  (Subscribe, Unsubscribe, Publish, Group), ITopicAuthorizer, TopicRules, PushedMessage, SignalRJson, HubConnections,
  UiPushTopics (x-tarol-topics in the OpenAPI document), MessagePushClient (Connect, Start, Subscribe, Publish, Stop), and
  application events without an event store: AddUiEvents (Event, Keyed, Presence), IUiEvents.Publish,
  ITopicKeyAuthorizer, SubscribeKey, UiPresence, AddUiTopics, FindingsChanged. Do not write your own hub, a typed hub, a backplane relay, or a client reconnect loop; do not
  decompile or web-search.
---
# Tarol.Messaging.SignalR

## Rules

1. **Register on the messaging builder**: `AddMessaging("<app>", m => m.….PushToUi(o => { o.Forward(…); o.Rules.…; }))`,
   then `app.UseAuthentication(); app.UseAuthorization(); app.MapMessageHub();`. Authentication is the app's own.
2. **Forward contracts, not domain events**: `o.Forward("artflow.auction-settled")` forwards what the transport carries;
   publish it first (`[Publishes<T>]`). List every contract: a pattern throws (only `Rules` take `artflow.*`). Other systems' contracts need `.Trust(source, …)`.
3. **Nothing is allowed by default**: `o.Rules.Subscribe(topicOrPrefix*, role?)`, `o.Rules.Publish(…)`, or register an
   `ITopicAuthorizer` in DI before `PushToUi`.
4. **Tenants come from the principal** (`tenant` claim, or `o.Tenant = value => …` to map an organisation id): a client
   reaches only `<its tenant>/<topic>`. A missing claim, or one that does not map, is `HubException("Auth.Tenant: …")`.
5. **The server stamps the sender**: `PushedMessage.Sender` is the caller's `sub` for a client publish, the source system
   for a forwarded message.
6. **Revision and position of a forwarded message**: `PushedMessage.Version` is the *contract* version. `Revision` is the
   stream version after the event (a view's `ETag` `"n"` of `Subject`): skip a message with `Revision <=` the one you hold.
   `Position` (`<tx>.<pos>`) goes into `Tarol-Read-After` when a list is re-read after the push. `null` = unknown, never 0.
7. **The .NET client**: `MessagePushClient.Connect(hubUri, accessToken)`, `Subscribe` (any time, before or after `Start`),
   dispose the returned handle to stop one handler, `Start`. It reconnects forever and replays the subscriptions.
8. **Topics in the OpenAPI document**: with `AddOpenApi(o => o.AddTarolEndpoints())`, `x-tarol-topics` lists every
   forwarded topic and every exact rule topic as `{version?, stream?, schema?, subscribe?, publish?}`; version, schema
   (`$ref` to the contract record) and stream come from `[Publishes<T>]` (`GeneratedPublications.Set` given to
   `WithOutboxRows` or `Publish`). No extra call; with your own `ITopicAuthorizer`, `subscribe`/`publish` are absent.
9. **Application events, no store needed**: `services.AddUiEvents("<app>", AppJson.Default, e => e.Event<T>("name") /
   e.Keyed<T>("name"))` on any app (no `AddTarol`); publish with the injected `IUiEvents.Publish(data, key?, tenant?)`. Every
   record must be in the JSON context. With `PushToUi` too, both share one hub and one set of rules (`e.Rules` = `o.Rules`).
10. **Keyed topics** (one resource each, e.g. an edit session): clients subscribe per key (`MessagePushClient.Subscribe(topic,
   key, handler)`, hub `SubscribeKey`); the topic's rules decide first, then every `ITopicKeyAuthorizer` registered in DI must
   allow. Register one, or `MapMessageHub` throws. `PushedMessage.Key` carries the key; `Subject` stays `null`.
   **Presence** `e.Presence("session-presence", of: "session-changed")`: subscribed to the keyed topic's key = present;
   a presence subscriber gets the whole `UiPresence` list now and on each join/leave (show the last, a slow client skips some; tabs count once).
11. **Apps without tenants** set `RequireTenant = false` (`e.Hub.RequireTenant` with `AddUiEvents`): no `tenant` claim → group
   `-/…`, `Publish` without `tenant`. Set `TenantClaim = null` instead when the identity provider sends a `tenant` claim of its own meaning.
12. **x-tarol-topics without generated entries**: `AddOpenApi(o => o.AddUiTopics())` (generated into the app when it references
   `Microsoft.AspNetCore.OpenApi`; in the assembly's namespace); add the records' context to `ConfigureHttpJsonOptions`.
13. **Findings changed**: `e.FindingsChanged()` pushes an empty `FindingsChanged` on `<app>.findings-changed` per tenant when a
   projection a `FindingRule` reads wrote rows in this process (≤ 1/s per tenant, `position` for `Tarol-Read-After`); clients
   re-read `/findings`. Clock-only findings send nothing: keep a timer (skill tarol-findings).
14. **Native AOT** needs `Microsoft.AspNetCore.SignalR.Hub.IsCustomAwaitableSupported=false` in the app
   (`RuntimeHostConfigurationOption`).

## Example

```csharp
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
```

A .NET client:

```csharp
await using var push = MessagePushClient.Connect(new Uri(baseUrl + "/tarol/messages"), () => Task.FromResult<string?>(token));
await using var settled = await push.Subscribe("artflow.auction-settled", (m, ct) => { Show(m.Data); return ValueTask.CompletedTask; }, cancellationToken);
await push.Start(cancellationToken);
```

Application events (no store):

```csharp
builder.Services.AddUiEvents("atlas", AtlasJson.Default, e =>
{
    e.Keyed<SessionChanged>("session-changed").Event<LandscapeReloaded>("landscape-reloaded")
     .Presence("session-presence", of: "session-changed");
    e.Rules.Subscribe("atlas.*", "viewer", "editor");
    e.Hub.RequireTenant = false;                           // this application has no tenants
});
builder.Services.AddScoped<ITopicKeyAuthorizer, SessionAccess>();
// later, in the app:
await events.Publish(new SessionChanged(sessionId, 8, "alice", ["web-01"]), key: sessionId, cancellationToken: cancellationToken);
// a client of the session (it is present), and who else is:
await using var session = await push.Subscribe("atlas.session-changed", sessionId, (m, ct) => { Show(m.Data); return ValueTask.CompletedTask; }, cancellationToken);
await using var who = await push.Subscribe("atlas.session-presence", sessionId,
    (m, ct) => { ShowUsers(m.Data.Deserialize(SignalRJson.Default.UiPresence)!.Users); return ValueTask.CompletedTask; }, cancellationToken);
```

## Common mistakes

| Mistake | What you get |
|---|---|
| no rule for a topic | `HubException("Hub.Forbidden: Subscribe …")`; the client keeps no handler |
| a token without a `tenant` claim | `HubException("Auth.Tenant: …")` on every subscribe; warning 11406 names the remedy |
| `o.Forward("artflow.*")` | `ArgumentException`: list the contracts |
| a message published on another topic than its `ce-type` | dropped, log 11402 |
| a topic without a system prefix | `HubException("Hub.Topic: …")` |
| matching the free text of a refusal | read the code: `HubErrors.CodeOf(e.Message)` is `HubErrors.Forbidden`, `Topic` or `Tenant` |
| `MapMessageHub()` without `PushToUi` | `InvalidOperationException` at startup |
| forgetting the AOT feature switch | IL2026/IL3050 at publish (`DefaultHubDispatcher`) |
| a forwarded topic without `version`/`schema` in `x-tarol-topics` | its `[Publishes<T>]` set is not given to `WithOutboxRows`/`Publish` in this app |
| one forwarder name on several web nodes | each message reaches the clients of one node only |
| comparing `Version` with a view's `ETag` | always 1 (the contract version); compare `Revision` |
| re-reading a list right after a push without `Tarol-Read-After: <Position>` | the old row (the projection lags the outbox) |
| `Subscribe(topic)` on a keyed topic, or a key on another topic | `HubException("Hub.Key: …")` |
| keyed topics without an `ITopicKeyAuthorizer` | `InvalidOperationException` at `MapMessageHub` (every key would be refused) |
| `Publish` of a keyed event without a key, or of an unregistered record | `ArgumentException` / `InvalidOperationException` |
| a client publishing an application event | `Hub.Forbidden`, whatever the rules: the server owns its events |
| the session id in the topic name (`atlas.session.<id>`) | no rule, no schema per id: use a keyed topic |
| `Presence(…, of:)` before its `Keyed<T>`, or of an unkeyed topic | `InvalidOperationException` |
| expecting a presence watcher to be listed | it is not: subscribe to the tracked topic's key too |

## AOT

Hub arguments and messages use the source-generated `SignalRJson`; server and client publish with 0 IL warnings (with the
feature switch above).
