# Tarol.Messaging.RabbitMq

The RabbitMQ transport of [Tarol.Messaging](https://github.com/CLorat/Tarol-Net): publications leave a system's outbox
onto a topic exchange with publisher confirms, consumers read quorum queues. Native-AOT ready (RabbitMQ.Client 7.2.2; it
adds about 2 MB to a native binary).

## Install

```bash
dotnet add package Tarol.Messaging.RabbitMq      # brings Tarol.Messaging and RabbitMQ.Client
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
        .UseRabbitMq("amqp://billing:secret@rabbit:5672/")      // or UseRabbitMq(new RabbitMqTransportOptions { … })
        .UseNpgsqlDeadLetters());
```

## Topology

| Tarol | RabbitMQ |
|---|---|
| a source system (`artflow`) | durable topic exchange `artflow`, routing key = contract |
| a publish | `mandatory`, persistent, `message-id` = `Message.DedupId`, `user_id` = the connection's user; returns after the publisher confirm |
| a subscription (`billing.IssueInvoice`) | quorum queue `billing.IssueInvoice` bound to its contracts, prefetch = concurrency |
| retry after a delay | ack + a copy into the delay queue nearest the backoff (`billing.IssueInvoice.retry.1s`, `.5s`, `.30s`, `.2m`, `.10m`, `.1h`), whose queue TTL dead-letters it back; the attempt in `x-tarol-attempt`, the original publisher in `x-tarol-publisher`, `user_id` = the consumer's user |

* **Unroutable** (no queue bound): the broker returns the message; it is logged (11301) and counts as delivered
  (`RabbitMqTransport.Unroutable`), since a publisher does not know its consumers.
* **Duplicates** are delivered again; the consumer's key replays them.
* **Who may publish under a prefix**: one user per system, named like its prefix, with write permission on its own
  exchange only; the broker validates `user_id`, so `Incoming.AuthenticatedAs` is the publishing user. A consumer's user
  needs read on the other system's exchange (it is declared passively when the user may not configure it).
  A message **without** a `user_id` arrives as `user:(none)` and is refused (`Messaging.SourceMismatch`): the broker checks a
  `user_id` only when there is one, and every consumer may write into any queue through `amq.default`. So every publisher
  must stamp, your own clients and bridges too. Give no system's user the tag `impersonator`: it may send any `user_id`.
  `StampUserId = false` when all systems share one user: then `AuthenticatedAs` is `null`, nothing proves who published, and
  every user of the broker must be trusted.
* **Retries need `amq.default`**: the copy goes through the default exchange, so a consumer's user needs write permission on it.
  A copy is the consumer's publish and carries its `user_id`; `Incoming.AuthenticatedAs` stays the original publisher, from
  `x-tarol-publisher`, which is read only on this application's own copies (a producer that sets it gains nothing). A
  copy the broker refuses is logged (11303), held for its backoff (1 s to 1 min) and requeued: it counts as an attempt, and
  meanwhile it occupies one of the subscription's `Concurrency` slots.
  The permission lets a system put messages into any other's queue, but only under its own name: they are dead letters there.
* **Upgrading from 0.8.0-beta.4 or earlier**: with `StampUserId = true` a message without a `user_id` ran before and is a dead letter
  now, and a re-drive refuses it. First set `StampUserId = true` (or `user_id`) on every publisher, let the queues
  **and their `.retry.*` queues** run empty (a retry copy waits up to 1 h), then upgrade the consumers.
* **Upgrading from 0.8.0-beta.3 or earlier**: stop the old instances of a consuming application before the new ones start. An
  old instance does not know `x-tarol-publisher` and buries a new retry copy as `Messaging.SourceMismatch`. Copies that old
  instances left in the retry queues are read as before. Before rolling back, keep the new version running until the
  `.retry.*` queues are empty (a copy waits up to 1 h), otherwise the old version buries those copies.
* **`Prefix`** puts a namespace in front of exchanges and queues for environments that share a virtual host.

Design: docs/architecture/messaging.md §6. Licence: AGPL-3.0-only, see LICENSE; a commercial licence is available from the owner (NOTICE).
