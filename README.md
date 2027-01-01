<img src="assets/tarol.svg" alt="" width="96" height="96">

# Tarol

Tarol is a .NET 11 framework for event-sourced Domain-Driven Design:

* **Every change is an event**, so state can always be rebuilt from the event stream.
* **User code stays small**: the plumbing is source-generated, and each generator ships inside its runtime package.
* **Native-AOT ready**: no reflection on the hot path; every package that claims AOT has a smoke app in CI.
* **Persistence on Npgsql**: a thin event store instead of a document database: events, queryable current state,
  lookups and idempotency keys in one transaction, the tenant in every key.

Tarol-Net is the successor of [CLorat/Tarol](https://github.com/CLorat/Tarol). Packages move over one family at a
time; see the [migration plan](docs/migration/plan.md).

## Packages

| Package | Description | Status |
|---|---|---|
| `Tarol` | the meta-package: the 17 in-process packages in one reference, every generator included; add a store (`Tarol.Persistence.Npgsql`, `Tarol.Queries.Npgsql`) and a transport yourself | new (step 17C) |
| `Tarol.StronglyTypedId` | `Id<TEntity>` over UUIDv7, JSON/binding/formatting built in, generator included | migrated |
| `Tarol.Operations` | operations: one cached snapshot of the database numbers (oldest due reaction, dead letters, overdue jobs, projection lag, bus backlog) polled every 15 s and published as gauges on the meter `Tarol.Operations`; health checks in three groups (`live`, `ready`, `tarol`) with `MapTarolHealth`; the admin entry for dead reactions, jobs and messages (keyset pages, re-drive, discard, every act audited) and projection versions with `MapTarolAdmin` behind a required policy; optional retention as `tarol.purge-dead` |
| `Tarol.Options` | `Option<T>` (`T` \| `None`) as a non-boxing C# 15 union, the same for value and reference types; AOT-safe JSON (the value or `null`), analyzer included; no dependencies | migrated |
| `Tarol.Results` | `Result<T>` / `Result` as non-boxing C# 15 unions of a value and a `Violation` (`Invalid` field errors or one `Error`), conversions to and from `Option<T>`; AOT-safe JSON, analyzers included | migrated |
| `Tarol.Kernel` | `OperationContext`: who acts (`Actor`), tenant, correlation and causation as `Id<T>`, AOT-safe JSON; analyzer that keeps the system clock out of your code (inject `TimeProvider`) | migrated |
| `Tarol.Validations` | rules declared once on value objects (`record struct Quantity([Range(1, 100)] int Value)`): generated `Create`, trusting JSON converter, comparisons; `IValidatable` inputs validated with all field errors and input paths as `Invalid`, zero allocation when valid; generator and analyzer included | migrated |
| `Tarol.Primitives` | event-sourced aggregates with child entities: pure-payload events (`sealed record Repriced(decimal Price) : Event;`), generated dispatch, cascade and strict replay, invariants at the hand-off, a given/when/then test helper, stored state (the current state as queryable JSON with every commit, loaded without replay), lifecycles (state enums with declared transitions, generated guards, every step checked at commit); generator and analyzers included | migrated (step 6 done, parts A–C) |
| `Tarol.Persistence` | the aggregate store port: tenant-scoped loads, appends with an expected version and an idempotency key stored in the same commit, unique lookups; an in-memory store for tests that records every event with its operation context and exercises the stored state | new (step 7, PR 7A) |
| `Tarol.Changes` | changes as the entries of an actor into the domain: an input record (`IChange<T>`, `ICreation<T>`) that calls one behaviour; one pipeline (validate before any read, load or `ILoads<T>`, `[Read]` aggregates, permission hook, time read once, invariants, expected version, idempotency key, discard on failure); generated target, reads and typed dispatcher; `ChangeTest` helper; reactions to own events (`[OnEvent<T>]`, generated `GeneratedReactions.Set`) | new (step 7, PR 7B; reactions 9A) |
| `Tarol.Persistence.Npgsql` | the PostgreSQL store on plain Npgsql: one guarded statement per commit (conflicts are results), stored state as queryable JSON, unique lookups, idempotency keys, a gap-free global feed, a shipped SQL schema; the outbox (head-flag claims, scheduled rows, dead letters, opt-in NOTIFY) | new (step 8, PR 8B; outbox 8C, 9B) |
| `Tarol.Sagas` | reactions to own events and sagas: one outbox worker runs every reaction through the change pipeline as the system on behalf of the user (effect once by its key), retries conflicts with backoff, dead-letters what keeps failing; a hosted service with key purging, tracing links and logs; `ReactionTest` for the whole chain in memory; sagas are aggregates whose steps are reactions, timeouts are scheduled reactions | new (step 9, PRs 9A–9C) |
| `Tarol.Security` | authorization of changes with ASP.NET Core: the app's roles mapped onto changes and reads, row rules on the loaded or new aggregate (deny wins), fail closed, checked only for runs with a principal; denials logged and counted; works without a web host | new (step 10, PR 10A) |
| `Tarol.Changes.AspNetCore` | HTTP entries: `[Endpoint]` on a change or a view becomes a generated `RequestDelegate` (route + body bound member by member, context from the principal, `Idempotency-Key`, `If-Match`, `ETag`, problem details), GET by id through views, list queries over projections (filters, sorts, cursor, ETag, read-your-writes), signed webhooks, complete OpenAPI metadata; fails closed | new (step 10, PR 10B; lists 12C) |
| `Tarol.Security.Zitadel` | optional: Zitadel as the identity provider (JwtBearer against the issuer and project; project roles, organisation and machine users mapped onto the role map, the tenant and the actor) | new (step 10, PR 10B) |
| `Tarol.Security.EntraId` | optional: Microsoft Entra ID (Azure AD) as the identity provider (JwtBearer against the v2.0 endpoints of one directory or an allow-list of directories; app roles, mapped groups, the directory and app-only tokens mapped onto the role map, the tenant and the actor) | new |
| `Tarol.Messaging` | messages between systems: `[Consumes(contract, version)]` on a change's factory turns another system's message into a change through the same pipeline, deduplicated by its key (the inbox), retried and dead-lettered like a reaction; `[Publishes<TEvent>(contract, version)]` mapping methods and `IEffect<TEvent>` effects leave through the outbox, run by the reaction worker; CloudEvents envelope, trust per source system and tenant, a transport port with an in-memory transport, `MessageTest`, `MessagingTest` | new (step 11, PRs 11A, 11B) |
| `Tarol.Messaging.Nats` | the NATS JetStream transport: a stream per source, durable pull consumers, dedup by (event, contract, version), delayed retries, subject permissions per system | new (step 11, PR 11D) |
| `Tarol.Messaging.Npgsql` | the in-database message bus: systems on one PostgreSQL exchange messages through a `bus` schema (publish in one statement, deduplicated; claim with `SKIP LOCKED` in publish order; NOTIFY opt-in; the publisher's role stamped by the database, row-level security per contract prefix); dead letters in `messages_dead` | new (step 11, PR 11C) |
| `Tarol.Messaging.RabbitMq` | the RabbitMQ transport: a topic exchange per source, quorum queues, publisher confirms, TTL retry queues, `user_id` as the authenticated publisher | new (step 11, PR 11D) |
| `Tarol.Messaging.SignalR` | the UI push: messages forwarded to SignalR groups per tenant and topic, and an application's own events (`AddUiEvents`, keyed per resource, no event store needed), an authenticated hub that authorizes every subscribe and publish, a .NET client that replays its subscriptions on reconnect | new (step 11, PR 11E) |
| `Tarol.Queries` | projections and read models: a row record with `When(event)` methods under `[Projection]` (generated switch and column map), a hosted projection per read model on the event feed (rows and checkpoint in one guarded batch, idempotent by stream version, rebuild by version), list queries with filters, whitelisted sorts, an opaque cursor, a bounded offset and a page ETag, read-your-writes waits; `ProjectionTest` in memory | new (step 12, PR 12A) |
| `Tarol.Queries.Npgsql` | PostgreSQL read tables: a table per projection version with typed columns and the row as `jsonb`, tenant first in every key and an index per sort, the checkpoint guarded in the same transaction as the rows, building/current while a new version rebuilds, SQL projections in the batch transaction, the `LISTEN` wake-up on the store's feed `NOTIFY` | new (step 12, PR 12B) |
| `Tarol.DataProtection` | data protection: erasure of a data subject everywhere Tarol wrote its data (the key's tombstone, projection re-folds, page caches in every process, personal lookups, an audit row), export of a subject's data opened with that subject's key only, retention that deletes whole streams of a type after N days (`tarol.retention`), the configured master key; `[PersonalData]` itself is sealed by `Tarol.Persistence` |
| `Tarol.Caching` | list page caching in the API process: a decorator of `IReadModels` whose `Search` answers from an in-process page cache, keyed by tenant, projection version and the canonical query, valid exactly while the checkpoint it was read at is current (pushed by `Tarol.Queries.Npgsql`); bounded by entries, bytes and an idle expiry; the meter `Tarol.Caching`; no HybridCache, no output caching |
| `Tarol.Files` | photos and documents next to the event store: events keep a `FileRef`; the content is checked (size, a type sniffed from its first bytes), hashed and encrypted per file under the tenant's key, then written through a swappable blob store (`IBlobStore`; in memory, or PostgreSQL in `Tarol.Files.Npgsql`); files with a scope for the pictures of a text, kept in the transaction of the event that names them; pictures limited and freed from the camera's data without an image library |
| `Tarol.Files.Npgsql` | PostgreSQL blob store of `Tarol.Files`: a `files` header table (`scoped_files` for files with a scope) and the ciphertext in `bytea` chunks, one transaction per file, read chunk by chunk, deleted on a tenant erasure |
| `Tarol.Audit` | the change log: one row per event and changed field with before and after, complete by construction (every member of every event of the added aggregates, `[NotAudited]` to leave one out, `[AuditItem]` for the items of a list, `[AuditRemoved]`, `[AuditTime]`), personal values sealed (erased: `null`), fed from the event feed with the checkpoint, sensitive reads and denials from `Tarol.Security`, `IAuditLog` and `MapAudit`, its own retention; an in-memory store |
| `Tarol.RichText` | formatted text as a value: `FormattedText` (parts with stable ids, one normal form) in events, commands and views; a check against a field's rules and the stored text, a comparison of two versions by part, row and word, plain text, search text and Markdown. Its editor is `@clorat/tarol-richtext` in Tarol-Svelte |
| `Tarol.Plans` | where something is, as values: `PlanSheets` (the drawings of a thing: a floor plan, the sides of a trailer) and `PlaceOnPlan` (a point on one, in the record of what stands there); a check against the stored plan that takes a picture's size from its file, a check whether a place counts, what changed between two versions |
| `Tarol.Audit.Npgsql` | PostgreSQL store of `Tarol.Audit`: rows and last values per projection version with the checkpoint in one transaction, reads and denials in their own table, keyset paging newest first |
| `Tarol.Search` | global search over aggregates and their entities: `[Searchable]` members, documents generated from the loaded aggregate (TSRCH001–TSRCH005), the index fed by a projection host (checkpoint, gate, versions), tenant first, type grants and an audience in the index, personal data only as a blind exact token, erasure and retention reach the index; the port `ISearchIndex`, an in-memory index and `SearchTest` |
| `Tarol.Search.Npgsql` | PostgreSQL full-text search for `Tarol.Search` in the store's database: a `tsvector` per document language (German, English, simple, accents folded), a GIN led by the tenant, ranking within the first 1,000 matches, a trigram typo fallback, counts and snippets, documents and checkpoint in one transaction; needs `pg_trgm`, `btree_gin`, `unaccent` |
| `Tarol.Search.OpenSearch` | the OpenSearch adapter of `Tarol.Search`: an index per version with folding and English/German analysers, Tarol's query syntax, exact counts and highlights; HttpClient with hand-written JSON, no SDK; checkpoints through `ISearchCheckpoints` |
| `Tarol.Search.Typesense` | the Typesense adapter of `Tarol.Search`: a collection per version, English and German stemming with folding, Tarol's query syntax through one `multi_search`, synchronous writes; HttpClient with hand-written JSON, no SDK; the API key from configuration |
| `Tarol.Jobs` | scheduled jobs: `[Scheduled(cron)]` change entries and `IJob` classes run as the system once per occurrence across any number of workers, from one row per (tenant, job) with leased claims, a heartbeat and the occurrence as the idempotency key; our own 5-field Unix cron with IANA zones and Vixie DST rules, missed-run policies, retries and dead jobs, the `Tarol:Jobs:<name>` override, Tarol's maintenance as system jobs, `JobTest` |
| … | | planned (see plan) |

Packages are published to the owner's GitHub Packages feed. Publishing them to nuget.org too is decided (RL-11) and starts with the
first release after the owner has set it up; until then nuget.org has none of ours.

## Quick start

```csharp
using Tarol.StronglyTypedId;

public sealed class Customer { public Id<Customer> Id { get; } = Id<Customer>.New(); }

app.MapGet("/customers/{id}", (Id<Customer> id) => …);   // binds, serializes, no configuration
```

```csharp
using Tarol.Results;

Result<Customer> Find(Id<Customer> id) => store.TryGet(id, out var c) ? c : Error.NotFound<Customer, Id<Customer>>(id);

var response = Find(id) switch
{
    Customer c => TypedResults.Ok(c),
    Invalid i  => TypedResults.ValidationProblem(…),
    Error e    => TypedResults.Problem(statusCode: e.ToHttpStatusCode(), title: e.Code),
};
```

### Consuming the packages from GitHub Packages

The packages are on the owner's GitHub Packages feed. That feed has no vulnerability data, so NuGet
audit reports NU1900, an error with `TreatWarningsAsErrors`; take the audit data from nuget.org (TN-18):

```xml
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="github" value="https://nuget.pkg.github.com/CLorat/index.json" />
  </packageSources>
  <auditSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </auditSources>
  <packageSourceMapping>
    <packageSource key="github"><package pattern="Tarol" /><package pattern="Tarol.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
```

## Build

Requires the .NET SDK 11.0.x (`global.json`).

```bash
dotnet build Tarol.slnx
```

```bash
dotnet test --solution Tarol.slnx
```

```bash
eng/verify-packages.sh
```

```bash
eng/aot-smoke.sh
```

See [CONTRIBUTING.md](CONTRIBUTING.md) and, for coding agents, [AGENTS.md](AGENTS.md).

## Licence

[GNU AGPL-3.0-only](LICENSE). Copyright (C) 2026 Christoph Lorat; see [NOTICE](NOTICE). A commercial licence (for use
under terms other than the AGPL) is available from the copyright holder. Contributions need a signed CLA
([CONTRIBUTING.md](CONTRIBUTING.md)).
