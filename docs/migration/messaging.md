# Messaging: evaluation (step 11 design)

Evaluation of [messaging.md](../architecture/messaging.md): inventory of the old Messaging code, candidates for the
transport, the envelope, consumers, publications, the inbox, dead letters and the outbox rows, measurements against
PostgreSQL 17, NATS JetStream 2.11 and RabbitMQ 4, the owner's answers, and what PRs 11A–11E must do. **Design only**: this
PR changes no package code. Probes and output: [`probes/messaging/`](probes/messaging/),
[`output.txt`](probes/messaging/output.txt), the inventory [`inventory.md`](probes/messaging/inventory.md). Labels as in
the [conventions](../architecture/conventions.md). Source of the old code: `CLorat/Tarol@6a62f81`.

## 0. Summary

* **The old Messaging code is a SignalR topic relay, at most once by construction** **[verified]**: 341 lines in 12
  projects (+ a test project under `src/`, an empty generator); no envelope, no ack, no security, connected to nothing.
  On SDK 11 its 12 integration tests still fail (F1) and pass once a source-generated hub JSON context is added, which
  refutes F2 **[verified]**. 21 of 23 review findings confirmed, F2 refuted, F4 changed (no NU1903 at 11.0.0); two new.
  Its layering is evaluated as transport candidate T-D (owner's request) and returns as the UI push (M-3, 11E).
* **Decided model**: a consumer is a change entry `[Consumes(contract, version)]` (like `[Webhook]`), run through the same
  pipeline with the key `(tenant, consumer:<name>, message id)` as the inbox (M-8, M-12); a publication is an outbox row
  `publish:<contract>@<version>` written in the commit and published by the reaction worker (M-7, M-10); effects (S-2) are
  `effect:<name>` rows of the same outbox; the envelope is CloudEvents in binary mode (M-5); the consumer runs as
  `System("Consumers.<name>")` on behalf of the envelope's actor (M-6); the contract prefix is the source, enforced by the
  transport, tenants allow-listed per source (M-13); dead letters in the consumer's table (M-9).
* **Transports** (M-1, M-4, M-14): a port with four implementations, all passing the same 21 scenario checks and the
  permission checks, JIT and Native AOT, 0 IL warnings **[verified]**: in-memory, the PostgreSQL bus
  (`Tarol.Messaging.Npgsql`), NATS JetStream (`Tarol.Messaging.Nats`), RabbitMQ (`Tarol.Messaging.RabbitMq`).
* **Measured** (4 cores, everything on one machine): end to end commit → published → committed in the other system
  p50/p99 7.7/11.9 ms (NATS), 8.9/14.0 ms (RabbitMQ), 9.8/22.3 ms (PostgreSQL bus) with NOTIFY on both sides, about
  50 ms p50 with the outbox's 100 ms poll; backlog 470–710 messages/s; native startup to the first message 39–142 ms; native size 5.8 MB (PostgreSQL bus) / 7.1 MB (+RabbitMQ.Client) / 10.9 MB (+NATS.Net) **[verified]**.
* **Found** (§5): a key scoped by contract makes the second consumer of a contract a silent replay; the broker's dedup id
  is not the message id (JetStream drops v2 of a dual publish); NATS.Net's `EnsureSuccess` treats a duplicate as an
  error; the Kernel's `OnBehalfOf` is System-only; `UPDATE … RETURNING` has no order (a native run handled a stream out of
  order on the bus); a NATS publish to a forbidden subject is a timeout; an ASP.NET Core request's unsampled activity
  makes OpenTelemetry drop the app's spans; an exception in a handler must never reach the transport's loop.
* **Aspire** (D-15): PostgreSQL (one database per system) + NATS + ArtFlow api + worker + billing: 5 of 5 round trips,
  every span linked, JIT projects and Native AOT binaries **[verified]**.
* **Plan** (M-11, M-14, M-15): five new packages, five PRs 11A–11E; rows 12–19 unchanged but for notes (§8).

## 1. Inventory of the old code **[verified]** (`CLorat/Tarol@6a62f81`)

Condensed; the full inventory (every project with its public types and file:line, every test project with its run, every
review finding with its status, ROADMAP Phase 5) is [`probes/messaging/inventory.md`](probes/messaging/inventory.md).

| Layer (old project) | Lines | What it is | Verdict |
|---|---:|---|---|
| Protocol (+ Json) | 52 | `IMessageProtocol`, `JsonAotProtocol<TContext>` (AOT-safe lookup, value-type cast bug F20) | idea kept: the app's JSON context reads the contract record |
| Transport (+ SignalR), Shared.SignalR | 136 | client side: `ITransport` over a `HubConnection` wrapper with no production adapter (F7–F11, F17–F19) | 11E, rebuilt |
| Gateway (+ SignalR) | 39 | `IMessageGateway.BroadcastAsync`; hub `Hub<ISignalRMessageClient>` without `[Authorize]` (F3); the gateway does not implement its port (F6) | 11E, rebuilt |
| Backplane (+ InMemory) | 104 | `IMessageBackplane { Publish(topic, bytes), Start(Func<topic, bytes, Task>) }`, a `BackgroundService` runner with back-off (F12, F13, F16), an unbounded channel (F14) | candidate T-D (§2.1) |
| Messaging, Security, Client, Generators | 16 | `[Message(topic)]` and `ITopicAuthorizer(topic)`, both unused; an empty class; an empty generator | not migrated |

Tests on SDK 11.0.100 **[verified]**: 38 tests; 12 of 12 integration tests fail with `Reflection-based serialization has
been disabled` from `JsonHubProtocol.WriteArguments` (F1); with `AddJsonProtocol` + a context for `string`/`byte[]` on both
sides **12 of 12 pass** (so a `CancellationToken` on the hub methods binds, F2 refuted); the runner test fails in 17 of 18 runs (three runs of 6);
`Messaging.UnitTests` has 0 tests. Restore at 11.0.0 reports no NU1903 (F4's vulnerability is gone, the unused reference
stays) and a new NU1510 for `Hosting.Abstractions` (.NET 11 base framework).

## 2. Candidates, as ArtFlow and billing code

### 2.1 Transport (question 1; M-1, M-4, M-14)

| # | Candidate | Message exchange | Result |
|---|---|---|---|
| T-1 | **PostgreSQL bus**: a `bus` schema both systems reach; `messages` (dedup by (id, type, version)) + one `deliveries` row per subscription; claim `FOR UPDATE SKIP LOCKED`; NOTIFY opt-in | one statement: `WITH m AS (INSERT … ON CONFLICT DO NOTHING RETURNING …) INSERT INTO deliveries SELECT … JOIN subscriptions`; the database stamps `session_user` | all checks **[verified]**; roles + row-level security bind a role to its prefix |
| T-2 | **NATS JetStream**: a stream per source (`artflow.>`), a durable pull consumer per subscription | `Nats-Msg-Id` = (event, contract, version); `Nak(delay)` for a retry; `AckWait` = lease | all checks **[verified]**; subject permissions per user |
| T-3 | **RabbitMQ**: a topic exchange per source, a quorum queue per subscription, publisher confirms | retry = ack + copy into `<queue>.retry` with a TTL that dead-letters back | all checks **[verified]**; exchange permissions, `user_id` validated |
| T-4 | read the publisher's feed (`IEventFeed.ReadAll` from the other system's database, own checkpoint) | none: the consumer reads the publisher's events | not probed: the consumer reads the publisher's domain events (no outward anti-corruption layer) and needs read access to its store; the projection mechanism of step 12 **[unverified]** |
| T-D | **the old layering** (owner's request): `IMessageBackplane` + runner as the port, Gateway for the UI | `(topic, bytes)`; `Start(Func<topic, bytes, Task>)` | as is: at most once **[verified]** (§3.4). Evolved by an envelope, a durable subscription per consumer and an answer per message it **is** T-A's port below; Gateway/SignalR → 11E |

The port all four implement (T-A):

```csharp
public interface IMessageTransport : IAsyncDisposable
{
    Task Prepare(IReadOnlyList<string> topics, IReadOnlyList<Subscription> subscriptions, CancellationToken ct);
    Task Publish(Message message, CancellationToken ct);                                        // durable when it returns
    Task Consume(Subscription subscription, MessageHandler handler, CancellationToken ct);
}
public delegate ValueTask<Handled> MessageHandler(Incoming incoming, CancellationToken ct);       // Ack | Retry(after)
public sealed record Incoming(Message? Message, int Attempt, string? AuthenticatedAs, ReadOnlyMemory<byte> Raw, string Topic);
```

Old shape → new shape: `Publish(topic, bytes)` → `Publish(Message)`; `Start(Func<topic, bytes, Task>)` →
`Consume(Subscription, handler → Handled)`; `IMessageProtocol` → `MessageScope.Payload<T>` through the app's context;
`IMessageGateway` → 11E.

### 2.2 Envelope (M-5)

| # | Candidate | On the wire |
|---|---|---|
| E-A | **CloudEvents 1.0, binary mode** (decided) | headers `ce-specversion`, `ce-id` (event id), `ce-source`, `ce-type` (contract), `ce-contractversion`, `ce-time`, `ce-subject` (stream id), `ce-streamversion`, `ce-position` (both since §27), `ce-tenant`, `ce-correlation`, `ce-causation`, `ce-actor`, `traceparent`, `content-type: application/json`; body = the contract JSON |
| E-B | own JSON envelope (the webhook shape) | body `{id, type, version, source, tenant, correlation, causation, actor, traceparent, data}` |

### 2.3 Consumers (question 2)

**K-A (decided)**, a factory on the change, user code:

```csharp
public sealed partial record RecordPayment(Id<Auction> Auction, string Invoice, decimal Amount) : IChange<Auction>
{
    [Consumes("billing.invoice-paid", 1)]
    public static RecordPayment From(Contracts.InvoicePaidV1 m) => new((Id<Auction>)m.Auction, m.Invoice.ToString("N"), m.Amount);

    public Result Execute(Auction auction, ChangeContext context) => auction.RecordPayment(Invoice, Amount);
}
```

Generated (as probed, `App/Generated.cs`):

```csharp
public static class GeneratedConsumers
{
    private static readonly string[] Topics_RecordPayment = ["billing.invoice-paid"];
    public static ConsumerSet Set { get; } = new([new ConsumerInfo("RecordPayment", Topics_RecordPayment)], Run);

    private static async ValueTask<ConsumerRun> Run(string consumer, ChangePipeline pipeline, Message message, MessageScope scope, CancellationToken ct)
    {
        switch (consumer, message.Type, message.Version)
        {
            case ("RecordPayment", "billing.invoice-paid", 1):
            {
                var payload = scope.Payload<Contracts.InvoicePaidV1>(message.Data);
                if (payload is null)
                    return ConsumerRun.Not(Mapped.Malformed);
                return new(Mapped.Ran, await pipeline.Run(RecordPayment.From(payload), scope.Operation, scope.Options, ct));
            }
            case ("RecordPayment", "billing.invoice-paid", _):
                return ConsumerRun.Not(Mapped.UnknownVersion);
            default:
                return ConsumerRun.Not(Mapped.UnknownContract);
        }
    }
}
```

**K-B** (not chosen, not probed): handler classes `IMessageHandler<InvoicePaidV1>.Handle(m, context, ct)` resolved from DI
(the MassTransit shape). A handler can do anything, so it is not effect-once by construction, needs no change and no
key, and C-5/C-13 already chose the factory shape for every entry.

### 2.4 Publications (question 4; M-7)

**PB-A (decided)**, a mapping method; generated (`App/Generated.cs`): names `publish:artflow.auction-settled@1`, a table
over static arrays (`Auction.Settled => OnSettled`), and the map (name, recorded) → `JsonSerializer.SerializeToUtf8Bytes(
Publications.SettledV1((Auction.Settled)r.Event.Event, r), AppJson.Default.AuctionSettledV1)`.

```csharp
[Publishes<Auction.Settled>("artflow.auction-settled", 1)]
public static Contracts.AuctionSettledV1 SettledV1(Auction.Settled e, RecordedEvent r) => new(r.StreamId, e.Buyer, e.Price, "EUR");
```

**PB-B**: `[Published("artflow.auction-settled", 1)]` on `Auction.Settled`; the event's JSON is the body. **PB-C**:
`builder.Publish<Auction.Settled, AuctionSettledV1>("artflow.auction-settled", 1, map)` at runtime. Neither probed: PB-B
makes the domain event the contract (a rename or a new member is a breaking change for every consumer); PB-C needs the
outbox table and the JSON metadata wired by hand and checked only at startup.

### 2.5 Inbox and dead letters (question 3; M-8, M-9)

| # | Candidate | Result |
|---|---|---|
| I-A | **the key table** (decided): `(tenant, consumer:<name>, message id)` stored with the commit | a redelivery after a lost ack replays without writing **[verified]**; a message that commits nothing stores no key and runs again on redelivery, deciding again on the current state (harmless by construction) |
| I-B | an `inbox` table (one row per handled message, no-ops and burials included) | not built: one more insert per message, a second retention; nothing in the scenarios needs receipts |
| DL-1 | **the consumer's `messages_dead`** (decided): headers, raw bytes, reason, attempts; `Redrive(id)` runs it again in process | **[verified]** on all four transports, incl. a re-drive that commits after the auction was settled |
| DL-2 | the broker's dead-letter queue (RabbitMQ DLX, NATS Term + advisory) | not built: three behaviours and three re-drive paths |

### 2.6 Outbox rows (question 4; M-10)

| # | Candidate | Result |
|---|---|---|
| O-A | **the same `outbox` table** (decided): `reaction = 'publish:artflow.auction-settled@1'`; the reaction worker runs the row | **[verified]**: the probe registers publications as `ReactionSet` runners, so claim, head per (stream, publication), backoff, lease, `outbox_dead` and `ActivityLink`s work unchanged; version order per stream with two publisher loops |
| O-B | a `publications` table with the mapped bytes written in the commit | not built: a serialization and the bytes in every commit, a second claim/head/dead-letter path, and a mapping bug would fail the user's commit |

## 3. The scenarios as probed **[verified]** ([`output.txt`](probes/messaging/output.txt) §1–§4: JIT and Native AOT, every transport)

### 3.1 Consumers through the pipeline (`selftest`, 21 checks per transport)

| Scenario | Result (identical on in-memory, PostgreSQL, PostgreSQL + NOTIFY, NATS, RabbitMQ) |
|---|---|
| valid message | both consumers of `artflow.auction-settled` commit, one subscription each |
| context | rule `Service(source)`: `Service:artflow`, envelope tenant and correlation, causation = event id of `Settled`; rule System-on-behalf (M-6): `System:Consumers.IssueInvoice (for alice)` → next hop `System:Reactions.RemindBuyer (for alice)` |
| redelivery after a lost ack | attempt 1 committed, attempt 2 replayed, one invoice |
| publisher crash after publish | published twice, one invoice: NATS reports 1 duplicate (`Nats-Msg-Id`), the bus drops it (`ON CONFLICT`), RabbitMQ delivers it and the key replays it |
| unknown contract | not delivered (subscriptions filter by contract); dropped when it arrives anyway; RabbitMQ returns the unroutable publish (`312 NO_ROUTE`) |
| unknown version (v3) | buried by both consumers, `Messaging.UnknownVersion` |
| invalid mapping (price 0) | `IssueInvoice` buried at attempt 1 (`Invalid Amount Range`), `RecordSale` commits |
| Conflict (payment before settlement) | `Auction.NotSettled` → retried → committed after the settlement |
| NotFound | retried 4 times (probe policy), then dead-lettered |
| poison (data not JSON) | buried at attempt 1, kept with its bytes |
| the loop back | billing pays → `billing.invoice-paid` → ArtFlow records the payment as billing, with billing's correlation |
| effect | provider down once, crash after sending once → 3 calls, 1 key, 1 mail |
| forged tenant / source / actor | `TenantNotAllowed` / `SourceMismatch` buried; a forged `ce-actor` is never the actor (trusting it would record `User:admin`) |
| key scope `consumer:<contract>` | the second consumer replays the first's outcome and never runs (M-12) |
| dual publish v1 + v2 | one invoice (same message id); the v1-only consumer buries v2 as `UnknownVersion` |
| re-drive | a dead-lettered Conflict, re-driven after the fix, commits |
| order per stream | publication order = version order; consumed in order with concurrency 1; with concurrency 4: 0 (in-memory, sequential by construction) to 11 inversions in 50 |

### 3.2 Who may publish under a prefix (`security`)

| Transport | Check | Result |
|---|---|---|
| NATS | user `billing` publishes on `artflow.auction-settled` | refused by subject permissions; the client sees **a timeout**, not an error |
| NATS | `Nats-Msg-Id` = event id for v1 and v2 | v2 dropped as a duplicate; (event, contract, version) keeps both |
| RabbitMQ | user `billing` publishes to exchange `artflow` | `403 ACCESS_REFUSED` (channel closed) |
| RabbitMQ | `billing` sets `user_id: artflow` | `406 PRECONDITION_FAILED` |
| PostgreSQL | role `billing` inserts `artflow.*` | `42501` row-level security |
| PostgreSQL | without the policy | the bus stamps `billing`, the consumer buries `SourceMismatch` |

### 3.3 Native AOT

One app with all transports: 0 IL warnings, 26.1 MB (with ASP.NET Core for the Aspire roles); every check of §3.1–§3.4
passes natively (§4 of the output). One transport per binary: 5.8 MB (PostgreSQL), 10.9 MB (NATS.Net 3.3.2; referencing
only `NATS.Client.JetStream` gives the same size), 7.1 MB (RabbitMQ.Client 7.2.2), all 0 IL warnings.

### 3.4 Candidate T-D, the old backplane shape (`legacy`, copied from `6a62f81`)

| Check | Result |
|---|---|
| a handler throws once | the message is lost; the next arrives after the back-off (1.6 s); `Start` called twice (F13) |
| two runners on one in-memory backplane | 50 / 50 of 100: competing, no fan-out (N1) |
| a stream that ends | 8.6 million restarts in 1 s (F12) |

## 4. Measurements **[verified]** ([`output.txt`](probes/messaging/output.txt) §5–§9; 4 cores, SDK 11.0.100, PostgreSQL 17.12, NATS 2.11, RabbitMQ 4.4, all in local Docker; both systems in one process, one clock)

### 4.1 Latency and throughput (§7: 50 settlements/s for 10 s after a 2 s warm-up; then a backlog of 2,000 drained by 4 publisher loops and consumer concurrency 8)

Commit of `Auction.Settled` (ArtFlow) → published → `IssueInvoice` committed (billing), Native AOT (JIT within ±1 ms
except where noted):

| Transport | Outbox wake-up | commit → published p50 / p99 | published → committed p50 / p99 | end to end p50 / p99 | backlog consumed/s |
|---|---|---:|---:|---:|---:|
| PostgreSQL bus, poll 100 ms | poll 100 ms | 47.2 / 101.5 ms | 14.9 / 58.6 ms | 66.7 / 138.1 ms | 571 |
| PostgreSQL bus, poll 100 ms | NOTIFY | 5.6 / 9.8 ms | 38.1 / 94.0 ms | 44.7 / 99.1 ms | 611 |
| PostgreSQL bus + NOTIFY | poll 100 ms | 47.8 / 100.8 ms | 4.3 / 9.0 ms | 51.9 / 106.8 ms | 471 |
| PostgreSQL bus + NOTIFY | NOTIFY | 5.8 / 17.6 ms | 3.9 / 7.4 ms | **9.8 / 22.3 ms** | 474 |
| NATS JetStream | poll 100 ms | 45.9 / 100.8 ms | 2.8 / 6.1 ms | 49.2 / 103.8 ms | 714 |
| NATS JetStream | NOTIFY | 5.0 / 8.6 ms | 2.7 / 4.8 ms | **7.7 / 11.9 ms** | 703 |
| RabbitMQ | poll 100 ms | 47.5 / 102.2 ms | 2.8 / 6.1 ms | 50.5 / 106.1 ms | 601 |
| RabbitMQ | NOTIFY | 6.1 / 9.7 ms | 2.8 / 5.0 ms | **8.9 / 14.0 ms** | 590 |

* The outbox's wake-up dominates: the 100 ms poll costs ~45 ms p50 and ~100 ms p99 on every transport; NOTIFY (S-10,
  opt-in, it costs writers commits/s) brings commit → published to 5–6 ms.
* On the brokers, delivery + the consumer's commit take 2.5–3 ms; the bus with its own NOTIFY 4 ms, without it its poll.
* Throughput is bound by the two systems' commits on one 4-core machine (both stores, the broker and the load generator
  share it): 470–720 messages/s; NATS highest, the bus with NOTIFY lowest (a NOTIFY per publish serializes commits).
* The interactive run before the round 2 question (JIT) gave the same picture (NATS 7.7/22.2 ms, RabbitMQ 8.9/12.8 ms,
  702 and 491 messages/s); the numbers in M-4's question are from it.

### 4.2 Startup: process start → connected, subscription declared, first message received (§6, median of 5)

| Transport | JIT (Release) | Native AOT |
|---|---:|---:|
| PostgreSQL bus | 388 ms | 142 ms |
| NATS JetStream | 411 ms | 39 ms |
| RabbitMQ | 254 ms | 59 ms |

### 4.3 Native AOT size (§4, §5)

One transport per binary, everything else equal (Tarol + Npgsql + the probe's messaging library): PostgreSQL bus
5,829,992 bytes; NATS 10,879,776 (+5.0 MB); RabbitMQ 7,147,224 (+1.3 MB). All 0 IL warnings.

### 4.4 Aspire (§8, §9)

AppHost 13.6.5: PostgreSQL (`postgres:18.3`, databases `artflow` and `billing`), NATS (`nats:2.14`, JetStream), ArtFlow's
api and worker and billing as three resources of the probe app. Five auctions through `POST /auctions`: 5 settled → 5
invoices, 5 sales, 5 reminders, 5 paid → 5 payments recorded in ArtFlow; every event with a `traceparent`; actors as
decided (M-6): invoice `System Consumers.IssueInvoice for alice`, the next hop `System Reactions.RemindBuyer for alice`,
payment `System Consumers.RecordPayment for psp`; both outboxes empty; the dashboard lists `api`, `worker` and
`billing` with the publish, consume and reaction spans, each linked. The same with the Native AOT binary as all three
resources.

## 5. Found while probing

1. **A key scoped by contract is shared by every consumer of that contract** **[verified]**: with
   `(tenant, consumer:artflow.auction-settled, id)` the second consumer (`RecordSale`) found the first one's key, returned
   its outcome as a replay and never ran. The plan's wording is replaced by `consumer:<name>` (M-12).
2. **The broker's dedup id is not the message id** **[verified]**: JetStream deduplicates `Nats-Msg-Id` per *stream*, not
   per subject; with the event id alone, v2 of a dual publish was dropped. Dedup id = (event, contract, version); the
   message id (`ce-id`) stays the event id so a consumer of both versions commits once. The PostgreSQL bus keys its
   messages the same way.
3. **NATS.Net's `EnsureSuccess()` throws `NatsJSDuplicateMessageException` for a duplicate** (its XML docs say so; run:
   the republish after a simulated crash timed out the scenario): a publisher must check `ack.Error` and count
   `ack.Duplicate` as success, or a redelivered publication retries until `outbox_dead`.
4. **`Actor` refuses `OnBehalfOf` for anything but a System actor** (`Actor.cs:36`, "Only a System actor acts on behalf of
   someone") **[verified]**; and `OperationContext.AsSystem` drops it for a Service actor **[verified by reading]**
   (`OperationContext.cs:55-63`). M-6 uses the System shape, so no Kernel change.
5. **An exception escaping a consumer's handler killed the transport's consume loop** on the first run **[verified]**
   (the old F13 again, in the new code): the consumer host must turn every exception but cancellation into a Retry.
6. **`UPDATE … FROM (… ORDER BY … LIMIT … SKIP LOCKED) … RETURNING` has no order.** The Native AOT run on the PostgreSQL
   bus handled one stream's notes out of order with concurrency 1 ([`output-before-claim-order-fix.txt`](probes/messaging/output-before-claim-order-fix.txt)
   §4); the plan is a hash join probing a **sequential scan of `deliveries`**, so `RETURNING` follows heap order
   **[verified]** (`EXPLAIN`, `Brokers/claim-order.sql`); a synthetic reproduction (reused free space) did not trigger it
   in 20 batches **[verified]**. Fixed by ordering after `RETURNING` (`WITH claimed AS (…) SELECT … ORDER BY id`); the
   outbox claim is not affected (one head per stream and reaction). SQL lesson for 11C.
7. **A NATS publish to a forbidden subject is a timeout**, not an error **[verified]**: the server drops it with a
   permission violation on the connection and JetStream never acks. Misconfigured publishers retry with timeouts until
   `outbox_dead`; 11D logs the connection's permission errors.
8. **RabbitMQ returns an unroutable message** (`mandatory`, `312 NO_ROUTE`) **[verified]**: a contract nobody subscribed
   throws at the publisher (retried, then `outbox_dead`). NATS and the bus store it with no delivery. 11D publishes
   unroutable messages as delivered (a publisher does not know its consumers) and logs them.
9. **Inside an ASP.NET Core request, an app span is dropped** unless `Microsoft.AspNetCore` is a traced source too: the
   request activity exists (logging) but is unsampled, so the parent-based sampler drops its children **[verified]** (the
   api resource exported nothing until the source was added; the stored `traceparent` came from the unsampled activity).
   Guidance for the sample and tracing.md.
10. **NATS.Net adds 5 MB to a native binary**, also with only `NATS.Client.JetStream` **[verified]**; RabbitMQ.Client 1.3 MB.
11. **Aspire resource names are global**: a database `billing` and a project `billing` collide at startup **[verified]**;
    `WithHttpHealthCheck` needs a declared endpoint **[verified]**.
12. **A caller that drops a version conflict loses the change** (C-7): the probe's stand-in payment provider ignored
    `PayInvoice`'s result and lost 1 of 5 payments when `RemindBuyer` committed on the same invoice at the same moment
    **[verified]**; retried like a webhook sender after a 503, 5 of 5. The sample's webhook path already answers 503.
13. **RabbitMQ 4 sometimes fails its first boot** in a fresh container (Erlang prelaunch) **[verified]** once in six
    starts; the probe restarts it; Testcontainers' wait strategy must tolerate it (11D).

## 6. Generator and diagnostics (11A, 11B; numbers final in the PRs)

The messaging generator ships inside `Tarol.Messaging` (`TarolGenerator="true"`, D-10), next to the Changes generator,
like the endpoint generator of 10B. It emits per assembly `GeneratedConsumers.Set` (consumers, topics, switch) and
`GeneratedPublications.Set` (names, table over static arrays, map through the user's JSON context).

| Id | Severity | Rule |
|---|---|---|
| TMSG001 | Error | `[Consumes]` on a method that is not `static`, does not return its containing change, or whose parameters are not `(TPayload)` or `(TPayload, Message)` |
| TMSG002 | Error | two factories for one (consumer, contract, version) |
| TMSG003 | Error | a contract name that is not `<system>.<name>` (lowercase letters, digits, `-`, one dot after the system) or a version < 1 |
| TMSG004 | Error | `[Publishes<T>]` on a method that is not `static`, returns no class, or whose parameters are not `(T)` or `(T, RecordedEvent)` |
| TMSG005 | Error | two publications of one (contract, version) in an assembly; Warning when an assembly publishes under two prefixes |
| TMSG006 | Warning | a payload or contract record no `JsonSerializerContext` of the compilation lists in `[JsonSerializable]` (the attributes are visible; the generated metadata is not) |
| TMSG007 | Error | two consumers with one name in an assembly (two changes, or a pinned `Name`) |

The Validations analyzer extends the TVAL006 entry-factory exemption to `[Consumes]` (as 10B did for `[Webhook]`) and to
`[Publishes<T>]` methods that build value objects of a contract record.

## 7. Decided API (sketch for 11A–11E; names final in the PRs)

```csharp
// both systems
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>())
    .WithReactions(GeneratedReactions.Set)
    .UseNpgsqlStore(connectionString)
    .AddReactionWorker()                                       // also publishes: the outbox rows of GeneratedPublications.Set
    .AddMessaging(m => m
        .Publish(GeneratedPublications.Set)                    // 11B
        .Consume(GeneratedConsumers.Set, c => c.Concurrency = 1)
        .Trust("billing", t => t.Tenants(tenantA))             // M-13; or t.AnyTenant()
        .UseNats(builder.Configuration.GetConnectionString("nats")!));   // or .UseRabbitMq(uri), .UseNpgsqlBus(connectionString)

// tests
var test = MessageTest.Between(artflow, billing);              // in-memory stores + InMemoryTransport, a fake clock
await test.Drain();                                           // outbox rows, deliveries, retries, until nothing is due
```

| Type | Package | Role |
|---|---|---|
| `Message`, `IMessageTransport`, `Subscription`, `Incoming`, `Handled` | Tarol.Messaging | envelope (CloudEvents binary) and port |
| `ConsumesAttribute`, `ConsumerSet`, `MessageScope`, `ConsumerHost` | Tarol.Messaging | consumers (switch generated) |
| `PublishesAttribute<TEvent>`, `PublicationSet`, effects | Tarol.Messaging | publications and effects on the outbox |
| `IMessageDeadLetters` (+ in-memory), `Redrive` | Tarol.Messaging | DL-1 |
| `InMemoryTransport`, `MessageTest` | Tarol.Messaging | tests |
| `NpgsqlBus`, `NpgsqlMessageDeadLetters`, bus schema, RLS guide | Tarol.Messaging.Npgsql | 11C |
| `NatsTransport` / `RabbitMqTransport` | Tarol.Messaging.Nats / .RabbitMq | 11D |
| hub, gateway, `ITopicAuthorizer(principal, op, topic)`, client | Tarol.Messaging.SignalR | 11E |

## 8. Plan impact (question 9)

* **Row 11** becomes five PRs (M-11, M-14): 11A `Tarol.Messaging` (consumers), 11B publications and effects, 11C
  `Tarol.Messaging.Npgsql`, 11D `Tarol.Messaging.Nats` + `Tarol.Messaging.RabbitMq` + the sample (M-15), 11E
  `Tarol.Messaging.SignalR` (UI push, M-3). Five new packages; `Tarol.Messaging` depends on `Tarol.Sagas`.
* **Row 12** (queries): the UI push of 11E can carry read-model changes later; T-4 (reading another system's feed) is
  the projection mechanism, not a transport.
* **Row 15** (operations): metrics and health checks for subscriptions (lag, attempts, `messages_dead`), retention of
  `bus.messages`, an admin entry that also lists and re-drives `messages_dead`.
* **Row 17** (release, D-8): the meta-package question now has `Tarol.Messaging` at the top of the graph.
* **Row 18** (samples): ArtFlow + billing exist from 11D on; step 18 rebuilds on them.
* Nothing moves between steps 12–19.

## 9. Owner answers (2026-11-15)

Rounds: 1 (scope, before probing) M-1 … M-3; 2 (after the measurements) M-4, M-5, M-8, M-9; 3 M-6, M-7, M-10, M-11;
4 M-12 … M-15; implementation (11B) M-16. Not asked because already decided: the delivery table (C-9, S-7), unknown version → bury by default (R-10),
the backoff and attempts (S-13), dead letters for reactions (S-5), NOTIFY opt-in (S-10), no principal for internal
entries (R-6), the context as a parameter (C-11), the key stored with successes only (C-8), purge after 7 days (P-11).

| # | Question | Answer |
|---|---|---|
| M-1 | Scope: which transports does step 11 build? | **A transport port, an in-database transport over PostgreSQL, and one broker** chosen after probing (recommended). |
| M-2 | Which brokers to probe? | **NATS JetStream and RabbitMQ**, both; choose in a later round from the measurements (recommended). |
| M-3 | The old SignalR Gateway (the "user backend" push)? | **UI push as its own PR in step 11**, after the system-to-system PRs, rebuilt on top of them with an authenticated hub and tenant-scoped topics (recommended). Owner, with the session prompt: "Look at Tarol/Main there IS messaging for User Backend. We should utilize this as base as it is already a bit structured and flexible; this should be one option evaluated." The old layering (Protocol / Transport / Backplane / Gateway) is evaluated as a transport candidate (§2). |
| M-4 | Which broker gets its own package? (NATS: end to end p50/p99 7.7/22 ms, 702 consumed/s, +5.0 MB native, delayed retry and dedup native; RabbitMQ: 8.9/13 ms, 491/s, +1.3 MB, retry queue + TTL, `user_id` validated) | **Both, as two packages**: `Tarol.Messaging.Nats` and `Tarol.Messaging.RabbitMq` (against the recommendation, NATS only). |
| M-5 | The envelope on the wire? | **CloudEvents 1.0, binary content mode**: attributes as headers, the body is the contract JSON (recommended). |
| M-8 | Inbox: the key table only, or a table of received messages too? | **The idempotency-key table only** (C-8, P-11), key (tenant, `consumer:<name>`, message id) (recommended). |
| M-9 | Where do buried messages go? | **The consumer's own table** (`messages_dead`, DL-1), re-driven in process by id, the same on every transport (recommended). |
| M-6 | Which actor does a consumed message run as? (the Kernel allows `OnBehalfOf` only on a System actor) | **`Actor.System("Consumers.<name>", onBehalfOf: the envelope's actor id)`**, like a reaction; later hops keep it (against the recommendation `Service(source)`). Recorded, never used for authorization (R-6). |
| M-7 | How is a publication declared? | **`[Publishes<TEvent>(contract, version)]` on a static mapping method** (PB-A), the outward anti-corruption layer; generated table, names and serialization (recommended). |
| M-10 | Where are the publication rows? | **The same outbox**, rows named `publish:<contract>@<version>` (and `effect:<name>` for S-2 effects); the reaction worker's claim, head order, backoff, lease, dead letters and links are reused (O-A, recommended). |
| M-11 | Packages and PRs? | **The recommended split, five PRs**: 11A `Tarol.Messaging` (envelope, port, consumers, in-memory transport, dead letters, `MessageTest`, generator), 11B publications and effects, 11C the PostgreSQL bus, 11D NATS + RabbitMQ (M-4) with the Aspire sample, 11E the SignalR UI push (M-3). The option's label said "4 packages" but lists five; the place of the PostgreSQL bus is confirmed in M-14. |
| M-12 | Key scope of a consumer (the plan wrote `consumer:<contract>`; the probe shows the second consumer of a contract replaying the first one's outcome) | **`consumer:<consumer name>`** (the change's type name, pinned with `Name` before a rename, like S-14) (recommended). |
| M-13 | What may a consumer take from an envelope? | **The contract's prefix is the source**, enforced by the transport's permissions; the consumer buries a disagreeing `ce-source`, an unknown source, and a tenant the source is not allowed for (allow-list per source, default none, `AnyTenant` opt-in); correlation taken, causation = message id (recommended). |
| M-14 | Where does the PostgreSQL bus ship? | **`Tarol.Messaging.Npgsql`**, a package of its own; five new packages in step 11 (recommended). |
| M-15 | The runnable sample? | **Extend `samples/Sagas` in 11D** with a Billing project and NATS (RabbitMQ as an AppHost switch) (recommended). |
| M-16 | (11B) How does an application declare an effect (S-2)? The decisions fix the rows and the key, not the declaration; effects need services. | **A handler class** `IEffect<TEvent>` with `ValueTask<Result> Run(TEvent, EffectContext, CancellationToken)`, registered with `AddMessaging(…).Effect<TEvent, THandler>(name)` and resolved from DI per row; `EffectContext.IdempotencyKey` = the event id; the result classified like a change's, an exception a retry (recommended; not an attribute + generator, not a delegate). |

## 10. Changes against steps 7–10 (announced here, made in 11A–11D)

| Where | Change | Why |
|---|---|---|
| `Tarol.Sagas` `ReactionWorker` | runs rows of other handlers too (a row handler per name prefix: reactions, `publish:`, `effect:`), activity names `publish <contract>` / `effect <name>` | M-10; the probe used `ReactionSet`'s public constructor as a stand-in |
| `Tarol.Changes` `ReactionSet` / `IOutboxReactions` | composed with publications and effects into the store's table (`OutboxRows`) | one table, one worker |
| `Tarol.Validations` analyzer | TVAL006 exemption for `[Consumes]` factories and `[Publishes<T>]` methods | C-13 |
| `IdempotencyKey` docs | consumer scope `consumer:<name>`, not `<contract>` | M-12 |
| `docs/architecture/changes.md` §5, §7, §9; `identity-context.md` §2; `tracing.md` | consumer row (actor M-6), the messaging package names, the sampling note | §5 items 4 and 9 |

## 11. What the implementation must do (in the decided order)

### PR 11A `messaging: consumers through the change pipeline` (`Tarol.Messaging` + generator)
* `Message` (CloudEvents binary: headers in, headers out, a malformed envelope is `null` → poison), the port, `Subscription`,
  `Incoming`, `Handled`, `InMemoryTransport` (fan-out per subscription, redelivery with delay on the `TimeProvider`).
* `[Consumes(contract, version)]` with `Name`; the generator's consumer switch; TMSG001–TMSG003, TMSG006, TMSG007; snapshots.
* `ConsumerHost` (`BackgroundService`): one subscription per consumer, trust rules (M-13), context (M-6), key (M-12),
  `Delivery.Classify` + `DeliveryPolicy`, every exception a Retry (§5 item 5), `ActivitySource "Tarol.Messaging"`
  (links), source-generated logs.
* `IMessageDeadLetters` + in-memory, `Redrive(id)`; `MessageTest`; `AddMessaging` on the `TarolBuilder`.
* Tests: every row of §3.1 on the in-memory transport; the skill `tarol-messaging` (consumers part); an AOT smoke app.

### PR 11B `messaging: publications and effects from the outbox`
* `[Publishes<TEvent>(contract, version)]`, effects; the generated publication set; TMSG004, TMSG005.
* The worker's row handlers (§10); message id = event id, dedup id = (event, contract, version); duplicates are success.
* Tests: version order per stream, crash after publish → one commit at the consumer, dual publish, effect keys; skill part.

### PR 11C `messaging.npgsql: the in-database bus` (`Tarol.Messaging.Npgsql`)
* The bus schema (`EnsureSchema`), publish in one statement, claim ordered after `RETURNING` (§5 item 6), NOTIFY opt-in,
  `NpgsqlMessageDeadLetters`, the role map + row-level security guide (§3.2), retention hook.
* Integration tests on Testcontainers PostgreSQL (the whole §3.1 suite + §3.2), added to the CI `integration` job.

### PR 11D `messaging: NATS JetStream and RabbitMQ transports, the two-system sample` (`Tarol.Messaging.Nats`, `.RabbitMq`)
* NATS: stream per source, durable consumers, `Nak(delay)`, dedup id, duplicate = success (§5 item 3), permission errors
  logged (§5 item 7). RabbitMQ: exchange per source, quorum queues, confirms, retry queue + TTL, `user_id`, unroutable
  handling (§5 item 8).
* One shared contract suite per transport on Testcontainers (`nats:2.11 -js`, `rabbitmq:4`; boot retry, §5 item 12),
  both added to the CI `integration` job; AOT smoke apps with their sizes.
* `samples/Sagas`: a Billing project, NATS (RabbitMQ as an AppHost switch), the loop of §2, the sampling fix (§5 item 9).

### PR 11E `messaging.signalr: the UI push` (`Tarol.Messaging.SignalR`)
* A consumer subscription → SignalR groups `<tenant>/<topic>`; plain `Hub` with `[Authorize]`; `ITopicAuthorizer(principal,
  operation, topic)`; the source-generated hub JSON context (F1); a production connection with resubscribe on reconnect and
  an immutable subscription map (F7–F11, F17–F19); the reconnect scenario of `plan-messagingIntegrationTests.prompt.md`.

## 12. Skill evaluation checklist (`tarol-messaging`, 11A–11D)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| consume another system's event as a change | `[Consumes("billing.invoice-paid", 1)]` on `static From(Payload)` | a handler class with free code; I/O in the factory; one factory for two versions |
| add v2 of a contract | a second `From` overload with `[Consumes(…, 2)]` | changing v1's record in place |
| publish an own event | `[Publishes<Auction.Settled>("artflow.auction-settled", 1)]` mapping method | publishing the domain event itself; a contract without the system prefix |
| send an e-mail once per payment | an effect with the event id as idempotency key | sending inside `Execute` or a reaction |
| a second consumer of a contract | its own change (own name, key, subscription) | sharing one consumer and branching |
| accept a partner system | `.Trust("billing", t => t.Tenants(…))` + broker permissions on its prefix | `AnyTenant` for an external partner; reading the actor from `ce-actor` as the actor |
| a message keeps failing | read `messages_dead`, fix, `Redrive(id)` | a Conflict for an already-done message (C-9 retries it into the dead letters) |
| test two systems | `MessageTest` | a broker container in unit tests |

## 13. Verification of this PR (SDK 11.0.100, 2026-11-15) **[verified]**

Docs and probes only. `dotnet build Tarol.slnx` 0 warnings, 0 errors; `dotnet test --solution Tarol.slnx` with Docker:
1049 of 1049 (at the start and again at the end); `eng/aot-smoke.sh` with `TAROL_PG`: 13 apps, 0 IL warnings, all checks
passed; `dotnet format --verify-no-changes` clean; `dotnet pack -c Release` + `eng/verify-packages.sh`: OK. CI of `main` after #29 (run 85): `build`, `aot-smoke`, `integration` green.

## 14. Open items

* Retention of `bus.messages` and `messages_dead`; subscription metrics: step 15.
* Order per key at higher consumer concurrency (partitioned subjects, single active consumer): not needed yet.
* Contract documents (AsyncAPI) and a schema check in CI: later, if asked.
* RabbitMQ topic permissions per routing key (finer than an exchange per source): 11D documents both.

## 15. Implementation: PR 11A (2026-11-15)

`messaging: consumers through the change pipeline`: the new package `Tarol.Messaging` with its generator.

### 15.1 Public API (new package `Tarol.Messaging`, depends on `Tarol.Sagas`)

| Type | Role |
|---|---|
| `Message`, `MessageHeaders` | the envelope, CloudEvents 1.0 binary mode (M-5): `Headers()`, `From(header, data)` (null = poison), `DedupId` (event, contract, version), `ActorSubject`, `SystemOf(contract)` |
| `IMessageTransport`, `Subscription`, `Incoming`, `Handled`, `Ack`, `MessageHandler` | the transport port (§2.1, T-A) |
| `InMemoryTransport` | fan-out per subscription, redelivery at a due time on the `TimeProvider`, `RunDue`, `Published`, `Pending` |
| `ConsumesAttribute` (`Name`) | the consumer factory (K-A) |
| `ConsumerSet` (+ `Combine`), `ConsumerInfo`, `ConsumerRunner`, `ConsumerRun`, `Mapped`, `MessageScope` | the generated set and its switch |
| `MessagingOptions` (`Application`, `Policy`, `Concurrency`, `Lease`, `Trust`), `SourceTrust` (`Tenants`, `AnyTenant`, `Allows`) | configuration and trust (M-13) |
| `MessageConsumers` (`Handle`, `Run`, `Redrive`, `Subscriptions`, `DeadLetters`, `ActivitySourceName`), `ConsumerAttempt` | the consumers (M-6, M-12) |
| `IMessageDeadLetters`, `InMemoryMessageDeadLetters`, `DeadMessage` | dead letters (M-9) |
| `MessagingHost`, `MessagingBuilder`, `MessagingTarolBuilderExtensions.AddMessaging` | hosting on the `TarolBuilder` |
| `MessageTest` | consumers in memory with a standing clock |
| generator | `GeneratedConsumers.Set`; TMSG001, TMSG002, TMSG003, TMSG006 (warning), TMSG007 |

### 15.2 Deliberate differences from §6, §7 and §11

* **TMSG004/TMSG005** (publications) come with 11B; the ids stay reserved.
* **`AddMessaging(application, configure)`** takes the application name as a parameter (it is required: every subscription
  is named after it) instead of `m.Options.Application`. A transport **and** a dead-letter store must be chosen
  explicitly; in-memory dead letters lose data at a restart, so there is no default until 11C.
* **The actor's "on behalf of"** is the envelope actor's *original* subject: `Kind:id:for` → `for`, else `id`
  (`Message.ActorSubject`), so a message published by a reaction that acted for alice is consumed "for alice", not "for
  Reactions.X".
* **`MessagingHost` declares only subscriptions** (`Prepare([], subscriptions)`); the topics a system publishes are
  declared by the publisher in 11B.
* **The worker's row handlers** (§10) are 11B; nothing in `Tarol.Sagas` or `Tarol.Changes` changed here except the
  Validations analyzer (below).
* **`InMemoryTransport.Consume` waits on a signal or the poll interval** of the `TimeProvider`; tests drive `RunDue`
  through `MessageTest.Drain` instead, so a standing clock never blocks.

### 15.3 Changes against steps 7–10

* `Tarol.Validations` analyzer: TVAL006 is exempt inside `[Consumes]` factories of `Tarol.Messaging` (the namespace was
  added to the entry-factory check; test `TVAL006_Exempt_In_A_Consumer_Factory_Of_Messaging`). No public API change.

### 15.4 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Messaging.Generators.Tests` | 18 | snapshot `consumers` (two consumers, two versions, a pinned name, the envelope parameter), the generated code compiles warning-free, nothing without consumers, incrementality (unrelated file, factory body), TMSG001 (5 shapes + not a change + name), TMSG002, TMSG003 (4), TMSG006 (missing, listed, no context), TMSG007 (two names, a shared name) |
| `Tarol.Messaging.Tests` | 61 | every row of §3.1 on the in-memory transport (valid, context, redelivery, two consumers of one contract, v1 + v2 of one event, unknown version, unknown contract, invalid mapping, Conflict retried, NotFound dead-lettered, poison, no envelope, forged tenant/source/authenticated publisher, unknown source, forged actor, re-drive, an exception in a factory, a failing dead-letter store); the envelope (headers, round trip, 9 malformed headers, optional headers, dedup id, actor subject, system of a contract); the transport (fan-out and order, due time, a throwing handler loses nothing, `Consume`); sets and options; `AddMessaging` with a real host; the consumer span and its link; the skill example verbatim |
| `Tarol.Validations.Generators.Tests` | +1 | the TVAL006 exemption |
| `Tarol.Messaging.AotSmoke` | 5 checks | envelope, `MessageTest` (commit, replay, invalid), context, the hosted consumers; Native AOT 0 IL warnings, 5.2 MB |
| `Tarol.Messaging.PackageTests` | 1 | the packed package: its generator and the Changes generator flow, a consumer runs through `MessageTest` |

### 15.5 Skill evaluation checklist (`tarol-messaging`, consumers part)

As §12, rows "consume another system's event", "add v2 of a contract", "a second consumer of a contract", "accept a
partner system", "a message keeps failing", "test two systems". The publication rows follow with 11B.

### 15.6 Suppressions and analyzer configuration

None.

### 15.7 Verification (SDK 11.0.100, 2026-11-15) **[verified]**

`dotnet build Tarol.slnx` 0 warnings, 0 errors; `dotnet format --verify-no-changes` clean; `dotnet test --solution
Tarol.slnx` with Docker: **1129 of 1129** (1049 + 18 generator + 61 runtime + 1 analyzer); `eng/aot-smoke.sh` with
`TAROL_PG`: **14 apps** (13 + `Tarol.Messaging.AotSmoke`), 0 IL warnings, all checks passed; `dotnet pack -c Release` +
`eng/verify-packages.sh`: OK (`Tarol.Messaging` contains `lib/`, the generator under `analyzers/dotnet/cs/`, README,
LICENSE and `skills/tarol-messaging/SKILL.md`; its package consumer runs and lists the skill).

## 16. Implementation: PR 11B (2026-11-15)

`messaging: publications and effects from the outbox`: publications and effects in `Tarol.Messaging` (+ generator), the
worker's row handlers in `Tarol.Sagas`, the outbox rows in `Tarol.Changes` and `Tarol.Persistence`. Owner answer M-16
(effects as handler classes).

### 16.1 Public API

| Type | Package | Role |
|---|---|---|
| `PublishesAttribute<TEvent>` (`Contract`, `Version`) | Tarol.Messaging | the mapping method (M-7) |
| `PublicationInfo` (+ `NameOf`), `PublicationMapper`, `PublicationSet` (`Names`, `Topics`, `Find`, `Map`, `Serialize<T>`, `Combine`, `Empty`; an `IOutboxReactions`) | Tarol.Messaging | the generated set: rows `publish:<contract>@<version>`, the table over static arrays, the map through the app's JSON options |
| `MessagePublisher` (an `IOutboxRowHandler`) | Tarol.Messaging | runs publication rows: map → `Message.Of` → `IMessageTransport.Publish`; declares its topics before the first publish |
| `Message.Of(recorded, contract, version, data, traceparent)` | Tarol.Messaging | the envelope of a committed event |
| `IEffect<TEvent>`, `EffectContext` (`Name`, `Recorded`, `IdempotencyKey`), `EffectSet` (`Add<T>`, `WithServices`, `RowOf`; an `IOutboxRowHandler`) | Tarol.Messaging | effects (S-2, M-16): rows `effect:<name>`, a handler from a service scope per row |
| `MessagingBuilder.Publish(set)`, `.Effect<TEvent, THandler>(name)`, `.Effect<TEvent>(name, factory)` | Tarol.Messaging | registration: `WithOutboxRows` for the store, an `IOutboxRowHandler` service for the worker |
| `MessagingTest`, `MessagingSystem`, `MessagingSystemOptions` (`Reactions`, `Publications`, `Consumers`, `Effects`, `Policy`, `PublishThrough`, `Trust`), `MessagingStep` | Tarol.Messaging | several systems in memory: outbox → transport → consumers → … |
| generator | Tarol.Messaging | `GeneratedPublications.Set`; TMSG004, TMSG005 (error; warning for two prefixes), TMSG006 also for contract records |
| `IOutboxRowHandler` (`Names`, `ActivityName`, `Run`), `OutboxRows` (`Combine`, `Parts`), `ReactionSet.Empty`, `ReactionSet.ActivityName` | Tarol.Changes | an outbox row kind the worker runs; the handlers joined |
| `OutboxReactions.Combine`, `TarolBuilder.WithOutboxRows`, `TarolBuilder.OutboxTable` | Tarol.Persistence | the store's table: reactions and the rows other packages add, order-independent |

### 16.2 Deliberate differences from §6, §7, §10 and §11

* **The worker's row handlers** are an interface in `Tarol.Changes` (`IOutboxRowHandler`, which `ReactionSet` implements),
  not prefixes: the worker dispatches by row name through `OutboxRows`. Claim, head per (stream, row name), backoff, lease,
  `outbox_dead`, links and the log messages are unchanged; only the span name comes from the handler (`reaction <name>`,
  `publish <contract>`, `effect <name>`).
* **Registration is order-independent**: `AddMessaging` adds its rows to the store's table with
  `TarolBuilder.WithOutboxRows` (the stores read `OutboxTable` when they are resolved) and registers its handlers as
  `IOutboxRowHandler` services; the hosted worker joins them with the reactions. `AddReactionWorker()` without reactions
  now uses `ReactionSet.Empty` (an application that only publishes) instead of throwing; a hand-written
  `IOutboxReactions` that is not a `ReactionSet` still throws.
* **The map serializes through the application's `JsonSerializerOptions`** (`AddTarol(AppJson.Default, …)`,
  `PublicationSet.Serialize<T>` via `GetTypeInfo`), like the consumer side's `MessageScope.Payload<T>`, instead of naming a
  context property (`AppJson.Default.AuctionSettledV1`): the generator cannot know which context or property name an app
  uses. A record missing from the context is TMSG006 at build time and an `InvalidOperationException` (retried, then
  `outbox_dead`) at runtime.
* **`ce-causation`** is the causation of the event's operation (what caused the event at the publisher, as 11A's
  `Message.Causation` documents), not the event id as in the probe; the consumer's causation is the message id anyway.
  `ce-subject` is the stream id in `D` format.
* **The publisher declares its topics** (`Prepare(topics, [])`) lazily before its first publish and again after a failed
  publish, so a publishing-only process needs no `MessagingHost`; `MessagingHost` still declares only subscriptions.
* **`AddMessaging` needs a dead-letter store only with consumers** (a publishing-only app has none).
* **Effects have no generator** (M-16): `Effect<TEvent, THandler>(name)` registers the handler as transient (unless it is
  registered) and resolves it from a scope per row; the name is validated at registration (letters, digits, `-`, `_`, `.`).
* **`MessagingTest`** is the two-system harness; `MessageTest` stays the consumer-only one. History given with `Given`
  is neither reacted to nor published (its rows complete without running), as in `ReactionTest`.
* **TMSG003's message** names the attribute (`[Consumes("…", 1)]` or `[Publishes<T>("…", 1)]`); the rule is unchanged.
* **TMSG005 as a warning** (two prefixes) is the error rule reported with a warning severity (one id in the release file).

### 16.3 Changes against steps 7–10

* `Tarol.Persistence`: `OutboxReactions.Combine`; `TarolBuilder.WithOutboxRows`/`OutboxTable`; `UseInMemoryStore` and
  `UseNpgsqlStore` read `OutboxTable` instead of `Reactions` (identical when no rows were added).
* `Tarol.Changes`: `IOutboxRowHandler`, `OutboxRows`; `ReactionSet` implements the interface (`ActivityName`, `Empty`).
* `Tarol.Sagas`: `ReactionWorker` and `ReactionHost` take an `IOutboxRowHandler` (source compatible); the host joins the
  `IOutboxRowHandler` services; `AddReactionWorker()` without reactions (above).
* `Tarol.Validations` analyzer: TVAL006 is exempt inside `[Publishes<T>]` methods of `Tarol.Messaging` (the event's values
  were validated when it was raised); test `TVAL006_Exempt_In_A_Publication_Method_Of_Messaging`.

### 16.4 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Messaging.Tests` | +19 (80) | **round trip** ArtFlow → billing → ArtFlow (settled → invoice + sale → invoice-paid → payment → payment-recorded, unsubscribed); the **envelope** of a committed event and the consumer's context (actor `for alice` over two hops, correlation, causation); the **`publish` span** is the `traceparent`, links to the commit, the consumer's span links to it; a **crash after publish** → published twice, one invoice (replayed); a failing transport → retries → `outbox_dead`; **version order per stream with two worker loops** (4 streams × 12 notes); **dual publish** v1 + v2 → one invoice, v2 buried by the v1-only consumers, one payment from v1 + v2 of invoice-paid; an unsubscribed contract and a `null` mapping; an **effect** down once and crashing after sending → 3 calls, 1 key, 1 mail; an effect's key and context, `Invalid` → `outbox_dead`; given history is not published; the sets (names, topics, table, map, `Combine` and its refusals, malformed names, `Serialize` without metadata), `Message.Of`, `EffectSet` (names, derived events, refusals), `OutboxRows` (join, dispatch, activity names, a name twice); `AddMessaging` with `Publish` + `Effect` on a real host with the reaction worker and no reactions; the skill's publication example verbatim |
| `Tarol.Messaging.Generators.Tests` | +20 (38) | snapshot `publications` (two versions, `internal` and nullable, a base event's row on a derived event, with and without `RecordedEvent`), compiles warning-free, consumers and publications as two files, incrementality (unrelated file, mapping body), TMSG004 (9 shapes + a hidden type), TMSG003 on publications (2), TMSG005 (duplicate; two prefixes as a warning that still generates), TMSG006 for contract records |
| `Tarol.Sagas.Tests` | +2 (29) | a worker without reactions runs a DI-registered row handler; the store's table joins reactions and added rows; the "hand-written table" refusal |
| `Tarol.Validations.Generators.Tests` | +1 | the TVAL006 exemption in `[Publishes<T>]` methods |
| `Tarol.Messaging.AotSmoke` | 8 checks (+3) | publication and effect through `MessagingTest`, the hosted worker publishing and running a DI effect; Native AOT 0 IL warnings, 5.4 MB |
| `Tarol.Messaging.PackageTests` | 1 | the packed generator also emits `GeneratedPublications`; a publication and an effect drained through `MessagingTest` |

### 16.5 Skill evaluation checklist (`tarol-messaging`, publications part)

As §12, rows "publish an own event" (expected `[Publishes<Auction.Settled>("artflow.auction-settled", 1)]` on a static
mapping method, `AddMessaging(…).Publish(GeneratedPublications.Set)` and `AddReactionWorker()`; mistakes: publishing the
domain event, no prefix, no worker) and "send an e-mail once per payment" (expected `IEffect<Auction.PaymentRecorded>`
with `context.IdempotencyKey`, `.Effect<TEvent, THandler>(name)`; mistakes: sending in `Execute` or a reaction, a key that
changes per attempt). Plus: "test two systems together" → `MessagingTest.System(…)`, `Drain()`, `Later(…)`; mistake: a
broker container in unit tests. The skill grew to 9.2 KB (above the ≈ 8 KB guide) with both parts; it stays one skill
because consumers and publications share registration and testing.

### 16.6 Suppressions and analyzer configuration

None.

### 16.7 Verification (SDK 11.0.100, 2026-11-15) **[verified]**

`dotnet build Tarol.slnx` 0 warnings, 0 errors; `dotnet format --verify-no-changes` clean; `dotnet test --solution
Tarol.slnx` with Docker: **1171 of 1171** (1129 + 19 runtime + 20 generator + 2 Sagas + 1 analyzer; the new runtime tests
also 6 times in a row); `eng/aot-smoke.sh` with `TAROL_PG`: **14 apps**, 0 IL warnings each, all checks passed
(`Tarol.Messaging.AotSmoke` 8 checks, 5.4 MB); `dotnet pack -c Release` + `eng/verify-packages.sh`: OK (`Tarol.Messaging`
contains `lib/`, the generator under `analyzers/dotnet/cs/`, README, LICENSE and `skills/tarol-messaging/SKILL.md`; its
package consumer generates and runs a consumer, a publication and an effect). CI of `main` after #31 (run 89): `build`,
`aot-smoke`, `integration` green.


## 17. Implementation: PR 11C (2026-11-15)

`messaging.npgsql: the in-database bus`: the new package `Tarol.Messaging.Npgsql`, and the transport contract suite all
transports share (`tests/Messaging/Shared`).

### 17.1 Public API (new package `Tarol.Messaging.Npgsql`, depends on `Tarol.Messaging` and Npgsql)

| Type | Role |
|---|---|
| `NpgsqlBus` (`IMessageTransport`, `IAsyncDisposable`) | `EnsureSchema`, `Prepare`, `Publish`, `Consume`, `PurgeMessages`, `Pending`, `Schema` |
| `NpgsqlBusOptions` | `Schema` (`bus`), `EnsureSchema`, `Notify`, `PollInterval` (100 ms), `Batch` (16), `Roles` (role → source) |
| `NpgsqlBusSchema` | `Script`, `DeadLettersScript`, `RowLevelSecurityScript` (policy `publish_own_prefix`), `GrantScript`, `Version`, `DefaultSchema` |
| `NpgsqlMessageDeadLetters` (`IMessageDeadLetters`) | `<schema>.messages_dead` (default `tarol`), `EnsureSchema`, `Add`, `List`, `Take` |
| `NpgsqlMessagingBuilderExtensions` | `UseNpgsqlBus(connectionString, options)`, `UseNpgsqlBus(dataSource, options)`, `UseNpgsqlDeadLetters(schema, dataSource, ensureSchema)` |

### 17.2 Deliberate differences from §6, §7 and §11

* **The schema script runs under an advisory lock** (`pg_advisory_xact_lock`), in one transaction: a publisher and the
  consumers of one process prepare at the same moment, and parallel `CREATE … IF NOT EXISTS` race on the catalog. The same
  for `messages_dead`. The bus schema has its own `schema_version` (1); a newer version is refused.
* **`EnsureSchema = false`** for systems that connect as restricted roles: the owner runs the scripts once.
* **`NpgsqlBusSchema.RowLevelSecurityScript` and `GrantScript`** are the shipped guide of §3.2 (the probe's SQL), as
  scripts instead of prose only.
* **A late acknowledgement after a lost lease** changes nothing (it presents the old claim) and is logged (11101).
* **The `LISTEN` connection reconnects** after a failure while the loops keep polling (11102); a failed claim ends
  `Consume` with the exception and `MessagingHost` consumes again after its delay (the deliveries wait).
* **Retention** is a method (`PurgeMessages(olderThan, batch, ct)`, the shape of the store's key purge), not hosted:
  step 15 schedules it with the other purges.
* **Default batch 16** per claim and loop (the probe used 32): the lease covers the whole batch.
* **`UseNpgsqlDeadLetters`** defaults to the `NpgsqlDataSource` that `UseNpgsqlStore(connectionString)` registers and to
  schema `tarol`; the bus from a connection string owns a data source of its own (disposed with it), so the two never
  collide in DI.

### 17.3 Changes against steps 7–10

None in the packages. The CI `integration` job runs `tests/Messaging/Tarol.Messaging.Npgsql.IntegrationTests`.

### 17.4 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `tests/Messaging/Shared` (`TransportContract`, `ContractDomain`) | 14 per transport | every row of §3.1 on a real transport in real time: valid (two consumers of one contract), context (actor, tenant, correlation, causation, every header and the bytes survive, `AuthenticatedAs`), a lost acknowledgement (redelivery replayed), a republish (one commit; dropped by the bus), a contract without a subscription, unknown version and invalid mapping buried at once, a Conflict retried until its precondition commits, NotFound retried, buried and re-driven, poison data with its bytes, forged tenant / source / actor, dual publish v1 + v2 (both kept), order per stream (30 messages), messages waiting for a consumer that starts later, a retry waiting for its delay |
| `Tarol.Messaging.Npgsql.IntegrationTests` | 37 | the contract polling (14) and with NOTIFY (14, the poll at 5 s so the NOTIFY delivers); §3.2: row-level security refuses `billing` → `artflow.*` (42501), its own prefix passes and is authenticated as `billing`, without the policy the stamped role is buried `SourceMismatch`, an unknown role is `role:billing`; a lease that runs out (claimed again, the late answer changes nothing); retries counting attempts; the claim order after reused free space (§5 item 6, 300 messages split across the heap); the schema created by 8 at once, a newer version refused, a bad schema name; retention keeps undelivered messages; dead letters (headers, bytes, poison without headers, taken once); a hosted system on the Npgsql store publishing through its outbox and consuming on the bus with NOTIFY; the skill example verbatim |
| `Tarol.Messaging.Npgsql.AotSmoke` | 6 checks | the scripts; with `TAROL_PG` a hosted system: consumed from the bus, published through the outbox and consumed back, a dead letter in `messages_dead`, the bus drained; Native AOT 0 IL warnings, 14.4 MB (with the Npgsql store and the host) |
| `Tarol.Messaging.Npgsql.PackageTests` | 1 | the packed package: the bus and the dead letters register and resolve, the scripts, the Messaging generator flows |

### 17.5 Skill evaluation checklist (`tarol-messaging-npgsql`)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| two systems on one PostgreSQL exchange messages | `UseNpgsqlBus(connectionString, new NpgsqlBusOptions { Notify = true })`, same `Schema` everywhere | a hand-written queue table and polling loop |
| keep dead letters in the database | `UseNpgsqlDeadLetters()` (after `UseNpgsqlStore(connectionString)`) | in-memory dead letters in production |
| only billing may publish `billing.*` | one role per system, `NpgsqlBusSchema.RowLevelSecurityScript` + `GrantScript`, `EnsureSchema = false`, `Roles` map | trusting `ce-source`; one shared role for all systems |
| keep the bus small | `NpgsqlBus.PurgeMessages(olderThan, batch, ct)` on a schedule | deleting deliveries that are still due |

### 17.6 Suppressions and analyzer configuration

None.

### 17.7 Verification (SDK 11.0.100, 2026-11-15) **[verified]**

`dotnet build Tarol.slnx` 0 warnings, 0 errors; `dotnet format --verify-no-changes` clean; `dotnet test --solution
Tarol.slnx` with Docker: **1208 of 1208** (1171 + 37 in `Tarol.Messaging.Npgsql.IntegrationTests`); the integration project
alone **10 times in a row in Release, 36 of 36 each** (before the skill test was added); `eng/aot-smoke.sh` with `TAROL_PG`:
**15 apps** (14 + `Tarol.Messaging.Npgsql.AotSmoke`), 0 IL warnings each, all checks passed; `dotnet pack -c Release` +
`eng/verify-packages.sh`: OK (`Tarol.Messaging.Npgsql` contains `lib/`, README, LICENSE and
`skills/tarol-messaging-npgsql/SKILL.md`; its package consumer runs and lists the skill).

## 18. Implementation: PR 11D (2026-11-15)

`messaging: NATS JetStream and RabbitMQ transports, the two-system sample`: the new packages `Tarol.Messaging.Nats`
(NATS.Net 3.3.2) and `Tarol.Messaging.RabbitMq` (RabbitMQ.Client 7.2.2), and billing as a second system in
`samples/Sagas` (M-15).

### 18.1 Public API

| Type | Package | Role |
|---|---|---|
| `NatsTransport` (`IMessageTransport`, `IAsyncDisposable`) | Tarol.Messaging.Nats | `Prepare`, `Publish`, `Consume`, `StreamOf`, `Duplicates` |
| `NatsTransportOptions` | Tarol.Messaging.Nats | `Url`, `Username`, `Password`, `Prefix`, `DuplicateWindow` (2 min), `PublishTimeout` (5 s), `ClientName` |
| `NatsMessagingBuilderExtensions` | Tarol.Messaging.Nats | `UseNats(url)`, `UseNats(options)` |
| `RabbitMqTransport` (`IMessageTransport`, `IAsyncDisposable`) | Tarol.Messaging.RabbitMq | `Prepare`, `Publish`, `Consume`, `ExchangeOf`, `QueueOf`, `Unroutable` |
| `RabbitMqTransportOptions` | Tarol.Messaging.RabbitMq | `Uri`, `Prefix`, `StampUserId` (true), `ClientName` |
| `RabbitMqMessagingBuilderExtensions` | Tarol.Messaging.RabbitMq | `UseRabbitMq(uri)`, `UseRabbitMq(options)` |

### 18.2 Deliberate differences from §6, §7 and §11

* **`Prefix`** on both transports: a namespace in front of subjects, streams and durable consumers (NATS) or exchanges and
  queues (RabbitMQ). The contract suite runs every test in a namespace of its own on one broker; environments that share a
  broker use it the same way.
* **NATS: a subscription reads one stream.** A consumer whose contracts span two sources is refused at `Prepare`
  (`ArgumentException`); the probe took the first topic's stream silently.
* **NATS: a publish without an acknowledgement** (no stream, or a forbidden subject) is a `TimeoutException` with a hint;
  the connection's `-ERR Permissions Violation` is logged (11201). `PublishTimeout` defaults to 5 s.
* **RabbitMQ: `StampUserId`** (default true) sets `user_id` to the connection's user, which the broker validates, so
  `Incoming.AuthenticatedAs` is the publishing user: name each system's user like its prefix. With one shared user (the
  sample's Aspire broker) it is turned off.
* **RabbitMQ: another system's exchange** is declared actively when the user may configure it, otherwise passively (it must
  exist: its publisher declares it; until then `Prepare` fails with 404 and the host retries). The probe declared every
  exchange actively, which per-user permissions refuse.
* **RabbitMQ: a broken consumer channel** ends `Consume` with an exception (the host consumes again after its delay); a
  failed acknowledgement is logged (11302) and the broker delivers again.
* **The sample's billing pays in a reaction** (`PayInvoice`), not with a stand-in provider that runs a change and ignores its
  result: the probe's loop lost one payment that way (§5 item 12, C-7). The README states the rule.
* **`Auction.Settled` carries the buyer and the price** in the sample (the publication maps them); an auction without a bid
  publishes nothing (the mapping returns `null`).

### 18.3 Changes against steps 7–10

None in the packages. The CI `integration` job runs both new integration projects; the `aot-smoke` job gets RabbitMQ as a
service and NATS with JetStream as a container (`TAROL_NATS`, `TAROL_RABBITMQ`). `samples/Sagas`: `Billing/`,
`Worker/Messaging.cs`, `Shared/Broker.cs`; the AppHost adds NATS (or RabbitMQ), `billingdb` and billing; `apphost.sh` checks
the loop.

### 18.4 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Messaging.Nats.IntegrationTests` | 18 | the transport contract (14) on `nats:2.11 -js`, a prefix per test; subject permissions (`tests/…/Nats.cs`, the probe's `nats.conf`): billing refused on `artflow.*` with a `TimeoutException` and a logged permission error, accepted on its own prefix; v1 + v2 of one event are two messages and a republish a counted duplicate; one stream per subscription; the skill example verbatim |
| `Tarol.Messaging.RabbitMq.IntegrationTests` | 18 | the transport contract (14) on `rabbitmq:4-management` (a failed first boot is retried with a fresh container), a prefix per test; the probe's users and permissions: billing refused on exchange `artflow` (`ACCESS_REFUSED`), its publish channel recovers, a forged `user_id` refused (`PRECONDITION_FAILED`), a consumer of artflow's exchange declares it passively and sees `AuthenticatedAs = artflow`; an unroutable message is counted as delivered; the skill example verbatim |
| `Tarol.Messaging.Nats.AotSmoke` | 5 checks | names, options; with `TAROL_NATS` a duplicate, a retry after a delay, the envelope; Native AOT 0 IL warnings, 11.1 MB (+5.7 MB over `Tarol.Messaging.AotSmoke`) |
| `Tarol.Messaging.RabbitMq.AotSmoke` | 5 checks | names, options; with `TAROL_RABBITMQ` an unroutable publish, a retry after a delay, the envelope; Native AOT 0 IL warnings, 7.4 MB (+2.0 MB) |
| `Tarol.Messaging.Nats.PackageTests`, `Tarol.Messaging.RabbitMq.PackageTests` | 1 each | the packed packages register and resolve |
| `samples/Sagas` | `apphost.sh` | ArtFlow → billing → ArtFlow, 5 of 5, JIT with NATS, JIT with RabbitMQ, Native AOT with NATS (README) |

### 18.5 Skill evaluation checklist (`tarol-messaging-nats`, `tarol-messaging-rabbitmq`)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| connect two systems over NATS | `UseNats(new NatsTransportOptions { Url, Username, Password })`, one user per system with publish on `<prefix>.>` | `EnsureSuccess()` on an ack; `Nats-Msg-Id` = event id; one consumer over two sources |
| connect two systems over RabbitMQ | `UseRabbitMq(uri)` with a user named like the prefix; write only on its exchange | one shared user with `StampUserId = true`; a delayed-message plugin |
| a publish to NATS times out | check the user's subject permissions (log 11201) | raising the timeout |
| the sample with RabbitMQ | `ARTFLOW_BROKER=rabbitmq` | a database and a project of the same name in the AppHost |

### 18.6 Suppressions and analyzer configuration

None.

### 18.7 Verification (SDK 11.0.100, 2026-11-15) **[verified]**

`dotnet build Tarol.slnx` 0 warnings, 0 errors; `dotnet format --verify-no-changes` clean; `dotnet test --solution
Tarol.slnx` with Docker: **1244 of 1244** (1208 + 18 NATS + 18 RabbitMQ); `eng/aot-smoke.sh` with `TAROL_PG`, `TAROL_NATS`
and `TAROL_RABBITMQ`: **17 apps** (15 + the two brokers'), 0 IL warnings each, all checks passed; `dotnet pack -c Release` +
`eng/verify-packages.sh`: OK (both packages contain `lib/`, README, LICENSE and their skill; their package consumers run).
`samples/Sagas/apphost.sh … 5`: 5 of 5 round trips with NATS (JIT), with RabbitMQ (JIT) and with the three Native AOT
binaries (NATS), the README's result. The broker integration projects passed on their first full runs (17 + 17, before the
skill tests were added), in the solution run, and **10 times each in a row in Release (18 of 18 every time)**.

## 19. Implementation: PR 11E (2026-11-15)

`messaging.signalr: the UI push`: the new package `Tarol.Messaging.SignalR` (M-3), rebuilt from the old Gateway/Transport
layering on top of the system-to-system messaging. ASP.NET Core is the framework reference; the only package is the SignalR
.NET client (`Microsoft.AspNetCore.SignalR.Client` 11.0.0).

### 19.1 Public API

| Type | Role |
|---|---|
| `UiPushExtensions.PushToUi(messaging, configure)`, `MapMessageHub(endpoints)` | registration: SignalR with `SignalRJson`, the forwarder, the authorizer; the hub at `HubPath` |
| `UiPushOptions` | `Forward(topics)`, `Topics`, `Rules`, `Name` (`UiPush`), `HubPath` (`/tarol/messages`), `TenantClaim`, `Tenant`, `SubjectClaim` |
| `UiPushForwarder` (`BackgroundService`) | the consumer subscription `<app>.<Name>`: trust (M-13), JSON check, `SendAsync` to `<tenant>/<topic>`; `Forward(incoming)`, `Subscription` |
| `MessageHub` (`Hub`, `[Authorize]`) | `Subscribe(topic)`, `Unsubscribe(topic)`, `Publish(topic, data)`, `Group(tenant, topic)`, `MessageMethod` |
| `ITopicAuthorizer`, `TopicOperation`, `TopicRules` (`Allow`, `Subscribe`, `Publish`) | authorization per principal, operation and topic (F3) |
| `HubConnections` | the hub's open connections, aborted when the application stops |
| `PushedMessage`, `SignalRJson` | what clients receive; the source-generated hub JSON (F1) |
| `MessagePushClient` | `Connect`, `Start`, `Subscribe` (→ `IAsyncDisposable`), `Publish`, `Stop`, `State`, `Topics` |

### 19.2 The old findings (inventory §3) and where they went

| Finding | Now |
|---|---|
| F1 no source-generated hub JSON | `SignalRJson`, added by `PushToUi` and `Connect` |
| F2 `CancellationToken` on hub methods | refuted in the probe; the hub methods take none (the connection's token is `Context.ConnectionAborted`) |
| F3 no authentication or topic authorization | `[Authorize]`, `ITopicAuthorizer` for every subscribe and publish, the tenant from the principal |
| F4, F5 unused or ancient packages | none: the framework reference and the SignalR client only |
| F6 the gateway does not implement its port | gone: the forwarder is a consumer of `IMessageTransport` |
| F7 no production connection, the reconnect lost | `MessagePushClient` replays on `Reconnected` (test: server stopped and started again on the same port) |
| F8 subscribe before start | replayed at `Start` (test) |
| F9 a failed subscribe leaves the topic dead | the handler is removed and the exception thrown (test) |
| F10 the map read without the lock | an immutable map swapped with `Interlocked.CompareExchange` |
| F11 unsubscribe removes every handler | a handle per handler; the last one unsubscribes (test) |
| F12–F14, F16 the backplane runner | gone: the transports of 11A–11D |
| F15 no envelope | `Message` (CloudEvents); `PushedMessage` carries id, version, subject, time, sender |
| F17 the `On` handle discarded | kept and disposed with the client |
| F18 handlers serial, one throw skips the rest | each handler isolated and logged (test) |
| F19 `payload.ToArray()` copies | the data is parsed once into a `JsonElement` per message |
| F20 the value-type cast | gone (no `JsonAotProtocol`) |
| F21–F23 names, a test project under `src/`, an empty generator | gone by construction |

### 19.3 Deliberate differences from §7, §10 and §11

* **Client publishes** (`MessageHub.Publish`) exist besides the forwarding: the old plan's scenarios (client → backend →
  same and other clients) need them. They reach the caller's tenant only and carry the server-stamped `Sender`; they are not
  messages between systems (no outbox, no transport).
* **`HubConnections` aborts the connections when the application stops**, and any client that reconnects into the
  shutdown. Without it a graceful stop with live UI clients waited the host's whole shutdown timeout (30 s, measured), because
  the clients' automatic reconnect (first delay 0) opened new WebSocket connections during the shutdown.
* **The client never gives up**: `Connect` reconnects forever (0, 1, 2, 5 s, then every 10 s with jitter) instead of
  SignalR's default policy, which stops after about 42 s (a full-solution run under load once ended a client
  `Disconnected` for good); a connection that still closes for good without `Stop` is started again by the client.
* **A client handle's disposal never throws**: the unsubscribe after a lost connection is best effort (the native smoke run
  found a `WebSocketException` there).
* **The UI push is a notification**: a forwarded message reaches the clients connected at that moment; a send failure is
  retried twice, then dropped and logged. Scale-out needs one forwarder name per web node (README), not a SignalR backplane.
* **Native AOT needs one feature switch in the app** (`Microsoft.AspNetCore.SignalR.Hub.IsCustomAwaitableSupported=false`);
  without it SignalR's server reports IL2026/IL3050 at publish. The package does not set it for the app (no `build/` targets,
  conventions §6); the README and the skill say so.
* **The tests are a plain test project** (`Tarol.Messaging.SignalR.Tests`, Kestrel on a loopback port, no Docker), so they run
  in the `build` job.

### 19.4 Changes against steps 7–10

None.

### 19.5 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Messaging.SignalR.Tests` | 18 | the scenarios of the old `plan-messagingIntegrationTests.prompt.md` on Kestrel with real clients: same-client round trip (sender stamped), other clients of the tenant (another tenant gets nothing), topic isolation, unsubscribe (one handler; the last unsubscribes), **reconnect** (server stopped and started on the same port, subscriptions replayed), a connection without automatic reconnect started again by the client itself, subscribe before start, payload integrity, 50 concurrent publishes, cancellation and shutdown with live clients (under 5 s); forwarding from the transport to the tenant's subscribers (id, sender, subject, data) and not to another tenant; untrusted tenant / source mismatch / non-JSON not forwarded; refused subscribe and publish (`Forbidden`, no handler kept), an invalid topic, an unauthenticated connection (401), a tenant claim that is not a tenant; a failing handler isolated; a handle disposed after the server went away; groups and rules; the skill example verbatim |
| `Tarol.Messaging.SignalR.AotSmoke` | 5 checks | hub, forwarder and client in one native process: subscribe, a publish through the hub, a forwarded message, a refused subscribe, a fast stop with a live client; Native AOT 0 IL warnings, 17.5 MB |
| `Tarol.Messaging.SignalR.PackageTests` | 1 | the packed package: registered, the hub mapped, a client built |

### 19.6 Skill evaluation checklist (`tarol-messaging-signalr`)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| show settled auctions live in the browser | `[Publishes<T>]` + `PushToUi(o => { o.Forward("artflow.auction-settled"); o.Rules.Subscribe("artflow.*"); })`, `MapMessageHub()` | a typed hub; sending from a reaction with `IHubContext` |
| a chat between users of one tenant | `o.Rules.Publish("artflow.chat", role: …)`, `MessagePushClient.Publish` | taking the tenant or the sender from the client |
| a .NET app listens and survives restarts | `MessagePushClient.Connect`, `Subscribe` handles, `Start` | its own reconnect loop; one handler unsubscribing all |
| publish the web app with Native AOT | the `IsCustomAwaitableSupported=false` switch | suppressing IL2026/IL3050 |

### 19.7 Suppressions and analyzer configuration

None.

### 19.8 Verification (SDK 11.0.100, 2026-11-15) **[verified]**

`dotnet build Tarol.slnx` 0 warnings, 0 errors; `dotnet format --verify-no-changes` clean; `dotnet test --solution
Tarol.slnx` with Docker: **1262 of 1262** (1244 + 18 in `Tarol.Messaging.SignalR.Tests`); the SignalR tests also **20 times in
a row in Release while another test suite loaded the machine, all green**; `eng/aot-smoke.sh` with `TAROL_PG`, `TAROL_NATS`
and `TAROL_RABBITMQ`: **18 apps** (17 + `Tarol.Messaging.SignalR.AotSmoke`), 0 IL warnings each, all checks passed; `dotnet
pack -c Release` + `eng/verify-packages.sh`: OK (`Tarol.Messaging.SignalR` contains `lib/`, README, LICENSE and
`skills/tarol-messaging-signalr/SKILL.md`; its package consumer runs and lists the skill). An earlier full run failed once in
the reconnect test (a client gave up under load), which led to the reconnect policy of §19.3.

## 20. Fix: a timed-out restart attempt ended the client's restarts (2026-11-18)

Found in step 17 (`docs/migration/release.md` §4 item 5, §21): `PushTests.After_a_reconnect_the_subscriptions_are_replayed`
failed twice in full suite runs, `client.State` still `Disconnected` after 60 s, and passed alone.

* **Cause** **[verified]**:
  * When a connection closes for good, `MessagePushClient.OnClosed` starts it again in a loop.
  * The loop's inner `catch` excluded every `OperationCanceledException`, so a `TaskCanceledException` from an attempt reached the
    outer `catch`, which ends the loop silently.
  * An `HttpClient` timeout during the negotiate request is such an exception. One timed-out attempt therefore left the client
    disconnected for good, although nobody had stopped it.
  * The reconnect test takes this path when the server's shutdown closes the connection for good, instead of letting it
    reconnect: 1 of 3 runs here showed `Disconnected`, not `Reconnecting`, right after the restart.
* **Reproduced** by the new test `A_timed_out_restart_attempt_does_not_end_the_restarts`:
  * a connection without automatic reconnect, whose next negotiate request throws the `TaskCanceledException` of an `HttpClient`
    timeout, around a server restart;
  * before the fix: `Disconnected` after 60 s, with exactly one failed negotiate.
* **Fix**: the inner `catch` now takes every exception except `OutOfMemoryException` while the client's own `_stopped` token is
  not cancelled, so only `Stop`/`DisposeAsync` end the loop.
* **Verified** **[verified]**:
  * the new test passes 10 of 10;
  * the whole `Tarol.Messaging.SignalR.Tests` project (19 tests) passes 10 of 10 in Release, alone.
* **Public API**: none. **Behaviour**: a client that was not stopped keeps restarting after a timed-out attempt, as its
  documentation always said.

## 21. Fix: a re-drive no longer loses the dead letter (2026-11-18)

**Behaviour change.** `MessageConsumers.Redrive` takes (deletes) the dead letter and then runs it as attempt 1. Two paths lost it:
* a transient failure (a `Conflict`, `Unavailable`, …) returned `Verdict.Retry`, but a re-drive has no transport to deliver it
  again, so the message was in neither the transport nor `messages_dead`;
* an exception during the run (cancellation, a failing dead-letter store) left it nowhere either.

Now a `Retry` verdict buries it again (a new dead letter with the run's reason), and an exception buries it again (the original
reason on cancellation, `Messaging.HostFailed: …` otherwise) before it is rethrown.

**Security.** The re-drive passed `AuthenticatedAs: null`, so a letter given up for `Messaging.SourceMismatch` because the transport
saw another system publish it passed the check (M-13) on a re-drive. The transport's identity is not kept with the letter, and
nothing about a mismatch changes between attempts, so such a letter is now given up again without a run.

Tests: `ConsumerTests.A_dead_letter_redriven_before_the_cause_is_fixed_is_dead_again_not_lost` and
`A_dead_letter_of_a_source_mismatch_is_not_run_again_by_a_redrive` (both fail without the fix).

## 22. Fix: one failed subscription no longer stays dead until a restart (2026-11-18)

**Behaviour change.** `MessageConsumers.Run` returned `Task.WhenAll` over every subscription's `IMessageTransport.Consume`, and
`MessagingHost` declares and consumes again only once that task ends. Each transport ends `Consume` with an exception when its
subscription fails (the Npgsql bus on a claim error, RabbitMQ on a channel shutdown, NATS when the consumer cannot be fetched).
The healthy subscriptions kept running, so the task never ended. The failed subscription was never consumed again and nothing was
logged until shutdown, contrary to the restart the `NpgsqlBus.Consume` remarks promise.

`Run` now stops the other subscriptions when the first one stops and throws its failure (or an `InvalidOperationException` naming
the subscription when it ended without one). The host logs 11004 and, after `RestartDelay`, declares and consumes all of them
again. A cancellation by the caller still stops everything and returns as before. The healthy subscriptions' in-flight handlers
are cancelled with the restart, and their deliveries come back after the lease, as on any restart.

Tests: `HostingTests.When_one_subscription_fails_the_others_are_stopped_and_the_failure_is_thrown` and
`The_host_consumes_every_subscription_again_after_one_failed` (both fail without the fix).

## 23. Fix: the Npgsql bus no longer runs a batch's tail after its lease (2026-11-18)

**Behaviour change.** A bus loop claims up to `Batch` (16) deliveries on one lease (`Subscription.Lease`, 1 min) and handles them
one after another without extending it. With handlers slower than about 4 s the tail of the batch became due again: another
instance (or loop) ran those deliveries at the same time, the first one's ack found its claim gone (11101), and the
per-subscription order broke.

A loop now starts a delivery only while at least half of the lease is left. The rest is handed back unrun (log 11103): due again at
the claim time, so the order holds, and the claim not counted as an attempt. The release goes row by row, because the slim data
source the bus uses has no array support.

Test: `NpgsqlBusTests.A_batch_that_outlived_half_its_lease_hands_its_tail_back_so_nothing_runs_twice` (fails without the fix, with
an attempt-2 duplicate; passed 5 of 5 with it). It uses real time: a 4 s lease and 2.5 s handlers.

## 24. Fix: a refused RabbitMQ retry copy no longer stalls the queue (2026-11-18)

**Behaviour change.** A `Retry` answer acks the delivery after publishing a copy to `<queue>.retry` with `mandatory: true` and
publisher confirms. When the broker refused the copy (a nack, or returned as unroutable: a `PublishException`), the failure was only
logged (11302): the delivery was neither acked nor nacked and the channel stayed open. It held one prefetch slot (prefetch =
concurrency) until the broker's consumer timeout (30 min by default), so with a concurrency of 1 the queue stopped. The delivery is
now nacked with `requeue: true` when the channel is still open; the broker delivers it again (counted as a redelivery).

Test: `RabbitMqTransportTests.A_retry_copy_the_broker_refuses_is_delivered_again_instead_of_stalling_the_queue` (deletes the
retry queue; times out without the fix).

Open: the shared `<queue>.retry` uses per-message TTLs, and RabbitMQ expires only the message at the head of a queue, so one long
backoff holds back every shorter one behind it. Fixing that changes the queue topology (delay tiers or a delayed exchange) and is
left for a decision.

## 25. Fix: a short RabbitMQ retry no longer waits behind a long one (2026-11-18)

**Behaviour change, topology change.** The open item of §24. Every retry copy went into one `<queue>.retry` with a per-message
TTL, and RabbitMQ expires only the message at the head of a queue: an attempt-9 copy with a 4-minute backoff held back every
attempt-1 copy behind it, so the backoff stopped being honoured. Owner's choice (2026-11-18): fixed delay queues, no plugin.

Each subscription now has six delay queues, `<queue>.retry.1s`, `.5s`, `.30s`, `.2m`, `.10m` and `.1h`, quorum queues with a
queue TTL (`x-message-ttl`) that dead-letter back to the queue (at-least-once, `reject-publish`, as before). A retry goes to the
tier nearest its backoff on a log scale, so a delay is rounded: the default policy's attempts wait 1, 1, 5, 5, 30, 30 s, 2, 2,
2, 10 min (about 17 min in all, where it asked for about 13). Every message in a tier has the same TTL, so none waits behind a
longer one. The `<queue>.retry` queue of earlier versions is still declared with its old arguments, so copies already in it flow
back; nothing new goes in, and it can be deleted once empty. The user's permissions need no change (`billing\..*` covers the new
names).

Tests: `RabbitMqTransportTests.A_short_retry_does_not_wait_behind_a_long_one` (1 h and 1 s retries; with the old routing the 1 s
copy is still waiting after 20 s) and `DelayTierTests.A_backoff_goes_to_the_nearest_delay_queue` (10 cases).

## 26. Fix: a connection that closes again during the client's restart is started again (2026-11-18)

**Behaviour change.** `MessagePushClient` restarts a connection that closed for good in a background loop and ignores every
`Closed` event while that loop runs (`_restarting`). When the restarted connection closed again right away (the server was still
shutting down, or closed it after the handshake), its `Closed` was dropped; the loop's `Replay` failed quietly, the loop logged
the restart as done and ended, and the client stayed `Disconnected` for good. This is what made
`PushTests.A_connection_that_closed_for_good_is_started_again_by_the_client` fail now and then under the full suite's load (twice
in this session's runs, after the fix of §20).

The loop now reports a restart only when the connection is still connected after the replay, and tries again otherwise. After the
loop ends it looks once more and starts a new restart if a `Closed` came between its last look and the reset of the flag.

Test: `PushTests.A_connection_that_closes_again_while_the_client_restarts_is_started_again`. A hub filter in the test host closes
the first connection after the restart right after its handshake, so the client's start succeeds and the connection then closes.
Without the fix the client is still `Disconnected` after 60 s; with it the suite passed 5 of 5.

## 27. The event's revision and feed position in the envelope and the UI push (Tarol-Svelte BC-23, 2026-11-21)

**Finding** (Tarol-Svelte `docs/backend/changes.md` BC-23) **[verified]** by the client session against the sample: a pushed
message said `version: 1` for two bids whose view ETags were `"2"` and `"3"` (`Version` is the contract version), and a list
re-read right after a push returned the old row in 19 of 20 runs, because the projection lags the outbox and the message
carried no position for `Tarol-Read-After`.

**Change.**

* `Message.StreamVersion` (`long?`, header `ce-streamversion`): the stream's version after the event
  (`RecordedEvent.Event.Version`), the number a view's strong `ETag` carries. `Message.Of(RecordedEvent, …)` sets it.
* `Message.Position` (`string?`, header `ce-position`): the event's position in the publisher's feed in the text of
  `Tarol-Position` (`<transaction>.<position>`, `Positions.Format` of `Tarol.Changes.AspNetCore`, which `Tarol.Messaging`
  does not reference: `Message` formats it the same way). The new overload `Message.Of(PositionedEvent, …)` sets it. A text,
  not a `GlobalPosition`: it is only meaningful to the publisher's own clients, and a consumer in another system must not
  compare it with its own feed.
* Where the position comes from **[verified by reading]**: the outbox claim already reads the event row with its
  `(tx_id, position)` (`NpgsqlOutbox.Claim` → `RecordedEvents.ReadRaw` → `OutboxRow.Event`, a `PositionedEvent`; the
  in-memory outbox holds the same), but `ReactionWorker` passed only `row.Event.Event` (the `RecordedEvent`) to
  `IOutboxRowHandler.Run`. The new default interface member `IOutboxRowHandler.RunPositioned(pipeline, reaction,
  PositionedEvent, ct)` runs `Run(…, positioned.Event, …)`; the worker calls it; `OutboxRows` forwards it to the part,
  `MessagePublisher` overrides it and builds the message with the position. Reactions and effects keep the default. No
  extra query: the position was already read. (A distinct name, not an overload of `Run`: `Run(…, null!, …)` in a test
  became ambiguous.)
* Which position: the event's own. For the last event of a commit it equals the change answer's `Tarol-Position` (the
  commit's last event, `NpgsqlAggregateStore`'s `CommitPosition`); for an earlier event of a multi-event commit it is
  smaller, and a projection that passed it has that event. **[verified]** on PostgreSQL: the `ce-position` of
  `artflow.auction-settled` equals the `GlobalPosition` its `Append` returned.
* Reading: an absent header is `null` (a message of an older publisher still parses); a malformed `ce-streamversion` or
  `ce-position` reads as `null`, not as a poison message: they are hints, not part of the contract.
* `PushedMessage` gains `long? Revision = null, string? Position = null` at the end; `UiPushForwarder.Forward` fills them
  from `StreamVersion` and `Position`; a client's `MessageHub.Publish` sets both to `null` explicitly. The JSON (web camel
  case, `SignalRJson`) gains `"revision"` and `"position"`, `null` when absent:
  `{"topic":"artflow.bid-placed","id":"…","version":1,"subject":"…","time":"…","sender":"artflow","data":{…},"revision":3,"position":"7341.1000412"}`.
  `MessagePushClient` reads both, and a message of an older server without them (`null`).

**Public API** (generated): `+ Message.StreamVersion`, `+ Message.Position`, `+ MessageHeaders.StreamVersion`,
`+ MessageHeaders.Position`, `+ Message.Of(PositionedEvent, string, int, ReadOnlyMemory<byte>, string?)`,
`+ MessagePublisher.RunPositioned`; `Tarol.Changes`: `+ IOutboxRowHandler.RunPositioned` (default member),
`+ OutboxRows.RunPositioned`; `Tarol.Messaging.SignalR`: `PushedMessage`'s constructor and `Deconstruct` gain `Revision`
and `Position` (**binary breaking**: a caller compiled against the 7-parameter constructor or `Deconstruct` must be
recompiled; source compatible for the constructor, since both parameters are optional), `+ PushedMessage.Revision`,
`+ PushedMessage.Position`, and the generated `SignalRJson.Int64` / `NullableInt64`.

**Behaviour change**: every published message has two more headers (`ce-streamversion`, and `ce-position` when published
by the reaction worker; `MessagePublisher.Run` with a bare `RecordedEvent` has no position); every pushed message has two
more JSON members. A handler that wraps another `IOutboxRowHandler` must forward `RunPositioned` too, or its inner handler
gets no position (`MessagingTest`'s own wrapper does).

**Tests**: `EnvelopeTests` (the two headers in the fixed header list and the round trip;
`A_malformed_stream_version_or_position_reads_as_absent`, 7 cases; `Optional_headers_may_be_absent` reads both as `null`;
`A_committed_event_carries_its_stream_version_and_with_its_feed_position_the_position`);
`PublicationTests.The_envelope_is_the_committed_event_and_the_consumer_continues_its_conversation` (stream version and
the in-memory feed position through the worker); `NpgsqlBusTests.A_hosted_system_publishes_through_its_outbox_and_consumes_on_the_bus`
(PostgreSQL store and bus: `ce-streamversion = "2"`, `ce-position` = the commit's position); `PushTests.A_forwarded_message_carries_the_events_revision_and_feed_position`,
`A_client_receives_its_own_publish_stamped_by_the_server` (both `null`), `Messages_from_the_transport_reach_their_tenants_subscribers`
(an envelope without them: `null`), `The_wire_shape_has_revision_and_position_in_web_camel_case` (the exact JSON, `null`
members, and an older server's JSON still reads).

**Skill evaluation checklist** (`tarol-messaging-signalr`, rule 6): a task "skip pushed bids the view already shows" uses
`PushedMessage.Revision` against the view's `ETag`, not `Version`; a task "refresh the list after a push" sends
`Tarol-Read-After: <Position>`; `null` is handled as unknown (a client's publish).

**Suppressions**: none.

**Verification** (SDK 11.0.100, Docker, 2026-11-21) **[verified]**: `dotnet build Tarol.slnx` 0 warnings, 0 errors;
`dotnet test --solution Tarol.slnx` 2114 passed, 0 failed, 0 skipped; `dotnet format Tarol.slnx --verify-no-changes` clean;
`dotnet pack Tarol.slnx -c Release` and `eng/verify-packages.sh` OK; `eng/aot-smoke.sh` 23 apps, 0 IL warnings each, all
checks passed; `dotnet build samples/Sagas/AppHost` succeeded (its one warning, ASPIRE010, is on `main` too).

## 28. The UI push's topics in the OpenAPI document (BC-25, 2026-11-21)

**Public API change, no behaviour change on the wire.** Requested by Tarol-Svelte (`docs/backend/changes.md` BC-25): the
typed-client generator knew nothing about push topics, so apps hand-typed `'artflow.bid-placed'` and got `unknown` data. The
document now has `x-tarol-topics`; the shape and the sources are in [client-contract.md §24](client-contract.md).

* `Tarol.Messaging`: `PublicationInfo.ContractType`, `.EventType`, `.Stream` (init-only, `null` when not stated, so a hand-built
  `PublicationInfo` still compiles). The generator fills them in `GeneratedPublications`:
  `new(P0, "artflow.bid-placed", 1) { ContractType = typeof(BidPlacedV1), EventType = typeof(Bid.Placed), Stream = "Auction" }`.
  `Stream` is the root of the nearest base declared by `AggregateRoot<T>` (`Event`) or `Entity<TRoot, TSelf>` (`Event`,
  `Created`, `CreatedIn<T>`, `Deleted`); an event that derives from `DomainEvent` directly has none (never guessed).
* `Tarol.Messaging.SignalR`: `UiPushTopic` (`Name`, `Version`, `Stream`, `ContractType`, `Forwarded`, `Subscribe`, `Publish`) and
  `UiPushTopics` (`Topics`, sorted by name), registered by `PushToUi` (`TryAddSingleton`). It reads the publications from
  `TarolBuilder.OutboxRows` when it is resolved, so `WithOutboxRows(GeneratedPublications.Set)` (the sample's API, which writes
  the rows the worker publishes) and `Publish(…)` both count, in any order. Of several versions of a contract the highest is
  described. `Subscribe`/`Publish` say whether a rule of `UiPushOptions.Rules` lets anyone (any user, or a role) do it; `null`
  when the app registered its own `ITopicAuthorizer`. `TopicRules` gained two internal helpers (`ExactTopics`, `Permits`).
* No new package dependency: the document transformer is generated into the app by `Tarol.Changes.AspNetCore`'s endpoint
  generator when the compilation has both `Microsoft.AspNetCore.OpenApi` and `Tarol.Messaging.SignalR.UiPushTopics`.

Tests: `UiPushTopicsTests` (2: forwarded, trusted and client-only topics with the latest version and the rules; unknown rules
with an own authorizer); `PublicationGeneratorTests.The_stream_is_the_root_of_an_entity_event_and_absent_for_a_free_event`; the
`publications` snapshot accepted (the three new properties per row). Suppressions: none.

### 27.1 Skill evaluation checklist (`tarol-messaging-signalr`, added)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| the browser client should know the push topics and their payload types | nothing beyond `PushToUi` + `AddOpenApi(o => o.AddTarolEndpoints())`; read `x-tarol-topics` | a hand-written document transformer; a second list of topic names |
| a forwarded topic has no `schema` in the document | give the `[Publishes<T>]` set to `WithOutboxRows` or `Publish` in the web app | duplicating the contract record in the web app |


## 29. Application events to the UI without an event store (Tarol Atlas, 2026-12-05)

**Requested by** Tarol Atlas, milestone 2 (its ADR-003 §2, `docs/upstream/tarol-app-events.md` there): several editors work in
one edit session (a git branch); every applied edit must reach everyone in that session at once. Atlas keeps its state in git:
no event store, no outbox, no transport. Until now the only way a server-side message reached the hub was `UiPushForwarder`
(an outbox contract carried by a transport, `AddTarol(…).AddMessaging(…).PushToUi(…)`). Design: architecture/messaging.md §10.1.

### 29.1 What an application writes

```csharp
builder.Services.AddAuthentication().AddJwtBearer(…);            // any scheme; the tenant claim is optional
builder.Services.AddAuthorization();
builder.Services.AddUiEvents("atlas", AtlasJson.Default, e =>
{
    e.Keyed<SessionChanged>("session-changed")                  // atlas.session-changed, per session id
     .Keyed<PullRequestStatus>("pull-request-status")
     .Event<LandscapeReloaded>("landscape-reloaded");            // to every subscriber
    e.Rules.Subscribe("atlas.*", "viewer", "editor");
});
builder.Services.AddScoped<ITopicKeyAuthorizer, SessionAccess>(); // "may this user see session X?"
builder.Services.AddOpenApi(o => o.AddUiTopics());                // x-tarol-topics without generated HTTP entries
…
app.MapMessageHub();

await events.Publish(new SessionChanged(id, revision, author, changed), key: id);   // IUiEvents, in-process
```

### 29.2 Decisions (the prompt left them open)

| Question | Decision | Why |
|---|---|---|
| Where the key is in `PushedMessage` | a new `Key` (`string?`), not `Subject` | `Subject` is a stream id: tarol-svelte's view runes filter live topics by it. `Key` is omitted from the JSON when `null`, so every existing message keeps its exact bytes (`The_wire_shape_has_revision_and_position_in_web_camel_case` unchanged). |
| Hub methods for keys | new `SubscribeKey(topic, key)`, `UnsubscribeKey(topic, key)` | SignalR refuses overloaded hub methods and checks the argument count, so `Subscribe(topic, key = null)` would break every client. |
| Subscribing a keyed topic without a key | refused, `Hub.Key` (new code); a key on a topic that is not keyed also | an unkeyed subscription to a keyed topic would receive nothing (groups are per key) and silently look like it works. |
| Key authorization | a new `ITopicKeyAuthorizer` from DI, asked after the topic's `ITopicAuthorizer`; **every** registered one must allow; none registered refuses every key, and `MapMessageHub` throws when keyed topics exist without one | async, fail closed, and it gets the hub call's scope (an app's session store is usually scoped). Kept apart from `ITopicAuthorizer` so the existing interface and `TopicRules` are unchanged and role rules stay the simple case. |
| Client publish to an application event topic | always refused (`Hub.Forbidden`), even with a publish rule | the server owns its events; a client must not forge `atlas.session-changed`. `x-tarol-topics` says `publish: false`. |
| Groups | `<tenant>/<topic>/<key>`; a topic has no `/`, so the key may | (key: 1–200 characters, no control characters) |
| Tenant | `IUiEvents.Publish(…, tenant: …)`, default none (`-/…`); `UiPushOptions.TenantClaim` may be `null` | single-tenant apps with Zitadel or Entra ID have no `tenant` claim and need nothing; an IdP whose own `tenant` claim is no Tarol tenant id would get `Auth.Tenant` on every call, so `null` ignores tenants. |
| One hub with `PushToUi` | `UiPushOptions` is one instance per service collection (`UiPushOptions.Of`); `PushToUi` and `AddUiEvents` configure it in any order | one hub, one set of rules, one `x-tarol-topics`; a topic both forwarded and an event is refused. |
| `x-tarol-topics` without generated entries | `GeneratedUiTopics.AddUiTopics(this OpenApiOptions)`, generated by the messaging generator (in `Tarol.Messaging`) into an app that references `Tarol.Messaging.SignalR` and `Microsoft.AspNetCore.OpenApi` | First built as a method of the SignalR package with a reference to `Microsoft.AspNetCore.OpenApi`: that package's own source generator then flowed into every project referencing the SignalR package without its build targets, and **their build failed** with CS9137 (interceptors) **[verified]** in `Tarol.Messaging.SignalR.Tests`. Generated code against the app's own reference is the pattern `Tarol.Changes.AspNetCore` already follows (TN-24). |
| Presence (who is subscribed) | left out of this step; **added in §30** | it needs per-connection tracking of keyed subscriptions, a join/leave event and its authorization. |
| Durable delivery, replay, backplane, web push | out of scope (as asked) | a client re-reads over HTTP after a reconnect (`onReconnect`). |

### 29.3 Public API (generated: `PublicAPI.Unshipped.txt`) and behaviour

`Tarol.Messaging.SignalR`:

* **New**: `UiEventsExtensions.AddUiEvents(IServiceCollection, string application, JsonSerializerContext json, Action<UiEventsBuilder>)`;
  `UiEventsBuilder` (`Application`, `Hub`, `Rules`, `Event<T>(name, version = 1)`, `Keyed<T>(name, version = 1)`); `UiEvent`
  (`Topic`, `Version`, `Keyed`, `Type`); `IUiEvents.Publish<T>(T data, string? key = null, Option<Id<ITenant>> tenant = default,
  CancellationToken)`; `ITopicKeyAuthorizer`; `MessageHub.SubscribeKey`, `MessageHub.UnsubscribeKey`,
  `MessageHub.Group(tenant, topic, key)`; `HubErrors.Key` (`"Hub.Key"`, also read by `HubErrors.CodeOf`);
  `MessagePushClient.Subscribe(topic, key, handler, ct)`; `PushedMessage.Key`; `UiPushOptions.Events`; `UiPushTopic.Event`,
  `UiPushTopic.Keyed`.
* **Changed (breaking at the binary level)**: `PushedMessage`'s constructor and `Deconstruct` gained `Key` (last, optional:
  source-compatible); `MessageHub`'s constructor gained `IEnumerable<ITopicKeyAuthorizer> keys` (SignalR builds the hub);
  `UiPushOptions.TenantClaim` is `string?`.
* **Behaviour**: `PushToUi` now registers through the shared options (the same services as before, plus `IUiEvents` and
  `TimeProvider.System` with `TryAdd`), and refuses a second call. `MapMessageHub` additionally throws when topics are
  forwarded without `PushToUi` or keyed topics have no `ITopicKeyAuthorizer`. The hub refuses a client's publish to an
  application event topic. Forwarded messages, client publishes and the wire are unchanged.

`Tarol.Changes`: `ContractTopic.Keyed` (init-only, default `false`). `Tarol.Changes.AspNetCore`'s generated topics transformer
writes `"keyed": true` (the three `GeneratedOpenApi` snapshots gained those two lines). `Tarol.Messaging` (generator):
`GeneratedUiTopics` (internal, per assembly, in the assembly's namespace), only with both references.

No new package dependency. No new diagnostic. Log event 11405 (a refused key).

### 29.4 Tests **[verified]**

* `UiEventsTests` (15, real Kestrel, the .NET client, **real JwtBearer** HS256 tokens without a tenant claim, no `AddTarol`):
  keyed event to its key only (also on a raw connection, so the client's own filter cannot hide a leak), typed round trip
  (sender, key, UUIDv7, version, JSON naming), registered version, refused key (no handler kept), role refused before the key
  is asked, unauthenticated 401, `Hub.Key` for missing/extra/invalid keys, unkeyed fan-out, client publish of an event refused
  despite a rule, disposing one key's handler, **reconnect replays keyed subscriptions**, tenant claim scopes the group and none is
  the single-tenant group, `TenantClaim = null`, every key authorizer must allow, `Publish` argument checks.
* `UiEventsRegistrationTests` (8 methods, 9 cases): name/record/duplicate checks, two calls share one hub, `MapMessageHub`'s three refusals,
  `AddTarol` + `PushToUi` + `AddUiEvents` in both orders (one hub delivering both), `AddUiTopics` writes the document (keyed,
  version, schema component), the wire with and without a key.
* `SkillExampleTests.The_skill_example_of_application_events_reaches_the_session`: the skill's new block, verbatim.
* `UiTopicsGeneratorTests` (4): `ui-topics` snapshot, compiles without warnings, nothing without the references, an unrelated
  file regenerates nothing.
* AOT smoke `Tarol.Messaging.SignalR.AotSmoke`: a second server with `AddUiEvents` only (keyed round trip, refused key):
  **0 IL warnings**, 7 of 7 checks. Package consumer `Tarol.Messaging.SignalR.PackageTests`: `AddUiEvents`, and `AddUiTopics`
  compiled from the packed packages (the generator reaches a consumer of the SignalR package).
* **Each check fails when broken** (the code changed, the named test run, the code restored): key authorizers not asked →
  `A_user_the_key_authorizer_refuses…` fails; any one authorizer enough → `Every_registered_key_authorizer_must_allow`; key not
  in the group → `A_keyed_event_reaches…` (first version of the test passed: the client filtered by key; the raw connection
  was added); client may publish an event → `A_client_cannot_publish…`; replay without the key →
  `After_a_reconnect_the_keyed_subscriptions_are_replayed`; no startup check → `MapMessageHub_refuses_keyed_topics…`; `keyed`
  not written → `AddUiTopics_writes…`; tenant claim not optional → `Without_a_tenant_claim_type…`.

### 29.5 Skill evaluation checklist (`tarol-messaging-signalr`, added)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| announce a change to every browser in one edit session, no event store | `AddUiEvents(app, json, e => e.Keyed<T>(…))`, `IUiEvents.Publish(data, key)`, `MapMessageHub` | `AddTarol` + an outbox for UI notifications; `IHubContext<MessageHub>` with hand-made group names |
| only users allowed to see a session receive its events | an `ITopicKeyAuthorizer` in DI plus a role rule | checking in the client; putting the session in the topic name (`atlas.session.<id>`) |
| a .NET or browser client follows one session | `MessagePushClient.Subscribe(topic, key, handler)` / tarol-client `subscribe(topic, key, handler)` | `Subscribe(topic)` on a keyed topic (`Hub.Key`) |
| the typed client should know the events | `AddOpenApi(o => o.AddUiTopics())` and the records' JSON context in the HTTP JSON options | a hand-written transformer; calling it in an app whose `AddTarolEndpoints` writes it already (harmless, twice) |

### 29.6 Suppressions and analyzer configuration

None.

### 29.7 Verification (SDK 11.0.100, 2026-12-05) **[verified]**

`dotnet build Tarol.slnx` (warnings as errors), `dotnet test` of `Tarol.Messaging.SignalR.Tests` (57),
`Tarol.Messaging.Generators.Tests` (44), `Tarol.Changes.AspNetCore.Generators.Tests` (37), `dotnet format --verify-no-changes`,
`eng/aot-smoke.sh`'s publish and run of `Tarol.Messaging.SignalR.AotSmoke` (0 IL warnings), `eng/verify-packages.sh` (all
consumers pass).

## 30. Presence: who is subscribed to a key (Tarol Atlas, 2026-12-05)

Atlas's session bar lists who is in an edit session (its ADR-003 §2, "Presence"; the prompt's item 6, left out of §29). The
hub now lists who is subscribed to each key of a keyed topic, on a presence topic of its own.

### 30.1 What an application writes

```csharp
services.AddUiEvents("atlas", AtlasJson.Default, e =>
{
    e.Keyed<SessionChanged>("session-changed")
     .Presence("session-presence", of: "session-changed");      // who is subscribed to atlas.session-changed, per key
    e.Rules.Subscribe("atlas.*", "viewer", "editor");
});
```

Being in a session = subscribed to `atlas.session-changed` for its key. Seeing who is there = subscribed to
`atlas.session-presence` for the same key: right after the subscribe the caller gets the current list, then the whole list
again whenever a user's first connection joins or its last one leaves (unsubscribe or disconnect). The data is
`UiPresence { users: [{ id, name }] }`, the key is `PushedMessage.Key`, `Revision` grows with every change.

### 30.2 Decisions

| Question | Decision | Why |
|---|---|---|
| What the hub emits | the **whole list** per key on every change, not join/leave deltas | a client that missed a message (reconnect) is right again with the next one; it shows the last one (`live()` keeps the last message). Lists are small (the users of one session). |
| Where | a separate keyed topic `Presence(name, of)`, not messages on the tracked topic | the tracked topic's record and schema stay the application's; the presence topic has its own schema (`UiPresence`) in `x-tarol-topics` (`"presence": "<tracked topic>"`); watching who is there does not make you present (a read-only viewer can show the list without being listed — or subscribe both). |
| Authorization | the presence topic is a keyed topic: its rules and every `ITopicKeyAuthorizer` decide, as for any key | a user sees who is in a session only where it may see the session (Atlas's `atlas.*` rule and `SessionAccess` cover it unchanged). A refused subscribe does not join. |
| Who a user is | id = `UiPushOptions.SubjectClaim` (default `sub`), else SignalR's user identifier (`NameIdentifier`); name = `Identity.Name` (the scheme's name claim). A connection with neither id is not listed | the same identity a client's publish is stamped with; no new option. JwtBearer with `MapInboundClaims` maps `sub` to `NameIdentifier`, which the fallback reads. |
| Several tabs of one user | listed once; leaves with its last connection | "who is here" is about people, not connections. |
| Order | one gate (a `SemaphoreSlim`) per node orders every change with its send, and the caller's first list | SignalR writes the sends of one connection in call order, so a client never gets an older list after a newer one; `Revision` (a per-node counter) shows the order too. |
| Scale-out | per node (the tracker is in memory, like the hub's groups without a backplane) | out of scope as in §29; with a backplane each node would list only its own connections. |
| Who publishes | the hub only: `IUiEvents.Publish(UiPresence)` throws, a client's publish is `Hub.Forbidden` | as every application event. |
| "A file someone else is editing is marked" (ADR-003) | not part of presence | that is application state: publish it as an application event. |

### 30.3 Public API (generated: `PublicAPI.Unshipped.txt`) and behaviour

`Tarol.Messaging.SignalR`: **new** `UiEventsBuilder.Presence(string name, string of)`; records `UiPresence(IReadOnlyList<UiPresenceUser> Users)`
and `UiPresenceUser(string Id, string? Name)`; `SignalRJson.UiPresence` (and its generated `UiPresenceUser`,
`IReadOnlyListUiPresenceUser`); `UiEvent.PresenceOf`; `UiPushTopic.PresenceOf`. **Behaviour**: `MessageHub.SubscribeKey`
joins the key's presence when the topic has one and sends the current list when the topic is a presence topic;
`UnsubscribeKey` and a disconnect leave. Without `Presence(…)` nothing changes (no tracking, no message). `AddUiEvents` with a
presence topic appends the (internal) `UiPresence` JSON context to the HTTP JSON options (`ConfigureHttpJsonOptions`), so the
OpenAPI document has its schema; it adds metadata for that record only.

`Tarol.Changes`: `ContractTopic.Presence` (init-only). The generated topic writers (`AddTarolEndpoints`' and `AddUiTopics`) write
`"presence": "<tracked topic>"`; the four snapshots gained those two lines.

### 30.4 Tests **[verified]**

* `UiPresenceTests` (7, real Kestrel and JwtBearer): a watcher gets the current list, then each join, with names, sorted by id,
  revisions growing; two connections of one user listed once until the last one disconnects; unsubscribing leaves and another
  key hears nothing; presence authorized as its keyed topic (refused key, missing key, a refused subscribe does not join);
  neither a client nor the application publishes presence; after a server restart the replayed subscriptions join again; a
  caller without an id is not listed.
* `UiEventsRegistrationTests`: `Presence` needs a keyed topic registered before, one per topic, not of a presence topic, a
  valid name; `UiPushTopics` describes it; `AddUiTopics` writes `presence` and the `UiPresence` schema.
* AOT smoke: the events-only server has a presence topic, the client gets the current list (**0 IL warnings**, 8 of 8 checks).
* **Each check fails when broken**: no join → 5 tests fail; no current list for a new watcher → 6; a second tab not counted →
  `A_user_with_two_connections…`; no leave on disconnect → the same; no leave on unsubscribe →
  `Unsubscribing_the_topics_key…`; joining before the authorization → `Presence_is_authorized…`; the application may publish
  presence → `Neither_a_client_nor_the_application…`; a caller without an id listed → `A_caller_without_an_id…`. The ordering
  gate has no test that fails without it (a race) **[verified by reading]**.
* `UiEventsTests.A_user_without_a_role…` counted the key authorizer's calls globally and became flaky with the presence tests
  running in parallel; it counts per user now.

### 30.5 Skill evaluation checklist (`tarol-messaging-signalr`, added)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| show who is in an edit session | `e.Presence("session-presence", of: "session-changed")`; clients subscribe to it with the session's key | publishing a hand-made "users" event from connect/disconnect handlers; a hub subclass |
| a user should appear in the list | subscribe to the tracked topic with the key (not only to the presence topic) | expecting a presence watcher to be listed |
| read the list in .NET | `m.Data.Deserialize(SignalRJson.Default.UiPresence)`, the last message wins | adding up join/leave deltas |

### 30.6 Suppressions and analyzer configuration

None.

### 30.7 Verification (SDK 11.0.100, 2026-12-05) **[verified]**

`dotnet build Tarol.slnx` (warnings as errors), all unit tests without Docker (1958 passed), `Tarol.Messaging.SignalR.Tests`
(65, three runs), `Tarol.Messaging.Generators.Tests` (44), `Tarol.Changes.AspNetCore.Generators.Tests` (37),
`dotnet format --verify-no-changes`, `Tarol.Messaging.SignalR.AotSmoke` published with Native AOT (0 IL warnings, 8 of 8
checks), `eng/verify-packages.sh` (OK). The Docker integration suites were not run.

## 31. Publishing with the sender's state; a contracts project shared by contexts (Tarol-Language D-46, 2026-12-07)

The owner decided that bounded contexts talk only through contracts, each context its own project, all sharing one
`<App>.Contracts` project (Tarol-Language `docs/decisions.md` D-46). Contract events are separate records mapped from a
domain event and **enriched with the sender's state**, so receivers need no copies just to learn context.

### 31.1 What an application writes

```csharp
public static class Publications
{
    [Publishes<QualityEvent.Ended>("quality-events.quality-event-ended", 1)]
    public static QualityEventEndedV1 Ended(QualityEvent.Ended e, RecordedEvent r, QualityEvent qualityEvent)
        => new(r.StreamId, qualityEvent.Flow, qualityEvent.Goods, e.End);
}
```

The last parameter is the event's aggregate (the root of its stream, also for an entity's event), as it was right after the
event. `(TEvent, TRoot)` and `(TEvent, RecordedEvent, TRoot)` are allowed; anything else stays TMSG004.

### 31.2 Decisions

| Question | Decision | Why |
|---|---|---|
| Which state | the aggregate as it was right after the event, not the current one | a row is published later and retried: the current state would map different bytes per attempt and leak later changes into an earlier message |
| How it is loaded | at publish time by the reaction worker, `IAggregateHistory.LoadAt(id, version)`: the stored state when the event is the stream's last (one read, the usual case), else a replay of the history up to the event | no schema change (the outbox row stays a name); mapping in the commit would need a payload column and the intermediate states of a multi-event commit |
| Where `LoadAt` lives | a new interface `IAggregateHistory` in `Tarol.Persistence`, implemented by both stores | `IAggregateReader` is implemented outside Tarol; adding a member would break those implementations |
| Publisher without a store | the row throws, is retried and then dead | a misconfiguration must be visible, not a message without its state |
| Sync `PublicationSet.Map` | stays; throws for a publication that needs state | the async overload takes the history |
| Shared contracts project | allowed between the bounded contexts of **one** solution and release; each context its own prefix, project and module | they ship together, so the record can't drift; between separately deployed systems each side still owns its records |

### 31.3 Public API (generated: `PublicAPI.Unshipped.txt`) and behaviour

`Tarol.Persistence`: **new** `IAggregateHistory.LoadAt<T>(Id<T>, long version, OperationContext, CancellationToken)`;
`InMemoryAggregateStore` implements it. `Tarol.Persistence.Npgsql`: `NpgsqlAggregateStore.LoadAt<T>`.

`Tarol.Messaging`: **new** delegate `StatePublicationMapper`; `PublicationSet(…, StatePublicationMapper)`;
`PublicationSet.Map(name, recorded, IAggregateHistory?, json, ct)`; `PublicationSet.StateAt<T>` (generated code);
`PublicationInfo.NeedsState`; `MessagePublisher(set, transport, json, IAggregateHistory?, logger, meters)`.
**Behaviour**: `AddMessaging(…).Publish(…)` passes the registered `IAggregateStore` as the history when it implements
`IAggregateHistory`; `MessagingTest` passes its in-memory store. `PublicationSet.Map(name, recorded, json)` throws
`InvalidOperationException` for a publication with `NeedsState`. Nothing changes for publications without state: the
generator writes the same code as before for an assembly without them (the existing snapshot is unchanged).

`Tarol.Messaging.Generators`: TMSG004 accepts the aggregate as the last parameter and names it in its message; an assembly
with at least one such publication gets an async map (`switch` statement) that loads the state before it maps.

### 31.4 Tests **[verified]**

* Generator: snapshot `publications-state` (an async map, `NeedsState = true`, a publication without state in the same
  set); the generated code compiles without warnings; TMSG004 cases: `(e, Order)`, `(e, r, Order)` accepted;
  `(e, Order, r)`, a parameter that is not the root, four parameters refused.
* `PublicationTests.A_publication_maps_the_aggregate_as_it_was_right_after_the_event_not_as_it_is_now`: five notes commit
  before anything is published; the five messages carry 1…5 notes, the aggregate has 5. **Fails when broken**: with
  `LoadAt` returning the current state this test fails (checked).
* `A_publication_with_state_and_no_store_to_load_it_is_retried_then_dead`: the sync `Map` and the async `Map` without a
  history throw; `NeedsState` set only for the publication that takes state.
* The store contract (`StoreContract.LoadAt_gives_the_aggregate_as_it_was_right_after_one_of_its_events`) runs against the
  in-memory store and PostgreSQL (3 runs, Testcontainers): the first event, a middle one, the last one, a version beyond the
  stream, another tenant, a missing stream, version 0.
* `One_stream_publishes_in_version_order_with_two_worker_loops` now publishes with state from two worker loops.
* AOT smoke (`Tarol.Messaging.AotSmoke`): `AccountCreditedV1` carries the account's balance, through `MessagingTest` and
  through the hosted worker with DI; **0 IL warnings**, all checks pass.

### 31.5 Skill evaluation checklist (`tarol-messaging`, changed; `tarol-application-layout`, changed)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| a contract event should carry the sender's flow and goods that the domain event does not | add the aggregate as the mapping method's last parameter and read it | adding the fields to the domain event only to publish them; loading the aggregate in the method |
| split two bounded contexts of one app into projects | `<App>.Contracts` (records, ports), `<App>.<Context>` each referencing only Contracts, the host referencing all | a context referencing another context's project; one shared module |
| two separately deployed systems exchange a contract | each owns its record | a shared contract package between systems |

### 31.6 Suppressions and analyzer configuration

None.

### 31.7 Verification (SDK 11.0.100, 2026-12-07) **[verified]**

`dotnet build Tarol.slnx` (0 warnings), all unit tests without Docker (2145 passed), `Tarol.Messaging.Generators.Tests`
(51), the store contract's `LoadAt` case against PostgreSQL (Testcontainers, 3 passed), `Tarol.Messaging.AotSmoke`
published with Native AOT (0 IL warnings, all checks pass), `dotnet format --verify-no-changes`, `eng/verify-packages.sh`.

## 32. A consumer that fans out or has nothing to do (Tarol-Language N-28, 2026-12-07)

ThermoSphere's contexts react to each other's contract events (D-46), and some of those reactions fan out over a list the
message carries (a reading judged for several profiled goods) or skip it. Reactions could (R-1, R-2); consumers could not.

* A `[Consumes]` factory may return `TChange?` (`null`: the message is done, `ChangeOutcome.Skipped`) or
  `IEnumerable<TChange>` (or a type implementing it): each element runs with the key (tenant, `consumer:<name>`,
  `<message id>:<element>`), the element being the change's target or its position (`ReactionSet.Element`), exactly as a
  reaction's fan-out. The first failure fails the message; its redelivery replays the elements that committed.
* **New** `MessageScope.ForElement(string element)`. TMSG001's message names the three return shapes. A factory returning
  the change is generated as before (existing snapshots unchanged).
* Tests **[verified]**: `A_fan_out_factory_runs_one_change_per_element_and_a_redelivery_commits_none_again` (fails when
  `ForElement` returns the message's key: checked), `A_factory_that_returns_null_has_nothing_to_do`, snapshot
  `consumers-fan-out`, TMSG001 cases (`Pay?`, `IEnumerable<Pay>`, `List<Pay>` accepted, `IEnumerable<object>` refused).
  Five tests listing this assembly's consumers name the new one. AOT smoke: a fan-out over two accounts, redelivered once
  (0 IL warnings).
* Skill `tarol-messaging` rule 1 names the shapes. Evaluation: "a message lists several orders to update" → a factory
  returning `IEnumerable<TChange>`, not a hand-written loop over the pipeline nor one change that loads several aggregates.

## 33. The in-memory transport counts a delivery until it is acknowledged (Tarol-Language N-31, 2026-12-07)

ThermoSphere's mock environment moves the product's clock only once everything the last step set off has run: it read
`IOutbox.Due` (N-25). With its bounded contexts talking through contract events (Tarol-Language D-46) the work also waits in the
transport, where `InMemoryTransport.Pending` took a delivery off the count as soon as a handler claimed it: while the handler
ran, the count read 0 and the clock moved on before the change committed.

* Behaviour change: `InMemoryTransport.Pending` counts the deliveries being handled too, until the handler answers, like the
  PostgreSQL bus's rows (`NpgsqlBus.Pending`, `Backlog`). No public API change.
* Fix: when a handler throws, the deliveries of that run it had not reached come back as well, in publish order. Before, only
  the one that threw came back (with a new due time) and the rest of the run was lost.
* Tests **[verified]**: `A_delivery_counts_as_pending_until_its_handler_acknowledged_it` (fails on the old count: checked), `A_handler_that_throws_gives_back_the_deliveries_it_had_not_reached` (fails on the old code: 3 was lost).

## 34. Findings changed: the UI hears of a new finding at once (Tarol-Language N-10, ThermoSphere gap 48, 2026-12-08)

ThermoSphere's alerts are findings (`GET /findings`, read at query time, queries.md §11); tarol-svelte's ScreenApp counted them
by re-reading every 15 s. A finding that a write causes now reaches the browser as soon as its projection has the write.

### 34.1 What an application writes

```csharp
builder.Services.AddUiEvents("thermosphere", AppJson.Default, e =>
{
    e.FindingsChanged();                                    // thermosphere.findings-changed, at most once a second per tenant
    e.Rules.Subscribe("thermosphere.findings-changed");     // any signed-in user: the message carries no row data
});
app.MapMessageHub();                                        // with the bearer token read from ?access_token= on the hub's path
```

The projections run in the same process (`AddProjections`, `AddFindings`); nothing else changes. The client re-reads
`GET /findings` on the message (tarol-svelte: ScreenApp's `findings.live`), with `Tarol-Read-After` at its `position`.

### 34.2 Decisions

| Question | Decision | Why |
|---|---|---|
| Where the bridge lives | `Tarol.Messaging.SignalR` references `Tarol.Queries`; `Tarol.Queries` gets a hook (`IProjectionObserver`) and knows nothing of SignalR | no cycle: `Tarol.Queries` depends on `Tarol.Persistence` only, which `Tarol.Messaging.SignalR` already had through `Tarol.Messaging` → `Tarol.Sagas` → `Tarol.Changes`. `Tarol.Changes.AspNetCore` would have dragged SignalR into every HTTP app |
| What triggers it | a written projection batch that changed rows of a projection a rule reads (`FindingRule.Reads`: its row's, and those its rollups count over) | the finding is evaluated when read; "rows changed" is the cheapest correct signal. A copy (`[From]`) is refreshed by the row's own host, so its tenants are told by it |
| What it carries | `FindingsChanged` (an empty record), per tenant, and the batch's position | no row data: which findings changed, and whether the caller may see them, is the re-read's answer (`Read<T>`, `IFindingScope<T>`) |
| How often | the first change of a quiet tenant at once, the rest of a burst as one message at the end of the interval (default 1 s, the infrastructure clock), with the highest position | a rebuild or a burst of readings must not turn into a message per batch; the leading edge keeps "at once" |
| Findings that change with the clock | not told: no write happens. The client keeps its timer | a job that evaluated them would bring back option (c) of queries.md §11 |
| Scale-out | per process, like presence: only the process that runs the projection's batch publishes (with a gate, the runner) | no backplane; a client on another node keeps the timer |

### 34.3 Public API (generated: `PublicAPI.Unshipped.txt`) and behaviour

`Tarol.Queries`: **new** `IProjectionObserver` (`Written(ProjectionWritten)`), record `ProjectionWritten(Projection, Version,
Tenants, Position, State)`, `ProjectionHost.Observers { get; init; }`, `FindingRule.Reads` (abstract; the rule's own
projection first). **Behaviour**: `ProjectionsBuilder.Add<TRow>` and `Add(ISqlProjection)` give every host the
`IProjectionObserver`s in DI. A host tells them after the checkpoint moved, for a written batch with changed rows only; a row
host names the tenants of its changed and referenced (copy) rows, an SQL host the tenants of the batch's events when it
reported rows. An observer that throws is logged (event 12012) and the projection goes on. Without observers nothing changes.

`Tarol.Messaging.SignalR`: **new** `UiEventsBuilder.FindingsChanged(string name = "findings-changed", TimeSpan? every = null)`
and record `FindingsChanged`. It registers an application event (version 1, not keyed; in `x-tarol-topics` with the schema
`FindingsChanged`), an `IProjectionObserver` that publishes it, and the record's JSON in the HTTP JSON options. The package
now references `Tarol.Queries`. An application may publish `FindingsChanged` itself (`IUiEvents.Publish`), e.g. after a job.

### 34.4 Tests **[verified]**

| Project | Tests | What |
|---|---|---|
| `Tarol.Queries.Tests` | +5 (`ProjectionObserverTests`) | a batch names the tenants of the rows it changed and not those of another stream type's events; a batch without changed rows tells nobody; a failing observer stops neither the projection nor the next observer; `AddProjections` gives hosts the observers in DI; `Reads` of a rule with rollups |
| `Tarol.Messaging.SignalR.Tests` | +4 (`FindingsChangedTests`) | a real projection host, hub and .NET clients: the first write reaches the tenant's subscriber at once with the position, not another tenant's; two more writes within the interval arrive as one message after `FakeTimeProvider.Advance(1 s)`, with the latest position; a projection no finding reads sends nothing; registration, `x-tarol-topics`, a second registration and a bad interval refused; the application's own publish |
| `Tarol.Messaging.SignalR.AotSmoke` | +1 check | the empty message through the hub, none for a projection no finding reads; 0 IL warnings |

Red when broken **[verified]**: without the host's call to its observers, 3 of 5 `ProjectionObserverTests` and the end-to-end
test fail (no message within 15 s); without the interval (every change sent at once) the end-to-end test fails (3 messages
where 1 is held back).

### 34.5 Skill evaluation checklist (`tarol-findings`, `tarol-messaging-signalr`, changed)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| the findings count in the menu should update as soon as an alert is raised | `AddUiEvents(…, e => e.FindingsChanged())`, a subscribe rule, `MapMessageHub`; the client re-reads on the topic | publishing the finding rows in the message; a projection or job that stores findings to notify; polling faster |
| a finding that depends on `today` (a certificate expiring) should appear at midnight | keep the client's timer, or publish `FindingsChanged` from a job of the app | expecting the push to tell a change no write caused |
| several web nodes | the push reaches the clients of the node that runs the projections; others keep the timer | promising every client a push without a backplane |

### 34.6 Suppressions and analyzer configuration

None.

### 34.7 Verification (SDK 11.0.100, 2026-12-08) **[verified]**

`dotnet build Tarol.slnx` (0 warnings, 0 errors), `dotnet format Tarol.slnx --verify-no-changes`, all tests without Docker
(2,188 passed), `Tarol.Queries.Npgsql.IntegrationTests` with Docker (74 passed: the hosts' write path with no observers),
`eng/aot-smoke.sh` (every smoke app, 0 IL warnings, all checks pass), `dotnet pack` and `eng/verify-packages.sh` (OK).
The other Docker integration suites were not run for this step.

## 35. Fix: a retry of another system's message is accepted by RabbitMQ (messaging-1, 2026-12-24)

**Behaviour change, security fix.** A retry copy kept the publisher's `user_id`, but the consumer publishes it on its own
connection, and RabbitMQ refuses a `user_id` that is not the connection's user (406, the channel closes). With the documented
setup (one broker user per system, `StampUserId = true`) every transient failure of another system's message therefore ended in
a nack with an immediate redelivery: about 700 runs a second, the attempt stuck at 2, never a dead letter, and with the default
concurrency of 1 nothing else of the queue was handled. The tests did not see it: they published and consumed as one user.

| What | Before | Now |
|---|---|---|
| `user_id` of a retry copy | the publisher's | the consumer's own (none with `StampUserId = false`, and none when the message had none) |
| the publisher (`Incoming.AuthenticatedAs`) on a retry | `user_id` | the header `x-tarol-publisher`, written by the consumer from what it saw |
| when the header counts | - | only on a delivery whose `user_id` is this application's own user, which the broker lets no other system set, whatever `StampUserId` says now, so changing the setting loses no copy. With `StampUserId = false` also on one without a `user_id`: such a message skips the source check anyway, so there the header can only bring the check back |
| a message without `user_id` | not authenticated (`null`) | the same, on every attempt: a retry does not turn it into the consumer's own |
| a producer's `CC` and `BCC` headers | copied, so the copy was routed to them too | removed from the copy, which now carries the consumer's `user_id` and must not reach a queue the producer names |
| a refused copy | nacked at once | logged as an error (11303), held for its backoff (at least 1 s, at most 1 min), then nacked. It holds its prefetch slot meanwhile, so with a concurrency of 1 the queue waits; a refusal concerns the whole subscription (permissions, a deleted retry queue). A retry answered after the consumer stopped or lost its connection is not a refusal: nothing is logged or held, and the broker delivers the message again |
| the attempt of a redelivery | + 1, however often | + the number of earlier deliveries (the larger of `x-acquired-count` and `x-delivery-count`: RabbitMQ 4.1 and earlier do not write the first and pass a producer's own value on, which must not hide the second), so `MaxAttempts` is reached without a copy too. A producer can only raise the count of its own message. A stopped or crashed consumer counts its interrupted delivery, as before |
| the retry channel after a refusal | stayed closed | the next copy opens a new one |

No public API change, no topology change, no permission change.

**Upgrade.** Copies that an earlier version left in the retry queues are read correctly: it could only write copies with the
application's own `user_id` or none, and neither has the new header. The other direction is not compatible: an instance of an
earlier version that takes a new copy sees the consumer's user as the publisher and buries it as `Messaging.SourceMismatch`,
which a re-drive refuses **[verified]** (in review, both builds side by side on one queue with 40 messages of billing: the old one judged 30 a
mismatch, the new one finished 10). Stop the old instances of a consuming application before the new ones start (its queue keeps the
messages). If that is not possible, look for `Messaging.SourceMismatch: … authenticated <this application>` in the dead letters
afterwards and publish those messages again at their source.

**Rolling back** meets the same incompatibility, and stopping one version first does not help: copies wait up to 1 h in the retry
queues. Before rolling back, keep the new version running until the `.retry.*` queues are empty (and, with a backlog, the
subscription's own queue is worked off), otherwise the old version buries those copies.

**Not changed.** A message without a `user_id` still skips the source check (review finding messaging-3). When a missing
`user_id` is refused, apply it to the resolved publisher in `RabbitMqTransport.Handle`: copies of unauthenticated messages have
no `user_id` and no trusted header, so they are refused like the first delivery. RabbitMQ versions that count a nack against
a quorum queue's delivery limit (20 by default) drop a message after that many refused copies; the default `MaxAttempts` of 10
is below it.

Tests (`RetryTests`, two broker users with the documented permissions, `rabbitmq:4-management` 4.4) **[verified]**: billing's
message is retried as billing's, dead-lettered at `MaxAttempts`, and the message behind it is handled meanwhile; the same for a
consumer with `StampUserId = false`; a producer's own `x-tarol-publisher` is ignored, with and without a `user_id`, also after a
retry; no copy goes to a producer's `CC`; copies of an earlier version keep attempt and publisher; refused copies are delayed
and counted; a closed retry channel is opened again; a copy with this application's `user_id` is read with either `StampUserId`; stopping or
disconnecting during a retry logs no 11303. Red on the old code: the retries, the header with a `user_id` and the
refused copies (attempts 1, 2, 2, 2, …). The larger count: with a forged `x-acquired-count` of 1, `rabbitmq:4.1` counted 1, 2, 2, 2, …
before and 1, 2, 3, 4 now (all of `RetryTests` also ran green on 4.1; the suite itself runs 4.4). Red when broken: honouring the header on any message, and copying `CC`.

### 35.1 Skill evaluation checklist (`tarol-messaging-rabbitmq`, added)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| find out who published a retried message | `Incoming.AuthenticatedAs` | reading `user_id` or `x-tarol-publisher` from the broker message |
| restrict a consumer's broker user | write on its own prefix and `amq.default` | removing `amq.default`: every retry is refused (11303) |

## 36. Fix: every message reaches the dead letters at the attempt limit (2026-12-25)

**Behaviour change, security fix.** Two inputs of a publisher made a message fail for ever, whatever `MaxAttempts` said, without a
dead letter; on NATS, where a delayed `Nak` still counts against `MaxAckPending`, nothing behind it was delivered.

| What | Before | Now |
|---|---|---|
| a blank actor subject (`ce-actor: "User: :"`) | `Actor.System` threw outside the guarded run: retried for ever | `Message.ActorSubject` skips a blank part; the message is handled without an `OnBehalfOf` |
| an exception in any step between the envelope and the change | outside the attempt limit | a retry like an exception of the change, buried at `MaxAttempts` |
| a control character in `ce-type` or `ce-source` | read | `Message.From` returns `null`: `Messaging.Malformed` at the first attempt |
| U+0000 in `ce-subject`, `ce-actor` or `traceparent` | read; the dead letter's insert failed (22P05), so the message could never be buried | reads as U+FFFD |
| U+0000 or a lone surrogate in a dead letter's topic, headers or reason (`NpgsqlMessageDeadLetters.Add`) | the insert failed | stored as U+FFFD |
| a character outside the database's encoding there (e.g. a `LATIN1` database) | the insert failed (22P05) | everything that is not ASCII is stored as `?`; the body is always stored as it arrived |

**Not changed: an outage of the dead-letter store loses nothing.** A message that must be buried comes back, also after
`MaxAttempts`, until the store takes it, with the original reason (a re-drive depends on it: `Messaging.SourceMismatch` is never run
again). `IMessageDeadLetters.Add` says so now: a store of your own must throw only when it is unavailable.

No schema change and no public API change. Messages in flight and stored dead letters are read as before.

Tests **[verified]**: `ConsumerTests` (a blank actor; 20 attempts during an outage, then one letter with its reason),
`EnvelopeTests`, `NpgsqlBusTests.A_dead_letter_with_*` (U+0000, a lone surrogate, a `LATIN1` database). Red on the old code, except the
outage, which held before and must go on holding.

## 37. Fix: a RabbitMQ message without a `user_id` is refused (2026-12-25)

**Behaviour change, security fix.** The broker checks `user_id` only when a publisher sends one, and the transport handed a missing one
on as "this transport authenticates nobody", which skips the source check. Every consumer's user has write permission on `amq.default`
(for its retries), so any system could publish straight into any other system's queue, without a `user_id`, as any trusted source.

| What | Before | Now |
|---|---|---|
| no `user_id`, `StampUserId = true` (default) | `AuthenticatedAs = null`: not checked | `AuthenticatedAs = "user:(none)"`: `Messaging.SourceMismatch`; the UI push drops it too |
| the same on a retry (a dead-letter store that was down) | not checked | still `user:(none)`: the copy has no `user_id` and no `x-tarol-publisher` |
| no `user_id`, `StampUserId = false` | not checked | the same: the explicit opt-out for one shared user |
| the application's own retry copies | the authenticated publisher (§35) | the same |

**`amq.default` stays in the documented permissions.** With the check it no longer lets anyone impersonate: a system can still put a
message into another's queue, but only under its own name, and it is a dead letter there. Removing it needs a retry exchange per
application, also as the `x-dead-letter-exchange` of the delay queues; RabbitMQ does not change the arguments of an existing queue, so
that means six new queues per subscription and a migration of the messages in the old ones, against a nuisance that every
system can cause on its own exchange anyway.

**Upgrade.** Every publisher must stamp before the consumers are upgraded: set `StampUserId = true` (or `user_id` in a client of your
own, a shovel or a bridge), let the queues and their `.retry.*` queues run empty (a copy waits up to 1 h), then upgrade. A message without a `user_id` that is still in a queue becomes a
dead letter that a re-drive refuses; publish it again at its source. No topology, permission or public API change.

Tests (`RetryTests`, two broker users with the documented permissions) **[verified]**: a billing message without a `user_id`, sent
through the default exchange, is buried and changes nothing (red on the old code: it was run), and runs with `StampUserId = false`.

| Task given to an agent (`tarol-messaging-rabbitmq`) | Expected API | Mistakes to avoid |
|---|---|---|
| dead letters `authenticated user:(none)` after an upgrade | `StampUserId = true` at the publisher | turning it off at the consumer |

## 38. Fix: a role of the PostgreSQL bus acts only for itself (2026-12-25)

**Behaviour change, security fix.** `publisher` was only a column default, and `GrantScript` granted `INSERT` on every column, so a role
could write `publisher = 'billing'`; the policy looked at the row's `type` only, while the consumer read the contract from the headers.
`GrantScript` also gave every role all rights on `bus.deliveries`. So one system's role could run any consumer as any trusted source,
and delete or replay any other system's deliveries, with the policy, the grants and the `Roles` map in place.

| What | Before | Now |
|---|---|---|
| `GrantScript(role)` | `INSERT` on the table `messages` | revokes that and grants the columns without `publisher` |
| policy `publish_own_prefix` | the prefix of `type` | also `source` and `publisher` = `session_user` (so it holds alone where an old grant stayed) |
| `subscriptions`, `deliveries` | no row-level security | policies `own_subscriptions`, `own_deliveries`: a role sees and changes only `<role>.*` |
| fan-out to other systems | the publisher's statement | trigger `fan_out` on `messages` (`SECURITY DEFINER`, fixed `search_path`); the publisher's statement adds only what it sees, its own, and `ON CONFLICT` makes the two one |
| a contract that is not the topic it arrived on (any transport) | run | buried `Messaging.SourceMismatch: contract … arrived on topic …` |
| `Roles` set, policies missing | silent | warning 11104 at `Prepare` |
| `Pending`, `Backlog` as a role | every subscription | its own |
| `Prepare` for an application not named like its role, with the policies | worked | `InvalidOperationException` that says so (42501 inside) |
| `RowLevelSecurityScript` on a bus with subscriptions of an application no login role is named like | ran | an exception that names it, nothing changed. New: `RowLevelSecurityScript(schema, ownerApplications)` for those that connect as the owner |
| the locks of `RowLevelSecurityScript` | table by table, a deadlock (40P01) with a running claim | all three at once, waits of 200 ms, between which the traffic passes; an exception after 20 s, nothing changed |
| the script | several statements | one (`DO`): applied whole or not at all, also without a transaction |

**Why a trigger** and not a publish function: running publishers of earlier versions keep their statement, which is also the
statement of this version. Under the policies it sees no foreign subscription, so it neither fails nor loses a delivery.

**Upgrade.** The schema version stays 1: `EnsureSchema` changes nothing, because the policies belong to the owner's scripts. First see that
every application connects as a login role of its name, or as the owner: a running one with another name receives nothing once the
policies are there, without an error (its claims find no rows; a batch in flight logs 11101). The script stops on an application
without a role of its name, but cannot see that one connects as another role than its own. Queries, the change of a role, the
rename and the removal of an application that is gone (its rows otherwise grow without limit, since every message is still delivered
to them and never purged) are in the
[README](../../src/Messaging/Tarol.Messaging.Npgsql/README.md#upgrading-from-080-beta5-or-earlier-run-both-scripts-again) **[verified]**.
Then run `RowLevelSecurityScript(schema)` and `GrantScript(role, schema)` for every role again, as the owner, before or after the
deployment of the new version. Waiting deliveries stay **[verified]**. Until then the hole is open and 11104 says so. **Rolling back** the package needs nothing. Requires PostgreSQL 14 (`CREATE OR REPLACE TRIGGER`).

**Not changed, documented.** Every role reads every message and may subscribe to every contract: subscribing is self-service, so
hiding rows a role is not subscribed to would hide nothing. A role cannot purge (it never had the grant): purge as the owner.

New public API: the overload above. Tests (`NpgsqlBusTests`, roles with exactly the scripts' rights, PostgreSQL 17) **[verified]**: the forged publisher, source, delivery
and subscription are 42501, foreign deliveries cannot be seen, changed or deleted, a message in flight and new ones arrive once, on a new schema and
on one with the earlier scripts; `GrantScript` alone takes the column back; the warning; the script refuses to cut off an application; 20 runs beside four publishers and a
consumer without a deadlock, every message once. Red on the old scripts.

| Task given to an agent (`tarol-messaging-npgsql`) | Expected API | Mistakes to avoid |
|---|---|---|
| `RowLevelSecurityScript` names an application without a role | a role of its name, or the overload with `ownerApplications` | creating an unused role only to pass the check: the application then receives nothing |
| secure a bus several systems share | `RowLevelSecurityScript`, `GrantScript` per role, `EnsureSchema = false`, `Roles` | granting `INSERT` on the whole table; `FORCE ROW LEVEL SECURITY`, which stops the fan-out |

## 39. Least-privilege NATS users; a consumer leaves another source's stream alone (2026-12-25)

**Behaviour change, security fix.** The documented permissions gave every system `$JS.API.>`, `$JS.ACK.>` and `_INBOX.>`. With them any
system could add a subject transform or a republish rule and write under another's prefix, and read, purge or delete every stream.
There was no way to grant less, because `Prepare` created or updated the stream of every source involved, foreign ones too.

| What | Before | Now |
|---|---|---|
| another source's stream in `Prepare` | created or **updated** with this application's `MaxAge` and `DuplicateWindow` | created when missing, never updated |
| `NatsTransportOptions.EnsureTopology` (new, default `true`) | - | `false`: `Prepare` declares nothing, checks the consumers and throws `InvalidOperationException` for a missing one or one that lacks a contract |
| `NatsTransportOptions.InboxPrefix` (new, default `_INBOX`) | - | a system's own inbox, so its user can be kept out of the others' |
| documented permissions | `$JS.API.>`, `$JS.ACK.>`, `_INBOX.>` | the [template](../../src/Messaging/Tarol.Messaging.Nats/README.md#least-privilege-one-user-per-system): own subjects, `INFO`, `MSG.NEXT` and `ACK` per own consumer, own inbox |
| a delivery whose `ce-type` is not its subject | run | `Messaging.SourceMismatch` (§38) |

**Upgrade.** Nothing has to change; a system that relied on its consumers to change a publisher's `MaxAge` sets it at the publisher. To
use the template: declare the topology as administrator, deploy the systems with the two options, then replace the permissions.
The administrator's `MaxAge`, `DuplicateWindow` and `Prefix` are then the ones that count, so derive its options from the system's
(`options with { … }`, README): with the defaults a stream that kept messages for ever gets 7 days, and JetStream deletes what is older.

**Measured with a hostile user** (raw protocol and the tests, `nats` 2.11.17 and 2.14.11) **[verified]**:

* `STREAM.UPDATE` on **its own stream only** is enough to forge: `republish` writes its messages under `billing.*`. So the
  template has no stream rights at all, not even on the own stream.
* A pull whose reply is another system's subject puts the message into that stream, but under its original subject, which no
  consumer there filters: it is never delivered. The same with the system's own messages, so consuming one's own contracts is safe.
* The acknowledgement of a publish goes to any reply subject. To another's contract it is noise (no envelope, `Messaging.Malformed`).
  To `$JS.API.STREAM.PURGE.<stream>` it **purges the stream on 2.11.17**; 2.14.11 refuses such a reply. Not fixable in the client.

Tests (`NatsTransportTests`, the secured server is now `nats:2.14` with the template) **[verified]**: the systems publish, retry and
acknowledge; `evil` is refused on 15 publishes, one reply subject and three subscriptions, and nothing changed; a missing or outdated consumer is named;
a foreign stream keeps its `MaxAge`; the administrator's step keeps the settings when its options come from the system's. Red with the old permissions, and when a consumer updates the stream.

| Task given to an agent (`tarol-messaging-nats`) | Expected API | Mistakes to avoid |
|---|---|---|
| restrict a system's NATS user | the template, `EnsureTopology = false`, `InboxPrefix` | `$JS.API.STREAM.UPDATE` "only for its own stream"; `_INBOX.>` |
| deploy a new consumer there | `NatsTransport.Prepare` as administrator first, options derived with `options with { … }` | turning `EnsureTopology` on in the application; new options without the system's `MaxAge` or `Prefix` |

## 40. The hub refuses a caller without a tenant (2026-12-25)

A connection whose token has no tenant claim was put into the groups without a tenant, silently: a client that got a token without the
claim heard what is published without a tenant.

* **New API** (`Tarol.Messaging.SignalR`): `UiPushOptions.RequireTenant` (default `true`).
* **Behaviour change**: without the claim, or with the empty id (`00000000-0000-0000-0000-000000000000`) in it or from `UiPushOptions.Tenant`, subscribe and publish answer `HubException("Auth.Tenant: …")`, and warning 11406 names the claim and
  the option.
* **Upgrade**: an application without tenants sets `RequireTenant = false` (`PushToUi(o => …)`, or `e.Hub` in `AddUiEvents`), or
  `TenantClaim = null`. The HTTP entries have the same setting ([rest.md](rest.md) §26).
* **Suppressions**: none.
* **Tests** **[verified]**: `PushTests.A_caller_without_a_tenant_is_refused`; `UiEventsTests` run the opt-out.

## 41. Fix: the type of a message is the topic it arrived on (messaging-5, 2026-12-25)

**Behaviour change, security fix.** A broker's permissions are per topic, but the UI push and the consumers believed the
envelope's `ce-type`. A system that may publish only `evil.news`, and whose news an application forwards to its UI, could write
`ce-type: artflow.auction-settled` and `ce-source: artflow`: the source was then the application itself, which is trusted for
every tenant, and users of every tenant got the forged message, stamped `sender: artflow`. NATS reports no publisher, and
RabbitMQ none for a message without `user_id`, so nothing else stopped it. A consumer that reads the contracts of two systems
had the same gap between those two (RabbitMQ, the PostgreSQL bus without `Roles`).

| Where | Before | Now |
|---|---|---|
| `UiPushForwarder`, `Incoming.Topic` ≠ `ce-type` | forwarded | dropped and logged (11402) |
| `UiPushForwarder`, a type that is not in `UiPushOptions.Topics` | forwarded | dropped and logged (11402). Reached by a binding or subscription row that an earlier configuration left on the broker, too |
| `UiPushOptions.Forward("artflow.*")` | worked on NATS and RabbitMQ, although only contracts were documented | `ArgumentException`: list every contract |
| `MessageConsumers`, `Incoming.Topic` ≠ `ce-type` | handled as `ce-type` | dead letter `Messaging.SourceMismatch: contract … arrived on …`; as every source mismatch, a re-drive refuses it |

**Upgrade.** Nothing for messages that Tarol publishes: every transport publishes on the type. A publisher or a broker rule of
your own that sends a message on another routing key or subject than its `ce-type` must use the type. An `IMessageTransport` of
your own must report the topic the broker delivered on in `Incoming.Topic`, without a prefix it added itself: it still compiles, but
one that reports a queue name or a prefixed subject has **every** message buried, and a re-drive refuses them. Replace patterns in
`Forward` by the contracts.

**Limit.** A message that comes to a RabbitMQ queue directly (the default exchange, the way a retry copy comes back) has no topic,
so `RabbitMqTransport` reports its `ce-type`. There the broker-checked `user_id` tells who published it, and a message without one is
refused (§37). With `StampUserId = false` nothing tells a forgery apart; the forwarder's list then keeps it to contracts that are
forwarded.

Tests **[verified]**: `PushTests.A_message_whose_type_is_not_the_topic_it_arrived_on_is_not_forwarded`,
`A_type_that_is_not_forwarded_does_not_reach_the_hub` (both red before), `ConsumerTests.A_forged_or_unknown_sender_is_buried("topic")`.

## 42. Fix: a client that does not read no longer holds up presence (messaging-6, 2026-12-25)

**Behaviour change, security fix.** The presence of all keys and tenants of a node had one gate, held while a list was sent. One
client that subscribed to a presence topic and then stopped reading blocked every subscribe, unsubscribe and disconnect on a topic
with presence for the 10 to 14 s until SignalR gave its connection up, and for as long as new such connections came.

* The lock now covers the bookkeeping only and is never held while something is sent. Under it a change gets its revision and its
  list is queued for each connection that watches the key; every connection sends its own queue, one message after the other. So
  each client still gets the lists of a key in the order of their revisions, and a client that does not read delays only itself,
  not even the other clients of its key.
* **A slow client skips lists**: per connection and key only the newest list waits. Every message is the whole list, so it ends with
  the same one. This also bounds what repeated subscribes can queue.
* **`SubscribeKey` no longer waits for the first list.** A client that reads normally still gets it before the call returns, but that
  is no promise: register the handler before the subscribe, as `MessagePushClient` and tarol-svelte do.
* The lists go to the watching connections, no longer to the presence topic's SignalR group. The group still exists.
* A connection that closes while its `SubscribeKey` still runs is taken out of the list; it could stay in it.

No public API change, no client change. Stalled connections are still ended by SignalR's transport, no new timeout.

Tests **[verified]** (`UiPresenceTests`): `A_client_that_does_not_read_delays_nobody_neither_on_its_key_nor_on_another` (a long-polling
client that stops polling; 15.4 s before, below its limit of 5 s now), `A_client_that_reads_slowly_still_gets_the_last_list`,
`Every_watcher_gets_the_lists_in_order_and_ends_with_the_last_one_while_users_join_and_leave_at_once`,
`Unsubscribing_the_presence_topic_ends_its_lists_and_does_not_leave_the_key`.

### 42.1 Skill evaluation checklist (`tarol-messaging-signalr`, added)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| forward all contracts of a system to the UI | `o.Forward("a.x", "a.y")`, every contract | `o.Forward("a.*")`: `ArgumentException` |
| show who is in a session | show the last `UiPresence` | counting messages, or expecting one per join: a slow client skips lists |

## 43. Fix: a dead letter keeps a reason PostgreSQL would refuse (2026-12-25)

The reason of a dead message is cleaned before it is stored, as all reasons:
[persistence.md §37](persistence.md#37-fix-a-failure-is-recorded-whatever-its-reason-says-gapcode-2-2026-12-25).

## 44. Said exactly: the order of publications is per stream and contract (2027-01-01)

The documentation said "in version order per stream". The outbox keeps the order per (stream, row name), and a publication's row is named by its contract: with the four workers of
the default, `artflow.auction-settled` and a later `artflow.payment-recorded` of one auction are published in either order. Nothing changed but the words; a consumer that needs one
before the other answers `Conflict` and is asked again, as across systems. `PublicationSetTests.AddMessaging_publishes_and_runs_effects_on_the_reaction_worker` asserted the order
between the two and failed in 11 of 1500 runs under load; it now asserts what is promised, five messages of one contract in version order, and the two others in any order
**[verified]** (1500 runs; with the outbox's rule of the first row broken, 48 of 300 fail).

## Tatalu round 3

Public API and behaviour changes of this family in round 3 are listed item by item in [tatalu-round-3.md](tatalu-round-3.md).
