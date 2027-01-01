# Tarol.Persistence

The **aggregate store port** of Tarol, and an **in-memory store** that keeps the same contract for tests and samples.
The change pipeline (`Tarol.Changes`) loads and commits through it; `Tarol.Persistence.Npgsql` implements it for
production. Native-AOT ready. Depends on `Tarol.Primitives` (and through it Kernel, Results, Options, StronglyTypedId).

## Install

```bash
dotnet add package Tarol.Persistence
```

## 30 seconds

```csharp
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Primitives;

var store = new InMemoryAggregateStore(time, stateOptions)          // stateOptions: your JsonSerializerContext's options
    .DefineLookup<Auction>("lot", a => a.Lot);                      // a unique key besides the id

// load (tenant-scoped): None when missing or in another tenant
if (!(await store.Load(id, context, ct)).TryGetValue(out Auction? auction)) return Error.NotFound("Auction.NotFound");
var expected = auction.Version;

// several of one type (IAggregateReader): in the order asked, the missing ones left out; one trip on PostgreSQL
IReadOnlyList<Bidder> bidders = await reader.Load(bidderIds, context, ct);

// decide, check, append with the expected version (and a key for redelivery), then mark committed
var decided = auction.Close(time.GetUtcNow());
if (!decided.IsSuccess || !AggregateChanges.Prepare(auction).IsSuccess) return …;           // discard the instance
var appended = await store.Append(auction, expected, context, new IdempotencyKey(context.Tenant, "payments", "evt_1"), ct);
if (StoreErrors.IsVersionConflict(appended)) return appended;                                // 409: the caller retries
AggregateChanges.Committed(auction);

// redelivery of evt_1: the first outcome, nothing runs
(await store.Seen(new IdempotencyKey(context.Tenant, "payments", "evt_1"), ct)).TryGetValue(out StoredOutcome first);
```

## The contract

| Rule | What it means |
|---|---|
| Tenant isolation | a stream is (tenant from the `OperationContext`, aggregate type, id); another tenant's stream does not exist (`None`), and its lookups do not match |
| Atomic append | events, current state, lookups and the idempotency key are committed together or not at all |
| Expected version | the stream's version at load; `0` = must not exist. Mismatch → `Error.Conflict("Stream.VersionConflict")`, never an exception |
| Idempotency | a key is stored only with a successful commit; `Seen(key)` returns `StoredOutcome(StreamId, Version, Events, Fingerprint)`; a key stored meanwhile → `Idempotency.DuplicateKey`; a key's `Fingerprint` (e.g. a request hash) is stored with it, its identity stays (tenant, scope, key) |
| Text | U+0000 in an event or the state → 400 `Text.Nul`; event text that starts with `tdp1.` → 400 `Text.Reserved`; both name the member (`StoreErrors.InvalidText`) |
| Lookups | unique per (tenant, type, lookup); a key that belongs to another aggregate → `Lookup.Taken`; `Find` of an undefined lookup throws |
| `[Unique]` keys | the aggregate's `T.UniqueKeys` are lookups named `unique:<Name>`, claimed in the same commit, moved when the key changes, dropped in a release state, by the retention and by `IUniqueClaims.DeleteUniqueClaims` (a tenant's erasure); a taken key → the declared `Error.Conflict`; `Find<T>(name, key)` normalizes as declared |
| The caller commits | `Append` never changes the aggregate; call `AggregateChanges.Committed` after success |
| Programming errors throw | uncommitted changes that do not start at `expected + 1` → `ArgumentException` |

## In memory

`InMemoryAggregateStore(TimeProvider, JsonSerializerOptions? stateOptions)` (or `(TimeProvider, InMemoryStoreOptions)`
with state options, codec and lookups) records every event as a `RecordedEvent`
(event id UUIDv7, `RecordedAt` = one time per commit from the clock, the `OperationContext`), exposes `Recorded`,
`History<T>(id, tenant)` and `Loads`. With `stateOptions` it writes the stored state on every commit and loads from it
(`T.ReadState`), falling back to a replay when the state is missing, of another schema or unreadable; `[LoadByReplay]` aggregates
always replay. It is thread-safe; concurrent appends to one stream commit exactly one.

## Events in storage (step 8)

A database store keeps events as (stream type, alias, version, JSON payload). The names come from the Primitives
generator: `T.StreamType` (`[StreamType]` or the snake-cased aggregate name) and `T.EventTypes` (alias, version and
type of every event; `[EventType]` pins an alias). `EventCodec` turns events into payloads and back through your
`JsonSerializerContext`, and upcasts old payloads:

```csharp
// AppJson: [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)] when events hold value objects (TVAL011)
var codec = new EventCodec(ValueObjectJson.Options(AppJson.Default))   // every event listed with [JsonSerializable]
    .Add<Auction>()                                                     // throws now if an event has no metadata
    .Upcast<Auction>(new OpenedV1ToV2());                               // IEventUpcaster: (alias, v1) → (alias, v2)
var lookups = new StoreLookups().Define<Auction>("lot", a => a.Lot);   // share with the production store
var store = new InMemoryAggregateStore(time, new InMemoryStoreOptions { Codec = codec, Lookups = lookups });
```

With a codec the in-memory store sends every event through JSON, as the database does. An unknown alias or version
that no upcaster moves throws on load (events are the truth); a stored state that does not parse, or is from before
a new version of one of the aggregate's events, falls back to a replay. Both stores implement `IEventFeed`: `ReadAll(GlobalPosition after, int limit, ct)` returns every committed
event in commit order with its `GlobalPosition` (transaction, position), the checkpoint of a projection. `Head(ct)` is the
position of the newest commit, also of one a database still leaves out of `ReadAll` while an older transaction is open.

## Reactions and the outbox

`IOutboxReactions` tells a store which reactions an event has, when a scheduled one is due and which reactions are
scheduled; the generated `GeneratedReactions.Set` of `Tarol.Changes` implements it, `OutboxReactions.From(ReactionTable)`
wraps a hand-written table. With `InMemoryStoreOptions.Reactions` (or `NpgsqlStoreOptions.Reactions`) every commit writes
one outbox row per (event, reaction), and `store.Outbox` (`IOutbox`) serves them to a worker:

| Call | Effect |
|---|---|
| `Claim(max, lease, ct)` | due **heads** with their event and `Traceparent`: the oldest row of a (tenant, type, stream, reaction), or any row of a scheduled reaction (by due time) |
| `Complete(row, ct)` | removes it; the next row of its stream becomes the head |
| `Retry(row, at, reason, ct)` | due again at `at`, stays the head (later rows wait) |
| `Extend(row, lease, ct)` | the heartbeat of a row still running: the lease from now |
| `Bury(row, reason, ct)` | moves it to the dead letters; the next row runs |
| `DeadLetters(max, ct)`, `Redrive(id, ct)` | read them; re-drive one behind the rows that waited |
| `Pending(ct)`, `WaitForRows(timeout, ct)` | live rows; wait for a commit or the poll interval |

Each returns `false` after a lost lease. A reason is stored as `FailureReason.Storable(reason)` gives it: no U+0000, which
PostgreSQL refuses, and at most 4000 characters; an outbox of your own does the same. The in-memory outbox follows the same rules, so tests see event → reaction →
change → its reactions with a fake clock; the worker is `Tarol.Sagas`.

## Users directory

`IUserNames` (S-15) keeps the display name of each user id per tenant, so a UI shows a person's name where an event recorded
their id: `Record(tenant, id, name, ct)` (insert or replace; ids up to `UserNames.MaxIdLength` 255, names up to
`UserNames.MaxNameLength` 200 characters), `Record(tenant, UserProfile, ct)` with user name, e-mail address, first and last name,
`Find` and `Profiles(tenant, ids, ct)` (the known ones; unknown ids are left out), `Forget(tenant, id, ct)` (an erasure) and
`ForgetUnseen(before, batch, ct)`. `UseInMemoryStore` registers an `InMemoryUserNames` unless one is registered;
`Tarol.Persistence.Npgsql` stores them in `user_names`. `Tarol.Changes.AspNetCore` records them from the token's claims and
serves `GET /users` (`AddUserNames`, skill `tarol-user-names`).

`AddAdminSettings()` lets an administrator change technical settings while the application runs (`TarolSettings`, `ISettingStore`; served by
`Tarol.Operations`, skill `tarol-operations`).

## Seeds

`TarolStore.SeedIfEmpty(services, name, fill, ct)` fills an empty store once, also before the host starts: it runs the
registered `StorePreparation`s, then `fill` through the store's `IStoreSeed`, only when the store holds no event and no
recorded seed. One caller seeds at a time (a second starting instance waits, then skips), and the seed's start, end and error
are recorded: a seed that stopped half-way cannot continue (its later steps name items by ids only that run knew), so every
later start throws a `SeedIncompleteException` instead of skipping the seed as data in use. Start again on an empty store, or
remove the record to keep the part. A `fill` that failed before it committed any event leaves no record and runs again. `TarolStore.IsEmpty` asks the store, not the feed. `UseInMemoryStore` and `UseNpgsqlStore`
register an `IStoreSeed`; a store without one is asked through its feed, unlocked and unrecorded. `SeedRunner.RunIfEmpty`
(`Tarol.Changes`) uses it.

## Job rows

`IJobRows` (`store.Jobs` here, `NpgsqlJobRows` in `Tarol.Persistence.Npgsql`) holds one row per (tenant, job): the cursor of
the oldest occurrence not yet run, claimed by the job host of `Tarol.Jobs` (docs/architecture/jobs.md §5):

| Call | Effect |
|---|---|
| `Sync(jobs, ct)` | adds declared rows at their first occurrence, recomputes the cursor of a changed schedule, enables, disables (also every row not declared) |
| `Claim(lease, ct)` | **one** enabled row that is due (or has a pending re-drive) and not leased |
| `Move(row, cursor, ct)` | moves the cursor after an occurrence, keeps the claim |
| `Advance(row, cursor, ct)` | moves the cursor and releases the claim (attempts cleared) |
| `Extend(row, lease, ct)` | the heartbeat: the lease from now |
| `Retry(row, at, reason, ct)` | the same occurrence again at `at` |
| `Bury(row, cursor, reason, ct)` | the occurrence to the dead jobs, the cursor on |
| `DeadJobs(max, ct)`, `Redrive(id, ct)` | read them; run one again at the row's next claim |
| `Rows(ct)`, `Overdue(ct)` | the stored rows; the oldest due cursor |

`MaintenanceTask(name, every, run)` registered as a singleton is recurring maintenance of a package (the bus retention of
`Tarol.Messaging.Npgsql`): a job host runs it as a system job once per cluster and registers `IMaintenanceHost`.

Every call after a claim returns `false` once the claim is lost. Times are whole seconds (an occurrence must survive
`timestamptz`); other times throw.

## Unique keys: rebuild

`IUniqueClaims` (both stores; `UseStore` registers it and a `UniqueClaimsEraser`, so `EraseTenant` frees a tenant's keys):
`RebuildUniqueClaims<T>(ct)` recomputes the claims of `T` from its streams, for streams written before a `[Unique]` was
declared or after it changed, and returns `UniqueClaimsRebuild` with every duplicate (`UniqueDuplicate`: the stream that
keeps the key and the others) instead of failing silently. `UniqueClaimsRebuild.Choose` is the choice a third-party store
reuses.

## Personal data (step 16)

`[PersonalData]` fields are sealed in the `EventCodec` after the serializer, as `"tdp1.…"` envelopes (AES-256-GCM, bound
to tenant and subject), and opened before the upcasters. Unmarked aggregates are stored byte for byte as before. Keys
come from the `IKeyStore` port: a data key per (tenant, subject), wrapped by the tenant key, wrapped by the master key
(`IKeyEncryptionKey`, `ConfiguredKeyEncryptionKey`). `InMemoryKeyStore` and `InMemoryStoreOptions.Keys` let tests see
erasure: the fields read as `null`, and new data for the subject fails with `DataProtection.SubjectErased`.
`StoreLookups.DefinePersonal` keeps a blind index (HMAC-SHA256 under the tenant's lookup key) instead of the value. The
contracts `IDataSubjects`, `ErasureParticipant` and `RetentionPolicy` are implemented by `Tarol.DataProtection`.

## Operations contracts (step 15)

`OperationsSignal` (one number of the snapshot `Tarol.Operations` polls), `IDeadLetterSource` (a kind of dead letters the
admin entry pages, re-drives and discards), `DeadLetterQuery` (keyset paging: `After`, `Limit` ≤ 200, `Tenant`, `Name`).
`IOutbox.DeadLetters(query)`, `Discard`, `OldestDue`; `IJobRows.DeadJobs(query)`, `Discard`. `UseStore` registers the
store's dead-letter sources; the in-memory store also its signals.

## AOT

No reflection: loads call the aggregate's generated static `Rehydrate`/`ReadState`, the state is written by generated
code, and JSON goes through the options you pass. The smoke app publishes with 0 IL warnings.

`TarolBuilder` (created by `services.AddTarol(…)` in `Tarol.Changes`) registers one store for the application:
`UseInMemoryStore()` here, `UseNpgsqlStore(…)` in `Tarol.Persistence.Npgsql`, or `UseStore(factory, outbox[, jobs])` for
another implementation; it registers `IAggregateStore`, `IAggregateReader`, `IOutbox`, `IJobRows` (when given) and, when
implemented, `IEventFeed` and `IIdempotencyKeyPurge`.

**The in-memory store is for Development and tests**: it loses every event when the process stops. In a host whose
environment is not Development, `UseInMemoryStore()` logs a warning when the store is created (event id 8020, category
`Tarol.Persistence.InMemoryStore`; a worker or the operations snapshot creates it when the host starts, an API alone with its
first request), `TarolStore.InMemoryOutsideDevelopment(services)` answers the same text, and the
`tarol-store` health check of `Tarol.Operations` is Degraded. A bare `ServiceCollection` without an `IHostEnvironment` (a unit
test) reports nothing. `TarolBuilder.UsesInMemoryStore` says which store was registered; an application that takes its
connection string from configuration registers the store with `UseNpgsqlOrInMemoryStore` (`Tarol.Persistence.Npgsql`), which
refuses to start in memory outside Development.
