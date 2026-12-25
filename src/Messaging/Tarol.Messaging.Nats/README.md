# Tarol.Messaging.Nats

The NATS JetStream transport of [Tarol.Messaging](https://github.com/CLorat/Tarol-Net): publications leave a system's
outbox onto a JetStream stream, and consumers pull from durable consumers. Native-AOT ready (NATS.Net 3.3.2; it adds about
5.7 MB to a native binary).

## Install

```bash
dotnet add package Tarol.Messaging.Nats      # brings Tarol.Messaging and NATS.Net
```

## 30 seconds

```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Invoice>())
    .UseNpgsqlStore(connectionString)
    .AddReactionWorker()
    .AddMessaging("billing", m => m
        .Consume(GeneratedConsumers.Set)
        .Publish(GeneratedPublications.Set)
        .Trust("artflow", t => t.AnyTenant())
        .UseNats(builder.Configuration.GetConnectionString("nats")!)    // or UseNats(new NatsTransportOptions { … })
        .UseNpgsqlDeadLetters());
```

## Topology

| Tarol | NATS JetStream |
|---|---|
| a source system (`artflow`) | stream `ARTFLOW`, subjects `artflow.>`, file storage, duplicate window (2 min) |
| a publish | `PublishAsync` on the contract's subject with `Nats-Msg-Id` = `Message.DedupId` (event, contract, version); returns after the stream's acknowledgement |
| a subscription (`billing.IssueInvoice`) | durable pull consumer `billing_IssueInvoice`, explicit ack, `AckWait` = `Subscription.Lease`, `MaxAckPending` = `Subscription.Concurrency` |
| retry after a delay | `Nak(delay)` |
| attempt | the server's delivery count |

* **Duplicates are success**: a republish within the window comes back as `Duplicate` and counts as published
  (`NatsTransport.Duplicates`). The transport never calls `EnsureSuccess()`, which throws for a duplicate.
* **Whose stream it is**: a publisher creates and updates the stream of its own source; a consumer creates another source's
  stream when it is missing and never changes it.
* **Who may publish under a prefix**: subject permissions per user, see below. NATS stamps no identity
  (`Incoming.AuthenticatedAs` is `null`): the subject's prefix is the source, and a message whose `ce-type` is another contract
  is buried (`Messaging.SourceMismatch`).
* **A publish to a forbidden subject is a timeout**, not an error: the server drops it with a permission violation on
  the connection, which the transport logs (event 11201); the row retries until `outbox_dead`.
* **`Prefix`** puts a namespace in front of subjects, streams and consumers for environments that share a server.

## Least privilege: one user per system

By default `Prepare` declares streams and consumers, so every user needs `$JS.API.>`. **Then the permission `billing.>` proves
nothing**: whoever may update a stream, even only its own, can make the server write its messages under any subject, and the API
also reads, purges and deletes. That is fine for one team's systems that trust each other. Otherwise an administrator declares the
topology and each system gets a user that can only publish its subjects and work off its own consumers:

```
accounts: { APP: { jetstream: enabled, users: [
  { user: admin, password: … }                                       # the deployment step only
  { user: billing, password: …, permissions: {
      publish: { allow: [
        "billing.>",                                                 # its own contracts
        "$JS.API.CONSUMER.INFO.ARTFLOW.billing_IssueInvoice",        # per consumer: stream and durable
        "$JS.API.CONSUMER.MSG.NEXT.ARTFLOW.billing_IssueInvoice",
        "$JS.ACK.ARTFLOW.billing_IssueInvoice.>" ] }
      subscribe: { allow: ["_INBOX_billing.>"] } } }                 # its own inbox, nothing else
] } }
```

```csharp
// the system: with its Prefix, MaxAge and DuplicateWindow, if it sets them
var options = new NatsTransportOptions { Url = url, Username = "billing", Password = password, InboxPrefix = "_INBOX_billing", EnsureTopology = false };
….UseNats(options)

// the deployment step, before the new version starts: the same options and the same Prepare with the administrator's user
await using var admin = new NatsTransport(options with { Username = "admin", Password = adminPassword, InboxPrefix = null, EnsureTopology = true });
await admin.Prepare(GeneratedPublications.Set.Topics, consumers.Subscriptions, ct);      // MessageConsumers.Subscriptions (and UiPushForwarder.Subscription)
```

* The stream is the source in capitals, the durable `<application>_<consumer>`; `-` in a source becomes `_`, and a `Prefix` stands
  in front of all of them (`staging.billing.>`, `STAGING_ARTFLOW`, `staging_billing_IssueInvoice`).
* **The administrator's `MaxAge`, `DuplicateWindow` and `Prefix` are the ones that count**: with `EnsureTopology = false` those of the
  system reach no stream, and nothing says so. So derive the administrator's options from the system's. An option left out is its
  default: a stream that kept messages for ever gets `MaxAge` 7 days, and **JetStream deletes what is older**; without the
  `Prefix` the step declares other streams.
* With `EnsureTopology = false` `Prepare` only checks the consumers: a missing one, or one that lacks a contract of the
  subscription, is an `InvalidOperationException` that names it, and the host tries again.
* **Give no system** `$JS.API.STREAM.*`, `$JS.API.CONSUMER.CREATE.*`, `$JS.ACK.>`, or `_INBOX.>` in either list.
* **Server version**: a hostile publisher can name a JetStream API subject as its reply, and NATS 2.11.17 sends the acknowledgement
  there, which purges a stream. NATS 2.14.11 refuses that. On any version it can send an acknowledgement to another system's
  subject: no envelope, so it is a dead letter (`Messaging.Malformed`), not a forged message. Where even that is too much, give each system
  its own NATS account.
* **Changing a running system**: declare the topology as administrator, deploy the systems with the two options, then replace the
  permissions. Streams, consumers and waiting messages stay,
  as long as `MaxAge`, `DuplicateWindow` and `Prefix` do.

Design: docs/architecture/messaging.md §6. Licence: AGPL-3.0-only, see LICENSE; a commercial licence is available from the owner (NOTICE).

## Retention (step 16)

`NatsTransportOptions.MaxAge` is the streams' JetStream `MaxAge`, 7 days by default (the bus retention). Before step 16 the streams kept
messages for ever; `TimeSpan.Zero` still does. With `EnsureTopology = false` only the administrator's value counts.
