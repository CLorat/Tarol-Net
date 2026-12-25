# Tarol.Messaging.SignalR

The UI push of [Tarol.Messaging](https://github.com/CLorat/Tarol-Net): messages between systems, and an application's own
events (no event store needed), reach browsers and apps over SignalR, per tenant, topic and key, with an authenticated hub that authorizes every subscribe and publish. Also a .NET
client that survives reconnects. Native-AOT ready (server and client).

## Install

```bash
dotnet add package Tarol.Messaging.SignalR      # brings Tarol.Messaging and the SignalR .NET client; the server is ASP.NET Core
```

## 30 seconds

```csharp
builder.Services.AddAuthentication().AddJwtBearer(o => o.MapInboundClaims = false);   // or AddZitadel (Tarol.Security.Zitadel)
builder.Services.AddAuthorization();
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>())
    .UseNpgsqlStore(connectionString)
    .AddMessaging("artflow", m => m
        .Trust("billing", t => t.AnyTenant())
        .UseNats(builder.Configuration.GetConnectionString("nats")!)
        .PushToUi(o =>
        {
            o.Forward("artflow.auction-settled", "billing.invoice-paid");      // contracts forwarded to the UI
            o.Rules.Subscribe("artflow.*").Subscribe("billing.invoice-paid").Publish("artflow.chat", role: "member");
        }));

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapMessageHub();                                               // /tarol/messages
```

A browser: `connection.invoke("Subscribe", "artflow.auction-settled")`, then `connection.on("message", m => …)` with
`m = { topic, id, version, subject, time, sender, data, revision, position }`. `version` is the contract version;
`revision` is the stream's version after the event (the number of a view's strong `ETag` of `subject`), so a client skips a
message it already has (its own change, a newer read); `position` is the event's feed position in the text of
`Tarol-Position`, so a client re-reads a list with `Tarol-Read-After: <position>` and gets the projection that has the
event. Both are `null` for a client's publish and for a message of a publisher without them.

## What it does

* **Forwarding**: a consumer subscription (`<app>.UiPush`) receives `Forward(…)`'s contracts on the configured transport
  and sends each to the SignalR group `<tenant>/<topic>` of its envelope's tenant. Only this application's messages and
  those of a trusted source for a tenant it may name are forwarded (as for consumers, M-13), and only when they arrived on the
  topic of their type. `Forward` takes contracts, no patterns. A client that is not connected
  misses the message: the push is a notification, the store is the truth.
* **The hub** (`MessageHub`, a plain `Hub` with `[Authorize]`): `Subscribe(topic)`, `Unsubscribe(topic)`,
  `Publish(topic, data)`. The tenant comes from the caller's `tenant` claim (or `UiPushOptions.Tenant` maps it), never from
  the client; a caller without the claim, or with the empty id in it, is refused with `Auth.Tenant` unless `UiPushOptions.RequireTenant = false` (an
  application without tenants); `ITopicAuthorizer` decides every subscribe and publish (`UiPushOptions.Rules`, or register your own); a
  client's publish is stamped with the caller's `sub` as `Sender`. Refusals are `HubException`s whose message is
  `<code>: <detail>` with the codes of `HubErrors`: `Hub.Forbidden`, `Hub.Topic`, `Auth.Tenant` (a contract like a problem's
  `code`; `HubErrors.CodeOf(message)` reads it).
* **Token expiry**: `UiPushOptions.CloseOnAuthenticationExpiration` (default `true`) closes a connection when its bearer
  token expires, so a revoked user stops receiving pushes; the client reconnects with a fresh token. Browsers send the token
  as `?access_token=` (they cannot set WebSocket headers): `Tarol.Security.Zitadel` reads it under `ZitadelOptions.HubPath`;
  with another identity provider, read it in `JwtBearerEvents.OnMessageReceived` for the hub's path only.
* **Shutdown**: when the application stops, the hub aborts its connections, and any client that reconnects meanwhile, so a
  graceful stop does not wait for long-lived connections.
* **The .NET client** (`MessagePushClient.Connect(hubUrl, accessToken)`): `Subscribe(topic, handler)` returns a handle
  that removes that handler only; subscriptions made before `Start` and all of them after every reconnect are sent to the
  server again; it reconnects forever (0, 1, 2, 5 s, then every 10 s with jitter) and starts again by itself if a connection
  still closes for good, until `Stop` or disposal; a failing handler is logged and the others still run; a refused subscribe keeps no handler.

## Application events without an event store

An application that keeps its state elsewhere (a git repository, another service) pushes its own events to its users:
no `AddTarol`, store, outbox or transport. A record per event, a topic `<app>.<name>`, the app's source-generated JSON.

```csharp
builder.Services.AddAuthentication().AddJwtBearer(o => o.MapInboundClaims = false);   // any scheme (Zitadel, Entra ID, …)
builder.Services.AddAuthorization();
builder.Services.AddUiEvents("atlas", AtlasJson.Default, e =>
{
    e.Keyed<SessionChanged>("session-changed")                  // clients subscribe per key (an edit session's id)
     .Event<LandscapeReloaded>("landscape-reloaded");            // every subscriber
    e.Rules.Subscribe("atlas.*", "viewer", "editor");
    e.Hub.RequireTenant = false;                                // an application without tenants says so
});
builder.Services.AddScoped<ITopicKeyAuthorizer, SessionAccess>(); // "may this user see session X?" (async, fail closed)
…
app.MapMessageHub();

// anywhere in the app: returns when SignalR has it
await events.Publish(new SessionChanged(sessionId, revision, author, changed), key: sessionId);   // IUiEvents
```

* **Keyed topics**: a browser calls `SubscribeKey(topic, key)` (`UnsubscribeKey` to stop), the .NET client
  `Subscribe(topic, key, handler)`; both replay after a reconnect. The message has `key`. `Subscribe(topic)` on a keyed topic,
  or a key on any other topic, is refused with `Hub.Key`. The topic's rules decide first, then every registered
  `ITopicKeyAuthorizer` must allow (none registered: refused, and `MapMessageHub` throws).
* **The server owns its events**: a client's `Publish` to an event topic is `Hub.Forbidden`, whatever the rules say.
* **Tenants**: `Publish(…, tenant: id)` reaches `<tenant>/…`; without a tenant (an app without tenants) the callers without a
  `tenant` claim, who are let in with `RequireTenant = false`. `o.TenantClaim = null` (`e.Hub.TenantClaim`) ignores a `tenant` claim that is not a Tarol tenant.
* **With `PushToUi`** in the same app (any order): one hub, one `UiPushOptions`, one set of rules, one `x-tarol-topics`.
* **Presence** (who is in a session): `e.Presence("session-presence", of: "session-changed")`. A user is in a key while
  subscribed to the keyed topic for it; a subscriber of the presence topic gets the current list (`UiPresence { users: [{ id,
  name }] }`, id from `sub`, name from `Identity.Name`), then the whole list again when a user's first connection joins or its
  last leaves. Show the last list: a client that reads slowly skips the ones in between. Authorized as any keyed topic; published by the hub only; per process.
* **Not here**: durable delivery or replay of missed events (re-read over HTTP after a
  reconnect), a backplane for several processes.

## Findings changed

Findings (`GET /findings`, `Tarol.Queries`) are read, never stored; with this a browser hears of a new one as soon as the
projection row it reads has the write:

```csharp
builder.Services.AddUiEvents("artflow", AppJson.Default, e =>
{
    e.FindingsChanged();                                   // artflow.findings-changed (FindingsChanged, an empty record)
    e.Rules.Subscribe("artflow.findings-changed");
});
```

* When a projection that a registered finding reads (`FindingRule.Reads`) wrote rows in this process, the subscribers of each
  tenant whose rows changed get one message: the first at once, the rest of a burst as one at the end of the interval
  (`every`, default 1 s), with `position` for `Tarol-Read-After`. No row data: the client re-reads the findings, which
  checks what the caller may see.
* A finding that changes with the clock alone (`today`, `now`) has no write and no message: keep a timer in the client, or
  publish `FindingsChanged` from a job (`IUiEvents.Publish(new FindingsChanged(), tenant: …)`).
* Per process: host the hub where the projections run (`AddProjections`), or the clients of other nodes keep their timer.

## Topics in the OpenAPI document (`x-tarol-topics`)

With `Microsoft.AspNetCore.OpenApi` and the generated `AddOpenApi(o => o.AddTarolEndpoints())` of `Tarol.Changes.AspNetCore`,
the document has a top-level `x-tarol-topics` (BC-25), so a typed client knows the topics and their payloads. Nothing else to
call: `PushToUi` registers `UiPushTopics`, the generated transformer writes it.

```json
"x-tarol-topics": {
  "artflow.bid-placed": { "version": 1, "stream": "Auction", "schema": { "$ref": "#/components/schemas/BidPlacedV1" },
                          "subscribe": true, "publish": false }
}
```

* **Which topics**: every `Forward(…)` topic, and every exact topic of `Rules` (a client-only topic, clients publish to each
  other: no schema), sorted by name. Prefix rules (`artflow.*`) add no topic; they decide `subscribe`/`publish`.
* **`version`, `schema`, `stream`** come from the app's `[Publishes<TEvent>(contract, version)]` registrations
  (`GeneratedPublications.Set`, given to `WithOutboxRows` or `Publish`): the highest version, the contract record's schema
  (from the app's source-generated JSON context) as a component, and the aggregate whose id is the message's `subject`
  (`Bid.Placed` of `Bid : Entity<Auction, Bid>` → `Auction`). A topic forwarded from a trusted system without a local
  registration has no `version`/`schema`; an event the generator cannot place in a stream has no `stream`.
* **`subscribe` / `publish`**: whether a rule lets someone (any user, or a role) do it. With your own `ITopicAuthorizer`
  both are absent: the authorizer decides at run time.
* Application events are topics too: their version, schema and `"keyed": true` for a keyed topic; `publish` is `false`. A
  presence topic has `"presence": "<tracked topic>"` and the schema `UiPresence`.
* Needs at least one generated HTTP entry (`AddTarolEndpoints` is generated with the entries). An app without them (only
  `AddUiEvents`) calls the generated `AddOpenApi(o => o.AddUiTopics())` instead: the messaging generator writes
  `GeneratedUiTopics` into an app that references this package and `Microsoft.AspNetCore.OpenApi`. The schemas come from the
  HTTP JSON options, so add the events' JSON context there (`ConfigureHttpJsonOptions`).

## Native AOT

The JSON of the hub is source-generated (`SignalRJson`, added by `PushToUi` and `Connect`). SignalR's server needs one
feature switch in the application's project:

```xml
<ItemGroup>
  <RuntimeHostConfigurationOption Include="Microsoft.AspNetCore.SignalR.Hub.IsCustomAwaitableSupported" Value="false" Trim="true" />
</ItemGroup>
```

## Scale-out

Every node of a web tier must receive every message for its own connections: give each node its own forwarder name
(`o.Name = "UiPush-" + Environment.MachineName`) so each has its own subscription.

Design: docs/architecture/messaging.md §10. Licence: AGPL-3.0-only, see LICENSE; a commercial licence is available from the owner (NOTICE).
