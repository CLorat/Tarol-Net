# Persistence: `Tarol.Persistence` (step 7, PR 7A)

The store port and the in-memory store, as decided in the step 7 design ([changes.md](changes.md) C-6, C-8, C-15,
C-16; concept [docs/architecture/changes.md](../architecture/changes.md) §7). Step 8 adds `Tarol.Persistence.Npgsql`; its
design evaluation continues this note from §8. Labels as in the [conventions](../architecture/conventions.md).


> **Changed in step 10A** ([rest.md](rest.md) §14.2): idempotency keys carry an optional fingerprint (column
> `idempotency_keys.fingerprint`, 422 `Idempotency.KeyReused` on reuse); `TarolBuilder`, `UseInMemoryStore`, `UseNpgsqlStore`,
> `IIdempotencyKeyPurge`.

## 1. Origin

A new package, not a port: the old `CLorat/Tarol@6a62f81` has `src/Persistence/Persistence.Marten` (not migrated,
ROADMAP D-1) and no store abstraction the change pipeline could use **[verified by reading]**. The shape comes from the
step 7 probe (`probes/changes/Core/Ports.cs`, `InMemoryAggregateStore.cs`), hardened here.

## 2. Public API (all new)

| Type | Members |
|---|---|
| `IAggregateReader` | `Load<T>(Id<T>, OperationContext, ct) : ValueTask<Option<T>>`; `Find<T>(lookup, key, OperationContext, ct) : ValueTask<Option<Id<T>>>` |
| `IAggregateStore : IAggregateReader` | `Append<T>(T, long expectedVersion, OperationContext, Option<IdempotencyKey>, ct) : ValueTask<Result>`; `Seen(IdempotencyKey, ct) : ValueTask<Option<StoredOutcome>>` |
| `IdempotencyKey` | `(Option<Id<ITenant>> Tenant, string Scope, string Key)`, non-empty scope and key |
| `StoredOutcome` | `(Guid StreamId, long Version, int Events)` |
| `StoreErrors` | `VersionConflict(expected, actual)`, `DuplicateKey(key)`, `LookupTaken(lookup, key)` (all `Error.Conflict`), their codes, `IsVersionConflict(result)` |
| `InMemoryAggregateStore(TimeProvider, JsonSerializerOptions? stateOptions = null)` | the port, plus `DefineLookup<T>(name, keyOf)`, `Recorded`, `History<T>(id, tenant)`, `Loads` |

Differences from the probe and from changes.md §6 (deliberate):
* `Seen` returns `StoredOutcome` (a store type), not `ChangeOutcome`; `Tarol.Changes` maps it.
* The probe's test-only `Index` and `BeforeNextAppend` are gone: lookups are **defined** (`DefineLookup`) and maintained
  on every commit, as the Npgsql store will derive them from the state; races are tested with two loads.
* Lookups are unique: a key that belongs to another aggregate refuses the commit (`Lookup.Taken`); an empty or `null`
  key is not indexed; `Find` of an undefined lookup throws (a programming error, named in the message).
* Uncommitted changes that do not start at `expectedVersion + 1` throw `ArgumentException` (the caller passed the
  version after the behaviour, the most likely mistake), instead of being appended at the wrong version.
* An append with no uncommitted changes succeeds and stores nothing, not even the key.

## 3. Behaviour **[verified]** (`tests/Persistence/Tarol.Persistence.Tests`, 25 tests)

Missing stream → `None`; append + load with state and version; expected 0 on an existing stream → conflict; a stale
expected version → conflict and nothing written; wrong expected version → `ArgumentException`; the aggregate keeps its
uncommitted changes; empty append stores no key; tenant isolation for streams and lookups (and `None` tenant ≠ any
tenant); key stored with the commit, refused when stored meanwhile, not stored on failure, scoped by tenant and scope;
recorded events carry stream id, version, UUIDv7 event id, one `RecordedAt` per commit from the fake clock, and the
operation context; loads read the stored state (with options), replay without options and for `[LoadByReplay]`; state
equals replay; lookups find, move on a changed key, refuse a taken key, are tenant-scoped; undefined lookup throws;
cancellation; 16 concurrent appends to one stream → exactly one commits. Plus the skill example, verbatim.

## 4. Suppressions and analyzer configuration

None.

## 5. Verification (SDK 11.0.100, 2026-11-14)

| Command | Result |
|---|---|
| `dotnet format Tarol.slnx --verify-no-changes` | exit 0 |
| `dotnet build Tarol.slnx` | 0 warnings, 0 errors |
| `dotnet test --solution Tarol.slnx` | 684 total, 0 failed (659 before + 25 `Tarol.Persistence.Tests`) |
| `dotnet build Tarol.slnx -c Release` then `eng/verify-packages.sh` | OK: `Tarol.Persistence.0.0.0-alpha.0.14.nupkg` holds `lib/net11.0/Tarol.Persistence.dll`, `.xml`, `README.md`, `LICENSE`, `skills/tarol-persistence/SKILL.md`; the consumer passes 7/7 and its `project.assets.json` lists `tarol-persistence` and the dependencies' skills; the Primitives generator and Results analyzer reach it |
| `eng/aot-smoke.sh` | 7 apps, each 0 IL warnings; `Tarol.Persistence.AotSmoke` 7/7 natively |

## 6. Skill evaluation checklist (`tarol-persistence`)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| "load an account and deposit" | `Load` → remember `Version` → behaviour → `Prepare` → `Append(…, expected, …)` → `Committed` | expected version taken after the behaviour (`ArgumentException`); `Committed` before `Append` |
| "make a webhook redelivery safe" | `Seen(key)` first; `Append(…, key, …)` | storing the key in a second step; keys without the tenant |
| "find an auction by lot number in a test" | `DefineLookup<Auction>("lot", a => a.Lot)`, `Find<Auction>("lot", …)` | scanning `Recorded`; `Find` without a definition |
| "assert who caused an event" | `store.Recorded[^1].Context.Actor` | putting actor data into the event |
| "handle a concurrent writer" | `StoreErrors.IsVersionConflict(result)` → return 409 / retry later with a fresh load | reusing the stale instance |

## 7. What step 8 must do

Designed in §8–§19 (owner answers §15, implementation §16); the paragraph below is the brief from step 7.


Implement `IAggregateStore` in `Tarol.Persistence.Npgsql` against the contract in the README (tenant in every key and
filter, one transaction for events + state + lookups + key + outbox rows, `Stream.VersionConflict` from the expected
version), decide how lookups are declared for the database (a column, or an expression index on the state JSON), the
key retention, and run this note's behaviour tests against both stores (a shared contract test suite).

---

# Step 8 design: `Tarol.Persistence.Npgsql` (evaluation)

Evaluation of [docs/architecture/persistence.md](../architecture/persistence.md): inventory of the old persistence code,
candidates for the schema, the codec and lookups, probes and measurements against a real PostgreSQL 17, the owner's
decisions, and what the three implementation PRs must do. **Design only**: this PR changes no package code. Probes and
output: [`probes/persistence/`](probes/persistence/), [`output.txt`](probes/persistence/output.txt). Source of the old
code: `CLorat/Tarol@6a62f81`.

## 8. Summary

* **Nothing of the old persistence is ported** **[verified by reading]**: the old aggregate path never wrote events. It
  stored the aggregate object as a Marten document, while the repository read a different snapshot type (old review
  findings 1–3 still hold). The only real event-stream append with an expected version is in the saga store.
* **Decided shape** (P-5, P-6): shared tables `streams` / `events` / `lookups` / `idempotency_keys` / `outbox` with the
  tenant first in every key; one commit is one guarded statement plus guarded follow-ups in one `NpgsqlBatch`; a lost
  race is a row count, not an exception.
* **Codec** (P-2, P-7, P-13): a library `EventCodec` in `Tarol.Persistence` over a generated alias table (`T.Events`,
  `T.StreamType`) and the user's `JsonSerializerContext` with `ValueObjectJson.Resolver` first; upcasters on `JsonObject`.
* **Correct under contention** **[verified]**: 1, 4, 16 and 64 writers on one stream, every guard: versions gapless,
  conflicts mapped to `Stream.VersionConflict`, 0 exceptions leaking.
* **Native AOT** **[verified]**: 0 IL warnings, all 55 functional checks pass natively against PostgreSQL.
* **One contract suite** **[verified]**: 10 tests × 2 stores = 20/20, Testcontainers `postgres:17`, ≈ 4 s.
* **Found while probing**: an untargeted `ON CONFLICT` hides lookup violations; a lost race must not run the rest of
  the batch unguarded; a plain sequence checkpoint loses late commits, and the xmin filter alone is not enough;
  `InMemoryAggregateStore.Load` copies the whole history before checking the state.

## 9. Inventory of the old code **[verified by reading]**

### 9.1 Public API (`src/Persistence/*`, Marten 9.45.0)

| Type | Members | Ref |
|---|---|---|
| `IAggregateRootRepository<T>` | `ValueTask<Result<T>> GetById(Id<T>, ct)`; an empty id returns a fresh tracked instance; no `Add`/`Save` | `Persistence/IAggregateRootRepository.cs:14-21` |
| `IUnitOfWork : IAsyncDisposable` | `IsCommitted`, `IsPoisoned`, `Track<T>`, `MarkForRollback`, `CommitAsync` | `Persistence/IUnitOfWork.cs:36-72` |
| `IUnitOfWorkScope` | `ExecuteAsync(Func<IServiceProvider, CT, Task<Result>>)` (+ generic) | `Persistence/IUnitOfWorkScope.cs:30-39` |
| `IRepositoryInterceptor` | staged/committed hooks per aggregate and event; no transaction passed | `Persistence/IRepositoryInterceptor.cs:40-69` |
| `PersistenceErrors` | `AggregateNotFound`, `UnitOfWorkPoisoned`, `UnitOfWorkDisposed`, `CascadeLimitExceeded`, `PersistenceFailed`, `PostCommitHookFailed` | `Persistence/PersistenceErrors.cs:5-49` |
| `MartenUnitOfWork` (namespace `YourApp.Persistence.Marten`) | the `IUnitOfWork`, cascade loop ≤ 32, one `SaveChangesAsync` | `Persistence.Marten/MartenUnitOfWork.cs:10-232` |
| `MartenSnapshotRepository<T, TSnapshot>` | `GetById` (loads `TSnapshot` document), `RebuildSnapshotFromEvents` | `Persistence.Marten/MartenSnapshotRepository.cs:9-90` |
| `UnitOfWorkScope`, `AddSnapshotAggregate<T, TSnapshot>` | DI scope, the only registration | `MartenUnitOfWorkScope.cs`, `MartenSnapshotRepository.cs:92-99` |
| Sagas: `ISagaStore`, `ISagaOutbox`, `MartenSagaStore` | `CommitAsync(SagaCommit)` with expected version and outbox documents; `ClaimDueAsync/Complete/Retry/DeadLetter` | `src/Sagas/Sagas/Abstractions/Abstractions.cs:17-108`, `Sagas.Persistence.Marten/MartenSagaStore.cs` |

### 9.2 What Marten did that the new store needs

| Concern | Old code | New store |
|---|---|---|
| append + expected version | aggregates: **never** (`session.Store(aggregate)`, `Events.Append` only in a comment, `MartenUnitOfWork.cs:118,292-295`); sagas: `StartStream`/`Append(id, expected + n, …)`, Marten's version is the one *after* the append (`MartenSagaStore.cs:116-119`) | expected = version at load (step 7 contract); guarded statement (P-6) |
| conflicts | sagas match exception **type names** in the chain (`MartenSagaStore.cs:270-295`); aggregates map every exception to `commit.failed` (`MartenUnitOfWork.cs:154-161`) | a row count → `Stream.VersionConflict`; `23505` mapped by constraint name; other errors stay exceptions |
| stream identity | `Guid` only, no stream type, no tenant | `(tenant, type, id)` |
| serialization | Marten STJ with reflection; Marten's default alias (short CLR name) for aggregates | `EventCodec`, source-generated metadata, aliases from Primitives |
| metadata | none for aggregate events; the rebuild overwrites the domain timestamp with Marten's (`MartenSnapshotRepository.cs:81`) | columns per event (P-9), one `RecordedAt` per commit |
| snapshots | "the snapshot is the document"; written only by `RebuildSnapshotFromEvents`; schema hash throws on mismatch, not caught (`MartenSnapshotRepository.cs:44-89`) | stored state on every commit, another schema → replay + rewrite (primitives.md §16) |
| tenancy | none | the tenant first in every key |
| outbox | sagas only, documents, claimed one by one with an optimistic version (no `SKIP LOCKED`) | table rows in the commit, `FOR UPDATE SKIP LOCKED`, head per (stream, reaction) |
| upcasting | the Primitives codec's `IEventUpcaster.TryUpcast(ref alias, ref version, ref payload)` (`src/Primitives/Primitives/EventCodec.cs:39-43`), one instance, not wired into any store | per (alias, version) upcasters on `JsonObject`, chained by the codec |

The old Primitives codec (moved to step 8 by R-2) chose the alias from `[EventType]` or snake case of
`<aggregate>.<containers>.<event>` (`CodecEmitter.cs:48,55-84`), threw `UnknownEventType` / `UnknownEventVersion` for an
unknown alias or version without an upcaster (`CodecEmitter.cs:139-189`), and restored the envelope through
`[UnsafeAccessor]` setters. The new design keeps the alias rule (already in Tarol-Net's Primitives) and the fail-loud
behaviour; the envelope is no longer on the event (domain-core.md §3.3 c), so nothing is restored.

### 9.3 Old review findings (`docs/review/persistence.md` §3) re-verified

| # | Finding | Status at `6a62f81` | In the new design |
|---|---|---|---|
| 1 | events never persisted | holds (`MartenUnitOfWork.cs:118,292-295`) | events are the primary write |
| 2 | UoW writes `T`, repository reads `TSnapshot` | holds | one stream row, written and read by generated `WriteState`/`ReadState` |
| 3 | no optimistic concurrency | holds | P-6 |
| 4 | envelope not deserializable by a user STJ context | no longer applies (envelope `[JsonIgnore]`, columns) | envelope is not on the event |
| 5 | commit not exception-safe, changes cleared before flush | holds (`:279-285` vs `:156`) | `Append` never changes the aggregate; the caller calls `Committed` |
| 6 | `OperationCanceledException` swallowed | holds (`:154-161`) | cancellation propagates |
| 7 | post-commit hook failure reported as failure | holds | no hooks; outbox rows in the commit |
| 8 | second `CommitAsync` drops changes | holds (`:95`) | no unit of work |
| 9, 10 | hooks and dual-write per cascade batch | hold | no cascade |
| 11 | replay overwrites the domain timestamp | holds | business time is payload (time.md); `RecordedAt` is a column |
| 12 | no `Add`/`Save` | holds | `Append` with expected 0 |
| 13 | JasperFx generator runs in consumers | holds for the csproj | no Marten |
| 14 | no DI | holds | constructor over `NpgsqlDataSource`; DI with step 9 |
| 15 | no alias strategy | holds for Marten | Primitives aliases + `T.StreamType` |
| 16–22 | error codes, namespaces, dead references, typos, rebuild in memory | hold | new names; `RebuildStates<T>` streams rows one by one |
| 23 | saga conflict detection by exception type name | holds | step 9 uses this store |

Old tests: 4 NSubstitute + 4 Testcontainers `postgres:16` tests of the snapshot repository only; nothing tests the
unit of work, concurrency or a load-commit-reload round trip (`tests/Persistence/Persistence.Marten.IntegrationTests`).

## 10. Candidates, as ArtFlow user code plus SQL plus library or generated code

### 10.1 Schema (question 1)

**S-A, shared tables (decided, P-5)**: [architecture §2](../architecture/persistence.md#2-schema-p-5-shared-tables-s-a),
full DDL in [`Core/Schema.cs`](probes/persistence/Core/Schema.cs). User code: none (`await store.EnsureSchema(ct)` or the
shipped script). Queries a user can write: `SELECT id FROM tarol.streams WHERE tenant = $1 AND type = 'auction' AND
state->>'lot' = $2`.

**S-B, tables per aggregate type** (not probed):

```sql
CREATE TABLE tarol.auction_streams (tenant uuid, id uuid, version bigint, schema int, state jsonb, PRIMARY KEY (tenant, id));
CREATE TABLE tarol.auction_events  (tenant uuid, stream_id uuid, version bigint, …, PRIMARY KEY (tenant, stream_id, version));
-- the generator (or EnsureSchema<T>()) emits DDL per aggregate; ReadAll = UNION ALL over every *_events table
```

| | S-A | S-B |
|---|---|---|
| DDL | one script, fixed | per aggregate; changes with every new aggregate |
| feed and outbox | one table each | a `UNION` over all event tables, or a shared outbox anyway |
| index size | one index over all streams (type in the key) | smaller per type **[unverified]** benefit |
| tenant in keys | yes | yes |

**Global position** (P-3, P-14): `position bigint identity` + `tx_id xid8 DEFAULT pg_current_xact_id()`; the feed orders
by `(tx_id, position)` ([architecture §9](../architecture/persistence.md#9-the-global-feed-p-3-p-14)).

### 10.2 Codec (question 2)

**K-A (decided, P-7)**: generated table + library codec + user context (architecture §4). What the Primitives generator
adds next to `EventTypeOf` (probe: [`App/Domain.cs`](probes/persistence/App/Domain.cs) `Catalogs`, by hand):

```csharp
// generated into partial class Auction
public static string StreamType => "auction";                    // [StreamType("…")] pins it (P-13)
public static EventCatalog Events { get; } = new("auction", [
    new(new("auction.opened", 2), typeof(Auction.Opened)),       // [EventType("auction.opened", 2)]
    new(new("auction.relotted", 1), typeof(Auction.Relotted)),
    new(new("auction.closed", 1), typeof(Auction.Closed)),
    new(new("auction.bid.placed", 1), typeof(Bid.Placed)),       // default alias of a child event
]);
```

**K-B, the generator writes the JSON metadata** (PR #24's way): no `[JsonSerializable]` per event in user code, but the
generator emits `JsonMetadataServices` code per event (a second serializer next to System.Text.Json's own generator, to
keep in step with every STJ feature: required members, converters on properties, polymorphism); value objects still
need `ValueObjectJson.Resolver`.

```csharp
var codec = new EventCodec().Add<Auction>();   // generated Auction.EventJson : IJsonTypeInfoResolver
```

**K-C, hand registration**: no generator change; aliases are written twice and drift at run time.

```csharp
codec.Map<Auction.Opened>("auction.opened", 2, AppJson.Default.AuctionOpened)
     .Map<Auction.Closed>("auction.closed", 1, AppJson.Default.AuctionClosed);
```

### 10.3 Lookups (question 6)

**L-A, key function (decided, P-8)**:

```csharp
var lookups = new StoreLookups().Define<Auction>("lot", a => a.Lot);   // name for 8A; one definition, both stores
```

```sql
DELETE FROM tarol.lookups WHERE tenant=$1 AND type=$2 AND lookup=$3 AND stream_id=$4 AND key IS DISTINCT FROM $5 AND <ours>;
INSERT INTO tarol.lookups (tenant, type, lookup, key, stream_id) SELECT $1,$2,$3,$4,$5 WHERE <ours>
  ON CONFLICT (tenant, type, lookup, key) DO UPDATE SET stream_id = EXCLUDED.stream_id WHERE lookups.stream_id = EXCLUDED.stream_id;
-- 0 rows → another stream owns the key → Lookup.Taken, ROLLBACK
```

**L-B, expression index on the state** (probed, works, `Find` uses the index):

```sql
CREATE UNIQUE INDEX lookup_auction_lot ON tarol.streams (tenant, (state->>'lot')) WHERE type = 'auction';
-- 23505 on lookup_auction_lot → Lookup.Taken
```

**L-C, an attribute generating L-A's function** (not probed): `[Lookup("lot")] public string Lot { get; private set; }`.

## 11. Measurements **[verified]** ([`output.txt`](probes/persistence/output.txt); 4 cores, PostgreSQL 17.12 in local Docker)

### 11.1 Load and change cost (BenchmarkDotNet 0.16.0-preview.2, `--job short --inProcess`)

| Method | Events | Mean | Allocated |
|---|---|---|---|
| Load, in memory, state | 10 | 4.0 µs | 4.5 KB |
| Load, in memory, replay | 10 | 1.3 µs | 4.0 KB |
| Load, Npgsql, state | 10 | 277 µs | 7.4 KB |
| Load, Npgsql, replay | 10 | 285 µs | 11.5 KB |
| Load, in memory, state | 100 | 34 µs | 42.7 KB |
| Load, in memory, replay | 100 | 9.7 µs | 39.4 KB |
| Load, Npgsql, state | 100 | 407 µs | 48.3 KB |
| Load, Npgsql, replay | 100 | 565 µs | 82.1 KB |
| load + `Relot` + append, in memory | (growing stream) | 354–390 µs | **1.64 MB** |
| load + `Relot` + append, Npgsql | (growing stream) | 2.2–2.3 ms | 22.4 KB |

Reading: against the database the stored state is as fast as a replay at 10 events and ≈ 30 % faster at 100 with
≈ 60 % of the allocations. The in-memory change is O(stream length): `InMemoryAggregateStore.Load` copies the whole
history (`history = [.. stream.Events]`) before it checks the state, and the benchmark's stream grows with every
iteration (P-15 fixes it in 8A).

### 11.2 Contention (Release, JIT; N writers × attempts on one stream, each load → `Relot` → append)

| Guard | Writers | Attempts | ok | conflict | other / thrown | gapless | attempts/s | p50 ms | p99 ms |
|---|---|---|---|---|---|---|---|---|---|
| G-1 guarded CTE | 1 | 200 | 200 | 0 | 0 / 0 | yes | 371 | 2.5 | 6.5 |
| G-1 | 16 | 400 | 37 | 363 | 0 / 0 | yes | 677 | 22.8 | 59.0 |
| G-1 | 64 | 1600 | 92 | 1508 | 0 / 0 | yes | 752 | 84.6 | 250.2 |
| G-2 events PK (`23505`) | 64 | 1600 | 68 | 1532 | 0 / 0 | yes | 1430 | 34.2 | 203.8 |
| G-3 `FOR UPDATE` | 64 | 1600 | 136 | 1464 | 0 / 0 | yes | 1451 | 39.1 | 111.1 |
| G-4 fail fast | 64 | 1600 | 39 | 1561 | 0 / 0 | yes | 1591 | 31.0 | 146.7 |

All 16 rows (4 guards × 1/4/16/64 writers) are in `output.txt`; every row is gapless with 0 other results and 0
exceptions. Sampling `pg_stat_activity` during a 64-writer run shows both G-1 and G-3 waiting on `Lock:tuple` of the
stream row (G-1: 2076 samples in the `WITH g AS (UPDATE …)` statement; G-3: 1395 in the `SELECT … FOR UPDATE`): the
row lock serializes every guard; G-1 losers hold their batch longer. Round 2 showed the owner the Debug-build numbers
(G-1 80 ms / 812 att/s, G-3 31 ms / 1.6 k); the Release run above has the same ranking.

### 11.3 Native AOT

`dotnet publish -c Release -r linux-x64` of `App/` (`PublishAot`, `JsonSerializerIsReflectionEnabledByDefault=false`,
`NpgsqlSlimDataSourceBuilder` + `EnableArrays`): **0 IL warnings**, 7.9 MB, the native run passes the same 55 checks as
JIT, including upcasters, the feed and outbox claims.

### 11.4 Upcaster and schema change

* A v1 `auction.opened` row without `currency`, inserted by SQL, loads through `OpenedV1ToV2` as v2 (`Currency == "EUR"`,
  the `Title` value object read from a plain string); without the upcaster the load throws naming alias and version; a
  renamed alias throws the same way.
* `UPDATE streams SET schema = 42` → the load replays (counter), the next commit rewrites the row with
  `Auction.StateSchema`; `RebuildStates<Auction>()` rewrites the other stale rows (2) guarded by `version = $read`, so a
  concurrent commit is not overwritten.

### 11.5 Feed, outbox, keys, contract

* Feed: the three readers of [architecture §9](../architecture/persistence.md#9-the-global-feed-p-3-p-14), each with
  two raw-SQL transactions interleaved on two connections.
* Outbox: 10 streams × 5 events; O-1 with 4 workers claims 50 rows exactly once; O-2 processes 50 rows, per stream in
  version order, max 1 in flight per stream; the claim plan is a nested-loop anti-join on `outbox_stream`.
* Keys: stored with the commit, `Seen` returns `StoredOutcome(stream, version, events)`, a duplicate → `DuplicateKey` and
  nothing written, tenant-scoped, a failed commit stores none, `PurgeKeys` after 8 days (fake clock) deletes 1.
* Contract suite: `Probe.Persistence.Contract Total: 20, Errors: 0, Failed: 0` (10 tests per store).

## 12. Found while probing

1. **`ON CONFLICT DO NOTHING` without a conflict target** on the stream insert swallowed the L-B index violation; a
   taken lot returned `Stream.VersionConflict` **[verified]**. Rule: every `ON CONFLICT` names its key.
2. **With a row-count guard the batch runs on after a lost race**; an unguarded lookup insert hit `lookups_stream` and
   threw (10 exceptions in the first contention run) **[verified]**. Rule: follow-ups are guarded by "this commit's
   first event id exists".
3. **The conflict message needs the actual version** without an extra round trip: a final `SELECT version` in the same
   batch reads the winner's committed row under read committed **[verified]** (`expected version 3, found 4`).
4. **A G-1 conflict surfaced as `23505`** until the events insert was tied to the guard in one statement (data-modifying
   CTE) **[verified]**.
5. **`xmin` alone is not a safe checkpoint** (architecture §9) **[verified]**.
6. **`ReadOnlySpan<string>` from a lambda with a collection expression is CS9203** **[verified]**: the generated reaction
   table must return static arrays.
7. **jsonb as text**: parameters typed `NpgsqlDbType.Jsonb` with a string, read with `GetFieldValue<byte[]>` (UTF-8 JSON,
   no version byte); no `EnableJsonTypes` needed under the slim builder **[verified]**.
8. **`InMemoryAggregateStore.Load` copies the history first** (11.1) **[verified]**.
9. **TVAL009 fires on `AppJson.Default.Options`** in user code that holds value objects (the probe's "missing metadata"
   test had to build empty options): the analyzer already steers users to `ValueObjectJson.Options` **[verified]**.

## 13. Decided API (sketch for 8A–8C; names final in the PRs)

| Package | Type | Members |
|---|---|---|
| `Tarol.Primitives` (generator) | per aggregate | `static string StreamType`, `static EventCatalog Events` (on `IAggregateRoot<T>`); `[StreamType("…")]`; a diagnostic for two aggregates with one stream type in a compilation |
| `Tarol.Persistence` | `EventCodec` | `(JsonSerializerOptions)`, `Add<T>()`, `Upcast<T>(IEventUpcaster)`, `Encode<T>`, `Decode(streamType, alias, version, payload)` |
| | `IEventUpcaster` | `EventType From`, `EventType To`, `void Upcast(JsonObject payload)` |
| | `IEventFeed` | `IAsyncEnumerable<PositionedEvent> ReadAll(GlobalPosition after, int limit, ct)`; `GlobalPosition(ulong Transaction, long Position)`, `PositionedEvent(GlobalPosition, string StreamType, RecordedEvent)` |
| | `StoreLookups` | `Define<T>(name, Func<T, string?>)`; `InMemoryAggregateStore.DefineLookup` stays as a shortcut |
| | `InMemoryAggregateStore` | + optional `EventCodec` (round trip, P-15), + `IEventFeed` |
| `Tarol.Persistence.Npgsql` | `NpgsqlAggregateStore : IAggregateStore, IEventFeed` | `(NpgsqlDataSource, EventCodec, TimeProvider, NpgsqlStoreOptions)`, `EnsureSchema`, `RebuildStates<T>`, `PurgeKeys(olderThan, batch)` |
| | `NpgsqlStoreOptions` | `Schema` (default `tarol`), `StateOptions`, `Lookups`, `Reactions` (`ReactionTable`, 8C) |
| | `NpgsqlSchema` | `Script(schema)`, `Version` |
| | `OutboxClaims` (8C) | `Claim(max, lease, now)`, `Complete(id)`, `Fail(id, retryAt, error)`; `OutboxRow` |

## 14. Decisions asked

Round 1 (scope, before probing): P-1 … P-4. Round 2 (after the measurements): P-5 … P-8. Round 3: P-9 … P-12. Round 4:
P-13 … P-16. Not asked because existing decisions answer them: no ORM (D-1, D-14), Testcontainers (D-15), the tenant in
every key and cross-tenant 404 (security.md), one `RecordedAt` per commit from `TimeProvider` (time.md), UUIDv7 event ids
(domain-core.md), keys for successes only in the commit (C-8), no retry of conflicts (C-7), stored-state shape and lazy
rewrite (primitives.md §16), `ValueObjectJson.Resolver` first (V-9).

## 15. Owner answers (2026-11-14)

| # | Question | Answer |
|---|---|---|
| P-1 | Outbox in step 8 | **Table + commit write + claims**: rows from a pluggable `ReactionTable` in the append transaction; `Claim`/`Complete`/`Fail` with `FOR UPDATE SKIP LOCKED` tested; step 9 builds the worker loop, retry and dead-letter |
| P-2 | Packages | **Codec in `Tarol.Persistence`** (store-agnostic; the in-memory store can round-trip); `Tarol.Persistence.Npgsql` holds only SQL + Npgsql |
| P-3 | Global feed | **Position column + safe `ReadAll`**; projections later |
| P-4 | DDL | **Shipped versioned idempotent SQL + `EnsureSchema()`**; schema name configurable |
| P-5 | Table layout | **S-A shared tables**, stream type as a column, tenant first in every key |
| P-6 | Expected-version check | **G-1**: guarded `UPDATE`/`INSERT` in a data-modifying CTE, events only if it passed, follow-ups guarded, actual version in the same batch |
| P-7 | Codec | **K-A**: generated `T.Events` alias table + library `EventCodec` + the user's context (resolver first); registration fails on missing metadata; `IEventUpcaster` on `JsonObject` |
| P-8 | Lookups | **L-A**: key function evaluated at commit, `lookups` table, one definition for both stores |
| P-9 | Metadata | **Columns + `traceparent` as text** (`NULL` without an activity) |
| P-10 | Outbox ordering | **O-2**: head per (tenant, type, stream, reaction) |
| P-11 | Key retention | **`PurgeKeys(olderThan, batch)`, default window 7 days**, called by step 9's host; the store never purges on its own |
| P-12 | Bad rows | **A state that fails to parse → replay** (logged; rewritten on the next commit); **unknown alias/version without an upcaster throws** |
| P-13 | Stream type | **Generated `T.StreamType`** = snake case of the aggregate name, pinned by `[StreamType("…")]` |
| P-14 | Feed checkpoint | **`GlobalPosition(ulong Transaction, long Position)`**, ordered by `(tx_id, position)` below `pg_snapshot_xmin` |
| P-15 | In-memory parity | **Optional codec round trip** in `InMemoryAggregateStore` + fix the history copy, both in 8A |
| P-16 | PR split | **Three PRs**: 8A codec and port, 8B Npgsql store, 8C outbox |

All answers follow the recommendation. Consequences worth stating:

* **P-6**: under heavy contention on one stream G-1 is the slowest guard (11.2); the cost lands on writers that lose
  anyway and must retry (C-7). If a hot stream appears in practice, G-3 is a local change in the store.
* **P-10**: a reaction whose row keeps failing holds back that reaction's later rows *of the same stream* until step 9
  dead-letters it; other streams and other reactions are not affected.
* **P-11**: a webhook redelivered after 7 days commits again; senders retry within hours, so the window is a default,
  not a guarantee.
* **P-12**: a corrupt state never blocks a load; corrupt or unknown *events* do, by design.

## 16. What the implementation must do (in the decided order)

### PR 8A `persistence: event codec, stream types, feed port and in-memory parity`

1. **Primitives generator**: `static string StreamType` and `static EventCatalog Events` on `IAggregateRoot<T>`
   (`EventCatalog`, `EventCatalogEntry` in `Tarol.Primitives`), `[StreamType("…")]`, the default rule (snake case of the
   aggregate name; equal to the first segment of the default event alias), a duplicate-stream-type diagnostic (TPRM028),
   snapshots and incrementality tests, `AnalyzerReleases`.
2. **`Tarol.Persistence`**: `EventCodec`, `IEventUpcaster`, `EncodedEvent`; `IEventFeed`, `GlobalPosition`,
   `PositionedEvent`; `StoreLookups`. Freeze the codec's tables after registration (the probe locks per call).
3. **`InMemoryAggregateStore`**: optional `EventCodec` (encode on append, decode on replay and on `ReadAll`), `IEventFeed`
   (in-memory positions), shared `StoreLookups`, and the history copy only when replaying (P-15, §12 item 8).
4. **Contract suite as shared test source**: `tests/Persistence/Shared/StoreContract.cs` (abstract, fresh tenant per test),
   compiled into `Tarol.Persistence.Tests` now and into the Npgsql tests in 8B; the 25 existing tests move into it where
   they are contract (not in-memory specifics).
5. README, skill `tarol-persistence` (codec and upcaster section), AOT smoke (codec round trip), package verification.

### PR 8B `persistence: Tarol.Persistence.Npgsql`

1. `src/Persistence/Tarol.Persistence.Npgsql` (Npgsql only; `Directory.Packages.props`: `Npgsql`, tests:
   `Testcontainers.PostgreSql`): `NpgsqlSchema` (the S-A script of `Core/Schema.cs`, versioned, idempotent; every
   `ON CONFLICT` with a target), `NpgsqlAggregateStore` (P-6 statement as probed, follow-ups guarded, actual version in the
   batch, `23505` mapping by constraint name, other errors propagate, cancellation propagates), `Load` (state, replay,
   P-12 fallback), `Find`, `Seen`, `PurgeKeys`, `RebuildStates<T>` (guarded by version, batched), `ReadAll` (P-14),
   metadata columns (P-9, `traceparent` from `Activity.Current`).
2. `NpgsqlSlimDataSourceBuilder` in docs and samples; `IsAotCompatible`; no reflection.
3. `tests/Persistence/Tarol.Persistence.Npgsql.IntegrationTests`: the contract suite on Testcontainers (assembly
   fixture), plus store tests: schema change → replay + rewrite, `RebuildStates`, upcaster, unknown alias, corrupt state
   → replay, metadata round trip, feed gap cases (two connections), 16 and 64 concurrent writers gapless, key purge,
   tenant isolation of every table.
4. CI: an `integration` job (Docker), required once green (plan.md "CI and release"); the `build` job excludes
   `*.IntegrationTests`.
5. `Tarol.Persistence.Npgsql.AotSmoke` against a PostgreSQL service in the AOT CI job, or a documented local run if the
   job cannot start one (decide in the PR; the probe proves the native run).
6. README, skill `tarol-persistence-npgsql` (§17), package verification, docs, CHANGELOG, plan status.

### PR 8C `persistence: outbox rows and claims`

1. `NpgsqlStoreOptions.Reactions` (`ReactionTable`, returns `ReadOnlySpan<string>` over static arrays), rows in the
   commit, guarded; `OutboxClaims` with O-2, lease, `Complete`, `Fail(retryAt, error)`; `UNIQUE (reaction, event_id)`.
2. Tests: rows only for successful commits, one per (event, reaction), 4 concurrent claimers exactly once, per-stream
   order with one in flight, lease expiry re-claims, `Fail` delays.
3. Docs: what step 9 adds (worker, C-9 policy, dead-letter table or column, `ActivityLink` from `traceparent`).

### Step 9 (designed here)

The generated `ReactionsTo` as the `ReactionTable`; the worker on `OutboxClaims`; dead-letter that unblocks O-2; the host
calls `PurgeKeys`; saga persistence on this store (old finding 23 disappears); DI registration. **Designed** in
[sagas.md](sagas.md) §11–§12: PR 9B changes the 8C claim (head flag, S-8), adds scheduled rows (S-9), `outbox_dead` (S-5)
and `traceparent` in claims; schema version stays 1 (nothing released).

## 17. Skill evaluation checklist (`tarol-persistence-npgsql`, for PR 8B)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| "store auctions in PostgreSQL" | `NpgsqlSlimDataSourceBuilder(cs).EnableArrays().Build()`, `new EventCodec(ValueObjectJson.Options(AppJson.Default)).Add<Auction>()`, `new NpgsqlAggregateStore(db, codec, time, new() { StateOptions = codec.Options })`, `EnsureSchema` | `NpgsqlDataSource.Create` under AOT; options without the resolver (TVAL009); forgetting `[JsonSerializable]` per event (throws at `Add`) |
| "rename an event that is already stored" | pin the old alias with `[EventType("auction.opened", 2)]` | renaming the class without a pin (unknown alias throws on load) |
| "add a field to a stored event" | bump the version, `IEventUpcaster` from the old version | changing the payload in place; catching the load exception |
| "find an auction by lot" | `StoreLookups.Define<Auction>("lot", a => a.Lot)` shared by both stores; `Find<Auction>("lot", …)` | a hand-written `SELECT` without the tenant; an index on `state` for uniqueness |
| "rebuild states after a model change" | `RebuildStates<Auction>()` (optional; loads replay meanwhile) | `UPDATE streams SET state = NULL` |
| "build a projection" | `ReadAll(checkpoint, 500)`, persist `GlobalPosition` | `WHERE position > @last` on the table |
| "test against a real database" | the contract suite + Testcontainers, fresh tenant per test | truncating tables between tests |

## 18. Verification of this PR (SDK 11.0.100, 2026-11-14) **[verified]**

Docs and probes only; no project in `Tarol.slnx` changed. `dotnet build Tarol.slnx`: 0 warnings, 0 errors.
`dotnet test --solution Tarol.slnx`: 743 total, 0 failed. `dotnet format Tarol.slnx --verify-no-changes`: exit 0.
Probes: `probes/persistence/all.sh` → [`output.txt`](probes/persistence/output.txt) (55 checks JIT + 55 native, 0 FAIL;
16 contention rows gapless; contract 20/20; benchmark table).

## 19. Open items

* S-B (tables per type) and partitioning of `events` by tenant or time: not measured; revisit with real volumes.
* Row-level security as defense in depth for the tenant filter: not designed (the store filters in every statement).
* Whether the outbox should reference `events.position` for a feed-ordered dispatch (column present, unused).
* The attribution of the ≈ 2 ms per change to the durable commit is not profiled.

## 20. Implementation: PR 8A (2026-11-14)

`persistence: event codec, stream types, feed port and in-memory parity`, stacked on the design PR. As decided in §15
and §16; differences below.

### 20.1 Public API (new)

| Package | Type | Members |
|---|---|---|
| `Tarol.Primitives` | `StreamTypeAttribute(string name)` | pins the stream type |
| | `EventCatalog(string streamType, params EventCatalogEntry[] events)` | `StreamType`, `Events` |
| | `EventCatalogEntry(EventType Type, Type ClrType)` | readonly record struct |
| | `IAggregateRoot<TSelf>` | + `static abstract string StreamType`, `static abstract EventCatalog EventTypes` (generated) |
| `Tarol.Persistence` | `EventCodec(JsonSerializerOptions)` | `Options`, `Add<T>()`, `Upcast<T>(IEventUpcaster)`, `IsRegistered<T>()`, `StreamTypeOf<T>()`, `Encode<T>(event, IBufferWriter<byte>) : EventType`, `Decode(streamType, EventType, ReadOnlySpan<byte>) : DomainEvent` |
| | `IEventUpcaster` | `EventType From`, `EventType Into`, `void Upcast(JsonObject)` |
| | `IEventFeed` | `ReadAll(GlobalPosition after, int limit, ct) : IAsyncEnumerable<PositionedEvent>` |
| | `GlobalPosition(ulong Transaction, long Position)` | `Start`, `IComparable`, `<`, `>`, `<=`, `>=` |
| | `PositionedEvent(GlobalPosition Position, string StreamType, RecordedEvent Event)` | |
| | `StoreLookups` | `Define<T>(name, key)`, `IsDefined<T>(name)`, `KeysOf<T>(aggregate)` |
| | `InMemoryStoreOptions` | `StateOptions`, `Codec`, `Lookups` |
| | `InMemoryAggregateStore` | + `(TimeProvider, InMemoryStoreOptions)`, implements `IEventFeed` |

Generator diagnostics: **TPRM028** two aggregates of one compilation with one stream type (Error), **TPRM029** an empty
`[StreamType]` (Error).

### 20.2 Behaviour changes and deliberate differences from §13/§16

* **`IEventUpcaster.Into`**, not `To`: CA1716 refuses `To` (a reserved word in Visual Basic).
* **`T.EventTypes`**, not `T.Events`: a static `Events` would collide with a user member of that common name.
* **`EventCodec` takes the options and makes them read-only** (`MakeReadOnly()`; the overload that fills in a missing
  resolver is `[RequiresUnreferencedCode]`), so pass a copy you do not mutate later: `new JsonSerializerOptions(AppJson.Default.Options)`
  or `ValueObjectJson.Options(AppJson.Default)`.
* **`InMemoryAggregateStore` keys streams by `T.StreamType`** instead of `typeof(T).FullName`, as the database will.
* **A stored state that does not parse falls back to a replay** (P-12); before it threw `JsonException` from `Load`.
* **The history is copied only to replay** (P-15): a state load of a 5,000-event stream allocates < 40 KB (tested).
* `DefineLookup` stays; it defines on the store's `StoreLookups` (shared when passed in the options).
* The contract suite (`tests/Persistence/Shared/`) is **new**; the 25 in-memory tests stay where they are (they also
  check in-memory specifics: `StateLoads`, `Recorded`, `History`), so some cases are covered twice.
* TPRM028 found two `Order` aggregates in `Tarol.Primitives.Tests`; one is now pinned `[StreamType("test_order")]`.

### 20.3 Tests **[verified]**

| Project | New | What |
|---|---|---|
| `Tarol.Primitives.Generators.Tests` | +3 (131) | TPRM028 fires (two same-named aggregates and a pin onto a taken name), a unique pin does not, TPRM029; four snapshots gained `StreamType`/`EventTypes` (reviewed diff: only those members) |
| `Tarol.Primitives.Tests` | +4 (113) | default and pinned stream type, the catalog lists every concrete event, agrees with `EventTypeOf`, rejects an empty stream type |
| `Tarol.Persistence.Tests` | +58 (83) | the store contract (19 tests) twice: objects and through the codec; codec (12: round trip, upcast, chain across a rename, unknown alias message, missing upcaster, unregistered stream type, malformed payload, missing metadata message, idempotent `Add`, unique upcasters, unregistered encode, frozen options); in-memory (7: feed order and paging, position order, codec copies and state with codec options, codec without the aggregate, replay fallback, state load allocations, shared lookups); the skill's codec example verbatim |
| `Tarol.Persistence.AotSmoke` | +5 checks | codec append/load, catalog, upcast, feed; natively |
| `Tarol.Persistence.PackageTests` | +2 checks | generated catalog and codec round trip from the packages |

### 20.4 Suppressions and analyzer configuration

None.

### 20.5 Verification (SDK 11.0.100, 2026-11-14)

| Command | Result |
|---|---|
| `dotnet format Tarol.slnx --verify-no-changes` | exit 0 |
| `dotnet build Tarol.slnx` | 0 warnings, 0 errors |
| `dotnet test --solution Tarol.slnx` | 808 total, 0 failed (743 before) |
| `rm -rf artifacts`, `dotnet build Tarol.slnx -c Release`, `eng/verify-packages.sh` | OK; `Tarol.Persistence` consumer 9/9 (2 new), skills listed |
| `eng/aot-smoke.sh` | 8 apps, each 0 IL warnings, all checks passed natively |

## 21. Implementation: PR 8B (2026-11-14)

`persistence: Tarol.Persistence.Npgsql`, stacked on PR 8A. As decided in §15 and §16; differences below.

### 21.1 Public API (new package `Tarol.Persistence.Npgsql`, depends on `Tarol.Persistence` and `Npgsql` 10.0.3)

| Type | Members |
|---|---|
| `NpgsqlAggregateStore : IAggregateStore, IEventFeed` | `(NpgsqlDataSource, EventCodec, TimeProvider, NpgsqlStoreOptions?)`, `Schema`, `EnsureSchema(ct)`, `Load`, `Find`, `Seen`, `Append`, `ReadAll`, `RebuildStates<T>(ct) : Task<int>`, `PurgeKeys(olderThan, batch, ct) : Task<int>` |
| `NpgsqlStoreOptions` | `Schema` (validated identifier, default `tarol`), `StateOptions` (default: the codec's options), `Lookups` (`StoreLookups`) |
| `NpgsqlSchema` | `Version` (1), `DefaultSchema`, `Script(schema)` |

### 21.2 Deliberate differences from §13/§16

* **No outbox table yet**: the script has streams, events, lookups, idempotency keys and `schema_version`; 8C adds the
  outbox table (still schema version 1: nothing is released).
* **No per-load logging** of the state fallback (P-12 said "logged"): the package has no logging dependency; a counter
  or `ILogger` hook can come with step 9's host.
* The feed index is `(tx_id, position)` (`events_feed`); the probe had one on `position` only.
* `RebuildStates<T>` takes no `OperationContext` (it writes no events) and pages by `(tenant, id)`, 500 streams a page.
* `EnsureSchema` refuses a database whose `schema_version` is newer than the package's.
* The shared contract suite now creates its store on first use (a derived class's fixture is set by then) and waits up
  to 30 s for its events in a database feed (see 21.3, item 2).

### 21.3 Found while building

1. **The feed sorted by the text output column** (`SELECT tx_id::text … ORDER BY tx_id`): a checkpoint skipped every
   transaction id with fewer digits; 259 of 1,416 events missing in the new paging test with 8 concurrent writers
   **[verified]**. Fixed (`AS tx_text`, `ORDER BY events.tx_id, events.position`), in the probe too; the probe's
   `output.txt` was not affected (all its ids had three digits).
2. **Any open transaction in the cluster holds the feed back** (cluster-wide `pg_snapshot_xmin`): the contract's feed
   test saw nothing while another test held a transaction open **[verified]**. Documented in README and skill.
3. A span (`UncommittedChanges`, the `Rehydrate` argument) cannot live across an `await` (CS4007): the store copies the
   changes to an array and rehydrates in a non-async helper.

### 21.4 Tests **[verified]**

`Tarol.Persistence.Npgsql.IntegrationTests` (36, `[Trait("Category", "Integration")]`, one Testcontainers `postgres:17`
assembly fixture, fresh tenant per test, own schema for cross-tenant tests): the shared contract (19); queryable state and
event columns; tenant in lookups and keys; `[LoadByReplay]` stores no state; another schema → replay → rewrite; a state
that does not parse → replay; `RebuildStates`; a v1 payload upcast and an unknown alias; every `RecordedEvent` column from
the feed including `traceparent` under an `ActivityListener`; the two late-commit cases on two connections; paging the
feed while 8 writers commit (no loss, no duplicate, ordered); 64 writers × 5 attempts gapless; 16 concurrent creations
with one lookup key → one commits; `PurgeKeys` in batches; `EnsureSchema` idempotent and refusing a newer schema; schema
name validation; an aggregate missing from the codec; the skill example verbatim. Stable in 8 consecutive runs.

`Tarol.Persistence.Npgsql.AotSmoke`: offline check always; with `TAROL_PG` 10 database checks natively (append, state
load, key, lookup, conflict, feed with context, rebuild, purge; own schema, dropped afterwards). The CI `aot-smoke` job gets
a `postgres:17` service and `TAROL_PG`. `Tarol.Persistence.Npgsql.PackageTests`: schema script, stream type and schema
validation from the packed package, without a database.

### 21.5 CI

`build` runs the unit tests with `-- --filter-not-trait "Category=Integration" --ignore-exit-code 8` (exit code 8: a
project with no test left); the new `integration` job runs the integration tests on the hosted runner's Docker; to make
required on `main` (plan.md "CI and release").

### 21.6 Suppressions and analyzer configuration

None.

### 21.7 Verification (SDK 11.0.100, 2026-11-14)

| Command | Result |
|---|---|
| `dotnet format Tarol.slnx --verify-no-changes` | exit 0 |
| `dotnet build Tarol.slnx` | 0 warnings, 0 errors |
| `dotnet test --solution Tarol.slnx` (Docker running) | 844 total, 0 failed (808 + 36 integration) |
| `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration" --ignore-exit-code 8` (Docker stopped) | 808 total, 0 failed; the integration project runs no test and starts no container |
| `rm -rf artifacts`, `dotnet build -c Release`, `eng/verify-packages.sh` | OK; `Tarol.Persistence.Npgsql` holds `lib/net11.0` (dll, xml), `README.md`, `LICENSE`, `skills/tarol-persistence-npgsql/SKILL.md`; the consumer passes 3/3 and lists the skills of the package and its dependencies |
| `TAROL_PG=… eng/aot-smoke.sh` (local `postgres:17`) | 9 apps, each 0 IL warnings; `Tarol.Persistence.Npgsql.AotSmoke` 11/11 natively |

## 22. Implementation: PR 8C (2026-11-14)

`persistence: outbox rows and claims`, stacked on PR 8B. As decided in §15 (P-1, P-10) and §16; differences below.

### 22.1 Public API (new)

| Package | Type | Members |
|---|---|---|
| `Tarol.Persistence` | `delegate ReadOnlySpan<string> ReactionTable(DomainEvent)` | the reactions to an event (step 9 generates it) |
| `Tarol.Persistence.Npgsql` | `NpgsqlStoreOptions.Reactions` | `ReactionTable?`; `null` = no outbox rows |
| | `NpgsqlAggregateStore.Outbox` | `NpgsqlOutbox` |
| | `NpgsqlOutbox` | `Claim(max, lease, ct) : Task<IReadOnlyList<OutboxRow>>`, `Complete(row, ct) : Task<bool>`, `Fail(row, retryAt, error, ct) : Task<bool>`, `Pending(ct) : Task<long>` |
| | `OutboxRow(long Id, Guid ClaimId, string Reaction, Option<Id<ITenant>> Tenant, int Attempts, Option<string> LastError, PositionedEvent Event)` | |

Schema: the `outbox` table (`UNIQUE (reaction, event_id)`, `claim_id`, `lease_until`, indexes `outbox_due`, `outbox_stream`)
joins the script; still schema version 1 (nothing released).

### 22.2 Deliberate differences from §8 and §16

* **`ReactionTable` lives in `Tarol.Persistence`**, not in the Npgsql package: step 9's generated `ReactionsTo` can fill it
  without a reference to Npgsql.
* **Claims carry the event** (`OutboxRow.Event`, read in the claim statement), so the worker needs no second query.
* **A claim id per claim**: `Complete` and `Fail` present it and return `false` when the lease expired and another
  worker claimed the row again (the probe's `Complete(id)` could delete a row someone else owned).
* **Claims read the store's `TimeProvider`** (time.md), instead of taking `now` as a parameter.
* **The in-memory store writes no outbox rows** yet; step 9 adds an in-memory outbox with its worker.
* **No dead-letter** in 8C: a row that keeps failing stays the head of its (stream, reaction); step 9 moves it out (C-9).

### 22.3 Found while building

1. The feed tests were flaky again (1 failure in about 20 runs) for the same reason as §21.3 item 2: another test held a
   transaction open and the cluster-wide xmin held this test's feed back. Every feed test that expects rows now waits
   until they are final (`Eventually`); 25 consecutive runs are green.
2. A collection expression in a span-returning lambda is CS9203 (design §12 item 6) — it bit the first test again; the
   `ReactionTable` docs and the skill show static arrays.

### 22.4 Tests **[verified]**

`NpgsqlOutboxTests` (8): one row per (event, reaction) with the full `RecordedEvent` and tenant, heads first; refused
commits (version conflict, taken lookup) write no rows; no table → no rows; a reaction listed twice → exception and
nothing committed; 4 workers claim 50 rows of 10 streams exactly once, per stream in version order, never two of one
stream at once; the next row of a stream waits for its head; an expired lease is claimed again and the first worker's
`Complete`/`Fail` return `false`; `Fail` delays the row and keeps the error. AOT smoke: claim with the event and
complete, natively.

### 22.5 Verification (SDK 11.0.100, 2026-11-14)

| Command | Result |
|---|---|
| `dotnet format Tarol.slnx --verify-no-changes` | exit 0 |
| `dotnet build Tarol.slnx` | 0 warnings, 0 errors |
| `dotnet test --solution Tarol.slnx` (Docker running) | 852 total, 0 failed (808 + 44 integration) |
| `rm -rf artifacts`, `dotnet build -c Release`, `eng/verify-packages.sh` | OK |
| `TAROL_PG=… eng/aot-smoke.sh` | 9 apps, each 0 IL warnings; `Tarol.Persistence.Npgsql.AotSmoke` 12/12 natively |

### 22.6 Suppressions and analyzer configuration

None.

## 23. Fix: an undecodable outbox row no longer stalls its batch (2026-11-18)

**Behaviour change.** `NpgsqlOutbox.Claim` commits the lease and `attempts + 1` for up to `Batch` rows, then decodes their
events together. When one payload could not be decoded (an alias of a newer version during a rolling deploy, a key store that is
down), the whole call threw: the reaction worker logged it and claimed the same batch again after the lease, over and over.
`Handle` never ran, so no row of the batch progressed, and every row's `attempts` grew past `MaxAttempts`. Once a worker could
decode them, the healthy rows were buried at their first ordinary failure.

Now a failed batch decode falls back to decoding row by row. A row that still fails is released for one lease with
`last_error = 'Outbox.Undecodable: …'` and its claim not counted (`attempts - 1`); the other rows are returned and run. The
released row comes back once the lease has passed and runs when the event can be decoded. A cancellation still throws, as before.

Test: `NpgsqlOutboxTests.A_row_whose_event_cannot_be_decoded_is_released_alone_and_does_not_hold_back_its_batch` (fails without the
fix). The in-memory outbox does not decode, so the unit tests cannot show it.

## 24. Fix: a commit's outcome no longer depends on a late cancellation (2026-11-18)

**Behaviour change.** Every Npgsql transaction (`Append`, the outbox re-drive and bury, `Sync` of the job rows, the schema steps,
the read-model batches) committed with the caller's `CancellationToken`. A cancellation arriving during `COMMIT` threw
`OperationCanceledException` although the transaction may have committed, so the caller could not tell whether to retry; without
an idempotency key a retry appended twice. `CommitAsync` now gets `CancellationToken.None`, as the rollbacks already did; the
cancellation still stops the statements before it. No test: the window is the COMMIT round trip itself.

## 25. Performance: statements are built once and prepared (2026-11-18)

**Behaviour change, public API addition.**
* The SQL texts of the store, the outbox and the job rows were expression-bodied interpolated strings, so each access built the
  string again (several KB per commit and per claim), although the remarks said "built once per schema name". Each is now built on
  first use and kept (`=> field ??= …`).
* No statement was prepared: the data sources Tarol builds did not set `Max Auto Prepare`, so every commit sent its batch of up to
  seven statements to be parsed and planned again, and so did every claim and load. `NpgsqlTracing.AutoPrepareUnlessSet(builder,
  statements = 64)` (new) sets it unless the connection string does; `UseNpgsqlStore(connectionString)` and
  `UseNpgsqlBus(connectionString)` call it. Behind PgBouncer in transaction mode without `max_prepared_statements`, set
  `Max Auto Prepare=0` in the connection string. A data source the application builds is unchanged.

Test: `AutoPrepareTests.Auto_prepare_is_set_unless_the_connection_string_sets_it`; the whole suite with Docker (1883 tests) passes
with both changes. Not measured here: the gain per commit.

## 26. Performance: schema version 4 and the rebuild's paging (2026-11-18)

**Schema change, public API change.**
* Retention (`DeleteStreams`) selects `type = $1 AND updated_at < $2 ORDER BY updated_at LIMIT n`, and no index served it (the
  primary key is `(tenant, type, id)`): every batch of 500 was a sequential scan and a sort. Schema **version 4** (compatible from
  1, so code of version 1–3 still runs on it) adds `streams_retention ON streams (type, updated_at)`, built `CONCURRENTLY` like the
  earlier indexes. `NpgsqlSchema.Version` is now 4; it is a `const`, so code compiled against 3 keeps 3 until it is rebuilt
  (the shipped API baseline lists the change). `SealingVersion` stays 3. It is the one store query that does not filter by tenant,
  by design: retention runs across tenants.
* `RebuildStates` paged with `type = $1 AND (tenant, id) > ($3, $4) ORDER BY tenant, id`, an order no index serves, so each page
  scanned and sorted every stream of the type (quadratic over a large table). It now pages on the primary key's order,
  `(tenant, type, id) > ($3, $1, $4) ORDER BY tenant, type, id`, as `UnsealedStates` already did; the rows and their order are the
  same because `type` is fixed.

Tests: the schema state assertions move to version 4 (`DataProtectionTests`: 9 and 6 steps run); the suite with Docker passes
(1883). `A_Cached_Key_Costs_No_Key_Query` now waits for the key store's `LISTEN` first: the cache clear that follows it could land
while the test counted (it failed once in a full run).

## 27. `TarolBuilder.OutboxRows` (BC-25, 2026-11-21)

**Public API change.** `TarolBuilder.OutboxRows`: the rows added with `WithOutboxRows`, in order (`OutboxTable` combines them and
loses the parts). `Tarol.Messaging.SignalR`'s `PushToUi` reads the `PublicationSet`s among them to describe its topics in the
OpenAPI document (`x-tarol-topics`, [client-contract.md §24](client-contract.md)). No behaviour change. Suppressions: none.


## Tatalu round 3

Public API and behaviour changes of this family in round 3 are listed item by item in [tatalu-round-3.md](tatalu-round-3.md).

## Upcasters in a module (Tarol-Language N-18, Nov 30, 2026)

* **Finding**: a host of modules (`AddTarol(module, …)`) has no place for `codec.Upcast<T>(…)`: the generated module adds the
  aggregates only. Tarol-Language generates upcasters for versioned events and needs them registered.
* **Change**: a new attribute `Tarol.Persistence.UpcastsAttribute<TAggregate>` on an upcaster class; `ModuleGenerator` appends
  `.Upcast<TAggregate>(new TUpcaster())` to the module's `Aggregates` after the `.Add<…>()` calls, sorted. Modules without marked
  upcasters generate the same code as before.
* **Test**: `ModuleTests.An_upcaster_marked_Upcasts_is_registered_by_the_module` (Kitchen's `RecipeTitledToWritten`); it fails
  without the change **[verified]**.

## 28. Unique keys claimed in the commit (Tarol Atlas, 2026-12-05)

**Requested by** the Tarol Atlas catalogue (`catalogue/docs/upstream/tarol-net-01-unique-keys.md` in CLorat/Tarol-Atlas, branch
`claude/inspiring-newton-c8cinr`): some fields must be unique across the streams of an aggregate type in a tenant (a system's
name, a component's name within its system, a customer number). A decision cannot check that against a projection, which lags
the commit (skill `tarol-queries` rule 9), so applications either accepted duplicates or raced. Tarol-Language plans `unique`
(its N-7). The names in the request were proposals; the decisions are in 28.2.

### 28.1 What an application writes

```csharp
[Unique(nameof(Name), Error = "SoftwareSystem.NameTaken")]
public partial class SoftwareSystem : AggregateRoot<SoftwareSystem> { … }

[Unique(nameof(System), nameof(Name), Error = "Component.NameTakenInSystem", ReleasedIn = [nameof(ComponentState.Decommissioned)])]
[Unique(nameof(Code), Comparison = UniqueComparison.OrdinalIgnoreCase)]            // Component.CodeTaken
public partial class Component : AggregateRoot<Component> { … }

// nothing to register: both stores claim T.UniqueKeys in every commit; a taken key is the declared 409
var rebuild = await store.RebuildUniqueClaims<Component>(ct);   // once, for streams written before the declaration
```

### 28.2 Decisions

| Proposal (request) | Decision | Why |
|---|---|---|
| a declaration on the aggregate, the generator emits the extraction | `[Unique(params string[] members)]` with `Name`, `Error`, `ReleasedIn`, `Comparison`; the aggregate generator writes `public static IReadOnlyList<UniqueKey<T>> UniqueKeys` inside the partial class (members read directly, private ones too), `= []` for a root without `[Unique]`; `IAggregateRoot<T>.UniqueKeys` is **static abstract** like `StreamType` | no reflection; a generic store calls `T.UniqueKeys`. A first version had a static virtual with the default body `=> []`: under Native AOT that body, run as shared generic code, threw `NullReferenceException` (`IAggregateRoot<T>.get_UniqueKeys` in `StoreLookups.KeysOf`) in `Tarol.Changes.AotSmoke`, `Tarol.DataProtection.AotSmoke` and `Tarol.Security.AotSmoke`, and failed checks behind the same failing commit in `Tarol.Changes.AspNetCore`, `Tarol.Jobs`, `Tarol.Messaging` and `Tarol.Messaging.Npgsql` smoke apps; all JIT tests passed, and all eight apps pass with the abstract member **[verified]**. Every aggregate is generated (`partial`, TPRM002), so the abstract member breaks no source; each generated root gains one line (the five existing snapshots) |
| a table `unique_claims (tenant, aggregate_type, scope, key_hash, key_text, stream_id)` | **rows of the existing `lookups` table**, `lookup = 'unique:<Name>'`, `key` the normalized key (a key over 128 characters as `sha256:<hex>`) | the lookups already have exactly the guarantee asked for (C-16, P-8): claimed by an `INSERT … ON CONFLICT` guarded by the commit's first event, in its transaction; moved when the key changes; released for `null`; deleted with the stream by the retention; a dictionary under the commit lock in memory. A second mechanism would duplicate all of it, and needs a schema version; this needs none |
| the claim is written in the same transaction as the events, both stores behave the same | unchanged lookup paths in both stores; one contract (`UniqueClaimsContract`, 12 tests) runs on the in-memory store, the Npgsql store and the sealing Npgsql store | — |
| a violated claim fails the commit with `Error.Conflict(code)` | `UniqueKey<T>.Taken(key)`: `Error.Conflict(Error, "<Name>: <parts joined by ' / '>")`; default code `<Root>.<Members>Taken` (a field `_code` counts as `Code`) | a code per key, as the request's examples; the detail names the key (as `Lookup.Taken` does) |
| listed in `x-tarol-errors` for the changes of that aggregate | the endpoint generator adds each `[Unique]`'s code for **Change** and **Creation** entries of the aggregate | a view or list never commits |
| normalisation `Ordinal`, `OrdinalIgnoreCase`; default ordinal | `UniqueComparison`; ignoring case stores `ToUpperInvariant()` of the key | the stored key must compare by equality in a B-tree index; invariant upper case is the simple case mapping `OrdinalIgnoreCase` uses (no culture folding: `ß` is not `SS`) |
| release states | `ReleasedIn` names states of the root's `[Lifecycle]` members (`nameof(ComponentState.Decommissioned)`); a state found in no or several lifecycle members is TPRM037 | the generated check is `aggregate.State == global::…ComponentState.Decommissioned ? null : key` |
| a changed key moves the claim; erasure and retention drop it | moves and retention: the existing lookup paths. A tenant's erasure: `IUniqueClaims.DeleteUniqueClaims(tenant)` through a new `UniqueClaimsEraser` (`ErasureParticipant.ForgetTenant`) that `UseStore` registers for a store implementing `IUniqueClaims` | the participant list of `Tarol.DataProtection` runs it; no change in that package. A subject's erasure keeps the claims: a key member can never be `[PersonalData]` (TPRM037) |
| rebuild: recompute claims from the streams, report existing duplicates | `IUniqueClaims.RebuildUniqueClaims<T>(ct)` → `UniqueClaimsRebuild(StreamType, Streams, Claims, Duplicates)`. It replaces the claims of `T` (those of a key no longer declared go). A key several streams hold stays with the stream that holds the claim now, else the lowest stream id; the others are reported (`UniqueDuplicate`), not claimed, and their next commit with the key fails until renamed. On PostgreSQL in one transaction that first takes `LOCK TABLE lookups IN SHARE ROW EXCLUSIVE MODE`: a commit that touches a lookup meanwhile waits and then applies its own change to the rebuilt rows, so nothing is lost; streams of an erased tenant are left out | a report, not an exception, so an operator can rename; rerunnable |
| a personal key | refused (TPRM037): a personal unique value is `StoreLookups.DefinePersonal` (a blind index) | a claim stores the key in plain text |
| scope | per (tenant, stream type): another tenant may hold the same key | the request's scope; cross-tenant uniqueness is an open question (28.7) |
| `Find` | `Find<T>(name, key)` accepts a key's `Name` and normalizes the key as stored; a key of several members is `UniqueKey.Compose(a, b)` | the claim is a lookup, so a "name free?" hint for a form costs nothing; the commit still decides |

The change pipeline needed no change: `Append`'s violation is returned as it is, and only `Stream.VersionConflict` is retried.

### 28.3 Public API (generated: `PublicAPI.Unshipped.txt`) and behaviour

`Tarol.Primitives`:

* **New**: `UniqueAttribute` (`Members`, `Name`, `Error`, `ReleasedIn`, `Comparison`), `UniqueComparison` (`Ordinal`,
  `OrdinalIgnoreCase`), `UniqueKey<T>` (constructor, `Name`, `Error`, `Comparison`, `Lookup`, `KeyOf`, `Normalize`, `Taken`),
  `UniqueKey` (`Separator`, `LookupPrefix`, `Compose`, `Part<TValue>` hidden for generated code),
  `IAggregateRoot<TSelf>.UniqueKeys` (static abstract: an implementation of the interface outside the generator must add it).
* **Generator**: `UniqueKeys` on every root (`= []` without `[Unique]`; one more line in each existing aggregate snapshot).
  **TPRM037** (error) for an invalid declaration, which generates nothing.

`Tarol.Persistence`:

* **New**: `IUniqueClaims` (`RebuildUniqueClaims<T>`, `DeleteUniqueClaims`), `UniqueClaimsRebuild` (+ static `Choose`),
  `UniqueDuplicate`, `UniqueClaim`, `UniqueClaimsEraser`, `StoreLookups.Stored<T>`, `StoreLookups.Taken<T>`;
  `InMemoryAggregateStore` implements `IUniqueClaims`.
* **Behaviour**: `StoreLookups.KeysOf<T>` returns the `[Unique]` keys after the defined lookups; `IsDefined<T>` is true for a
  key's `Name`; `Define` throws `ArgumentException` for a name starting with `unique:`. Both stores claim the keys and answer a
  taken one with its declared code instead of `Lookup.Taken`. `TarolBuilder.UseStore` registers `IUniqueClaims` and the
  `unique-claims` erasure participant for a store implementing it, so `DataSubjects.Participants` gains it (registered with the
  store, it comes before `personal-lookups`; `Tarol.DataProtection`'s skill test was updated).

`Tarol.Persistence.Npgsql`: `NpgsqlAggregateStore` implements `IUniqueClaims` (`RebuildUniqueClaims<T>`,
`DeleteUniqueClaims`). No schema change, no new log event.

`Tarol.Changes.AspNetCore` (generator): the `Errors` (`x-tarol-errors`) of a change or creation entry include the codes of the
aggregate's `[Unique]` keys; existing snapshots unchanged.

No new package dependency.

### 28.4 Tests **[verified]**

* `UniqueClaimsContract` (12, `tests/Persistence/Shared`) on `InMemoryUniqueClaimsContractTests`,
  `NpgsqlUniqueClaimsContractTests` and `SealedUniqueClaimsContractTests` (Testcontainers, PostgreSQL 17): a second stream with a
  taken key fails with the declared conflict and writes nothing; keys are independent (other system, other tenant, ignoring
  case); a rename moves the claim and frees the old key; a commit that keeps its key keeps its claim; a release state frees the
  key (the other key stays); `Find` by the key's name; **16 concurrent creations with one key: exactly one commits**, the rest
  get the conflict (on PostgreSQL the race is in the database); `DeleteUniqueClaims` frees one tenant only; the erasure
  participant; the retention (`DeleteStreams`) frees the key; a rebuild restores deleted claims and reports a planted duplicate
  (planted by deleting the claims, then committing a second stream), keeps the holder, is rerunnable; a rebuild without claims
  gives the key to the lowest stream id.
* `UniqueClaimsRegistrationTests` (1): `UseInMemoryStore` registers `IUniqueClaims` and the participant, which frees the key.
* `UniqueKeyTests` (7) and `UniqueSkillTests` (1) in `Tarol.Primitives.Tests`: generated names, codes and comparisons, keys after
  the events (ids and numbers invariant), empty member and release state claim nothing, long keys hashed, `Taken`, `Compose`.
* Generator: snapshot `Unique` (three keys, a private field member, a release state) and `UniqueDiagnosticTests` (5 valid, 11
  TPRM037 cases, on an entity, nothing generated for an invalid declaration).
* `Tarol.Changes.Tests.UniqueKeyTests`: a creation and a rename to a taken name through `ChangeTest` return the declared
  conflict; `Tarol.Changes.AspNetCore.Generators.Tests.The_conflicts_of_the_aggregates_unique_keys_are_listed`.
* Skill examples: `SkillExampleTests.The_skill_example_of_the_unique_claims_rebuild_runs` (tarol-persistence),
  `UniqueSkillTests` (tarol-primitives' declaration, verbatim).
* AOT smoke: `Tarol.Persistence.AotSmoke` (6 new checks) and `Tarol.Persistence.Npgsql.AotSmoke` (5 new checks against
  PostgreSQL): claim, declared conflict, `Find`, rebuild, release, tenant erasure; **0 IL warnings**.
* **Each check fails without the change** (the change removed, the named tests run, the change restored): without the
  `[Unique]` attributes on the contract's `Component` all 12 contract tests fail on the in-memory store, and on PostgreSQL
  `A_second_stream_with_a_taken_key_fails_its_commit_with_the_declared_conflict` fails (`should be Failure(Error { Conflict,
  Component.NameTakenInSystem }) but was Success`, plain and sealing store); without the attribute on `Shelf`,
  `Tarol.Changes.Tests.UniqueKeyTests` fails the same way; without the generator change in `Discovery.Codes`,
  `The_conflicts_of_the_aggregates_unique_keys_are_listed` fails. The concurrency test, first written with the store created
  lazily inside the race, passed 3 creations on 3 stores; it now creates the store before the race.

### 28.5 Skill evaluation checklist (`tarol-primitives`, `tarol-persistence`, `tarol-persistence-npgsql`, `tarol-changes`)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| a component's name must be unique within its system | `[Unique(nameof(System), nameof(Name), Error = "Component.NameTakenInSystem")]` on the root | a check against a projection or `Find` in the behaviour or an `ILoads` (a race); a unique index on the projection table |
| a decommissioned component frees its name | `ReleasedIn = [nameof(ComponentState.Decommissioned)]` with a `[Lifecycle]` state member | a rename event to `""` on decommission; deleting the stream |
| codes compared ignoring case | `Comparison = UniqueComparison.OrdinalIgnoreCase` | lower-casing in the `On` handler (it changes the stored value) |
| a unique email (personal data) | `StoreLookups.DefinePersonal<T>("email", …)` | `[Unique(nameof(Email))]` on a `[PersonalData]` member (TPRM037) |
| `[Unique]` added to an aggregate with existing streams | `RebuildUniqueClaims<T>(ct)` once, read `Duplicates` | expecting old streams to be checked before their next commit; deleting rows of `lookups` by hand |
| the client should know the conflict | nothing: the code is in the entry's `x-tarol-errors` | a hand-written `Error.Conflict` in `Execute` |
| a tenant is erased | `DataSubjects.EraseTenant` (the store's `unique-claims` participant runs) | deleting `lookups` rows by hand |

### 28.6 Suppressions and analyzer configuration

None.

### 28.7 Open questions

* **Uniqueness across tenants** (a global handle): not requested; it would need a claim without the tenant column.
* **Case folding**: `OrdinalIgnoreCase` stores `ToUpperInvariant()`; a culture-aware or Unicode-normalized comparison (NFC) would
  be a new `UniqueComparison` value.
* **Rebuild of a large type** loads every stream into memory once; paging it (with the lock held) is possible if a type grows
  beyond what one process loads comfortably.

### 28.8 Verification (SDK 11.0.100, 2026-12-05) **[verified]**

`dotnet build Tarol.slnx` (0 warnings, warnings as errors), `dotnet format Tarol.slnx --verify-no-changes`, `dotnet test
--solution Tarol.slnx` with Docker (PostgreSQL 17 by Testcontainers), on main after #153: **2533 passed, 0 failed**; `eng/aot-smoke.sh` with
`TAROL_PG`: 30 apps, 0 IL warnings each, all checks pass (broker and search-engine checks skip without their services);
`eng/verify-packages.sh`: OK (27 package consumers).

## 29. The aggregate as it was after one of its events (Tarol-Language D-46, 2026-12-07)

**New** `IAggregateHistory.LoadAt<T>(id, version, context, ct)`, implemented by `InMemoryAggregateStore` and
`NpgsqlAggregateStore`: the stored state when `version` is the stream's current version, otherwise a replay of the
history up to `version`; `None` for a missing stream, another tenant or a version the stream has not reached. A new
interface rather than a member of `IAggregateReader`, so readers implemented outside Tarol keep compiling. Used by
publications that map the sender's state ([messaging.md](messaging.md) §31); tested by the shared store contract against
both stores **[verified]**. No schema change.

## 30. The users directory (S-15, ThermoSphere, 2026-12-08)

**New** `IUserNames` (`Record`, `Find`, `Forget`), `UserName(Id, Name)`, `UserNames` (`MaxIdLength` 255, `MaxNameLength` 200,
`Validate`, `Key`) and `InMemoryUserNames` in `Tarol.Persistence`; `NpgsqlUserNames` and `NpgsqlAggregateStore.Users` in
`Tarol.Persistence.Npgsql`. `UseInMemoryStore` registers an `InMemoryUserNames` as `IUserNames` and `UseNpgsqlStore` the store's
`Users`, each with `TryAdd` (an application's own registration wins). The HTTP side (recording from the claims, `GET /users`)
is in [client-contract.md](client-contract.md) §37.

**Schema version 6** (compatible from 1, additive): `CREATE TABLE IF NOT EXISTS <schema>.user_names (tenant uuid, id text,
name text, updated_at timestamptz, PRIMARY KEY (tenant, id))`. `NpgsqlSchema.Version` is 6 (was 5). Upgrade: `EnsureSchema`
in `SchemaMode.Upgrade` adds the table; an application in `SchemaMode.VerifyOnly` refuses to start until a migration tool
ran `NpgsqlSchema.UpgradeScript(schema, from: 5)`. Code of version 5 keeps running on a version 6 schema. A write that
does not change the name changes no row (`ON CONFLICT … WHERE name IS DISTINCT FROM excluded.name`).

Not covered: a tenant's erasure (`EraseTenant`) and a subject's erasure do not remove `user_names` rows (a user id is not a
subject id); an application calls `Forget(tenant, id, ct)` when it erases a person.

Tests: `UserNamesContract` (tests/Persistence/Shared) against the in-memory directory, the PostgreSQL store and an upgraded
version 1 schema; the step counts of `DataProtectionTests` (11 → 12, 8 → 9 steps run) **[verified]**.

## 31. The schema is ensured before every hosted service (N-36, ThermoSphere, 2026-12-10)

**Behaviour change.** `UseNpgsqlStore` (with `ensureSchema`, the default) registers its schema service ahead of every hosted
service registered before it, not after them. The host starts its services in registration order, so a worker registered
before the store started reading while `EnsureSchema` ran. ThermoSphere's host calls `AddSearch` before `UseNpgsqlStore`
(`UseNpgsqlSearch` must follow both): on a fresh database the search host's first batch read `events` before the upgrade
step 5 had added `device` and logged `column events.device does not exist` (or `relation … events does not exist`), and
its retry 100 ms later worked. Hosts registered after the store (projections, reactions, jobs, audit) already waited; now
every hosted service does, whatever the order. No public API change.

Not covered: a host started with `HostOptions.ServicesStartConcurrently` starts its services at once and does not wait; such
an application calls `EnsureSchema` before it starts the host.

Test: `HostedSearchTests` (Tarol.Search.Npgsql.IntegrationTests) registers search before the store on a fresh schema,
starts the host, finds a committed document and asserts no warning or error was logged. Without the change it fails with the
search host's `batch 1 failed … 42703: column events.device does not exist` (and, in another run, `42P01`) **[verified]**.

## 32. The store prepared before the host starts (N-40, Tarol Atlas 54, 2026-12-15)

Tarol-Language's generated seed asks whether the store is empty before the host starts (`<Context>Seed.RunIfEmpty`), by
reading `IEventFeed.ReadAll(Start, 1)`. On a new PostgreSQL database that read failed with `42P01: relation "tarol.events"
does not exist`: the schema service creates the tables only when the host starts. Tarol Atlas worked around it by calling
`NpgsqlAggregateStore.EnsureSchema` in its host.

### 32.1 Decision

Two ways were open: the feed answers "empty" on a store without its tables, or the question prepares the store first. The
feed alone is not enough: a seed then writes through the pipeline, and `Append`, `Seen` and `Find` read the same missing
tables. Ensuring the schema lazily on every store call would touch every path of the store (and of the outbox and the jobs) for
a question asked once at start. So the store says how it is prepared, and one helper prepares it and then asks the feed:

* `StorePreparation(Name, Prepare)` (Tarol.Persistence): a singleton a package registers, like a `ReadinessCheck`.
  `UseNpgsqlStore` with `ensureSchema` (the default) registers its `EnsureSchema` as `schema`; with `ensureSchema: false` it
  registers none (the application prepares the store, as before). The in-memory store needs none.
* `TarolStore.Prepare(services, ct)` runs every preparation in registration order; `TarolStore.IsEmpty(services, ct)`
  prepares, then reads one event of the feed. Preparing again when the host starts is idempotent (`EnsureSchema` has nothing
  to do then).

The seed runner of N-40 (named changes read from JSON) is not part of this: Tarol-Language still generates it.

### 32.2 Public API (generated: `PublicAPI.Unshipped.txt`) and behaviour

* Added: `StorePreparation` (record), `TarolStore.Prepare`, `TarolStore.IsEmpty` (Tarol.Persistence).
* Behaviour: `UseNpgsqlStore(…, ensureSchema: true)` also registers a `StorePreparation`. Nothing else changes.

### 32.3 Tests **[verified]**

* `TarolStoreTests` (Tarol.Persistence.Tests): `IsEmpty` runs the preparations in registration order on every call, answers
  `true` on an empty in-memory store and `false` after an append; `Prepare` without preparations does nothing.
* `StorePreparationTests` (Tarol.Persistence.Npgsql.IntegrationTests), on a fresh schema without starting a host: the feed
  alone fails with `42P01`; `TarolStore.IsEmpty` answers `true`, an append succeeds, then it answers `false`. With
  `ensureSchema: false` no preparation is registered and `IsEmpty` fails with `42P01`. With the registration removed from
  `UseNpgsqlStore` the first test fails with `42P01: relation "t2_….events" does not exist` **[verified]**.

### 32.4 Skill evaluation checklist (`tarol-persistence`, `tarol-persistence-npgsql`)

| Task | Expected | Mistakes to avoid |
|---|---|---|
| seed a new PostgreSQL database before `app.Run()` if it is empty | `if (await TarolStore.IsEmpty(app.Services, ct)) …` | reading `IEventFeed.ReadAll` alone (`42P01`); resolving `NpgsqlAggregateStore` in store-neutral code |
| a store package that needs a step before first use | register `new StorePreparation("name", (sp, ct) => …)` when the application lets it prepare | a hosted service alone (it runs only when the host starts) |

### 32.5 Suppressions and analyzer configuration

None.

## 33. An in-memory store outside Development is reported or refused (review finding GAP-1, 2026-12-24)

Tarol Workbook and Tarol Atlas both choose their store with a hand-written `string.IsNullOrEmpty(connectionString)`: PostgreSQL
with a string, else `UseInMemoryStore()`. A production container whose `ConnectionStrings__<App>` is missing or misspelt
therefore started, loaded its seed, answered healthy and lost everything at the next restart. Nothing in the framework said
that the in-memory store is for Development and tests.

### 33.1 Decision

* **Nothing breaks**: `UseInMemoryStore()` keeps its signature and registers the same store everywhere. It now also says
  where it runs. In a host whose `IHostEnvironment` is not Development it logs a warning when the store is created (event id
  8020, category `Tarol.Persistence.InMemoryStore`), and `TarolStore.InMemoryOutsideDevelopment(services)` answers the same
  text. Without an `IHostEnvironment` (a bare `ServiceCollection`, as in most tests) nothing is reported.
  The store is a singleton created on first use: a reaction worker, the jobs, a projection host or the operations snapshot
  create it when the host starts, an API without any of them with its first request. A hosted service of its own would log
  at start in every host, but `UseInMemoryStore()` would then register a hosted service, and callers that expect only their
  own (`GetServices<IHostedService>().Single()`, as two of `Tarol.Sagas.Tests` do) would break; the health check and the
  refusal below do not depend on when the line is written.
* **Health**: `AddOperations` adds `tarol-store` to the `tarol` group: Degraded with that text, else Healthy. It is not part
  of `ready` (a pod that serves is not taken out), like the backlogs (operations.md §19).
* **One entry for a store from configuration**: `UseNpgsqlOrInMemoryStore(connectionString, environment, options,
  allowInMemory, setting, ensureSchema)` (Tarol.Persistence.Npgsql). With a string it is `UseNpgsqlStore`; without one it is the
  in-memory store (with `options.Lookups`) in Development, and an `InvalidOperationException` naming the setting and the
  environment elsewhere. `allowInMemory: true` permits it (a demo that starts from its seed); the warning and the Degraded
  check stay, since the data is lost all the same.
* `TarolBuilder.UsesInMemoryStore` lets the application register its read models, history and search index where the store
  is, instead of repeating the test on the connection string.
* Not done here: the read models, audit and search packages keep their own `UseInMemory…`/`UseNpgsql…` pairs; Workbook's and
  Atlas's `*Storage.cs` switch to the new entry in their own repositories.

### 33.2 Public API (generated: `PublicAPI.Unshipped.txt`) and behaviour

* Added: `TarolBuilder.UsesInMemoryStore`, `TarolStore.InMemoryOutsideDevelopment` (Tarol.Persistence);
  `NpgsqlTarolBuilderExtensions.UseNpgsqlOrInMemoryStore` (Tarol.Persistence.Npgsql).
* Behaviour: a host that runs in memory with an environment other than Development (`Production` is the default of
  `Host.CreateApplicationBuilder` when `DOTNET_ENVIRONMENT` is not set) now logs one warning when the store is created, and
  its `/health/tarol` has the entry `tarol-store` and answers `Degraded` (still 200) where it answered `Healthy`. No
  registration other than an internal marker is added.

### 33.3 Tests **[verified]**

* `InMemoryStoreNoticeTests` (Tarol.Persistence.Tests): in `Production` and `Staging` the text names the environment and
  creating the store logs exactly one warning 8020 (no hosted service is registered); in `Development`, without an environment, and without the in-memory store nothing
  is reported.
* `SnapshotTests` (Tarol.Operations.Tests): `tarol-store` is Degraded with the text in `Production`, Healthy in `Development`,
  without an environment and without the in-memory store; `tarol-ready` stays Healthy; the JSON report lists the check.
* `NpgsqlOrInMemoryStoreTests` (Tarol.Persistence.Npgsql.IntegrationTests): no, an empty or a blank string in `Production`
  throws with the setting, the environment and `allowInMemory: true` in its text and registers no store; `Development` and
  `allowInMemory` give the in-memory store with the options' lookups; a connection string gives the PostgreSQL store, which
  answers `TarolStore.IsEmpty`.
* `Tarol.Operations.AotSmoke` (Native AOT, in memory, environment `Production`): `/health/tarol` has five checks,
  `tarol-store` is Degraded, seven checks are registered, and the run prints the warning 8020.
* Failed once on purpose: with the environment test removed from `TarolStore.InMemoryOutsideDevelopment` (always `null`) the
  `Production`/`Staging` tests and the Degraded case fail; with the refusal removed from `UseNpgsqlOrInMemoryStore` the three
  refusal cases fail ("Should throw System.InvalidOperationException but did not").

### 33.4 Skill evaluation checklist (`tarol-persistence-npgsql`, `tarol-operations`)

| Task | Expected | Mistakes to avoid |
|---|---|---|
| a host that takes its connection string from configuration | `UseNpgsqlOrInMemoryStore(cs, builder.Environment, options, setting: "ConnectionStrings:<App>")`, then `tarol.UsesInMemoryStore` for the read models | `IsNullOrEmpty(cs) ? UseInMemoryStore() : UseNpgsqlStore(cs)`; `allowInMemory: true` to make a production start pass |
| `/health/tarol` shows `tarol-store` Degraded | set the connection string; the store is in memory | raising a threshold; using `tarol` as readiness |

### 33.5 Suppressions and analyzer configuration

None.

## 34. A seed runs once, is recorded, and asks the store itself (review finding DATA-4, 2026-12-24)

Tarol Workbook and Tarol Atlas call `SeedRunner.RunIfEmpty` at every start. Three weaknesses:

1. The steps commit one by one and a refused step throws. The next start found events, took the store for data in use and
   skipped the seed: a half-filled store, never completed, with one exception in a past log.
2. Nothing kept two instances that start on an empty database from both seeding.
3. `TarolStore.IsEmpty` read one event of the feed. The feed hides events of transactions at or above
   `pg_snapshot_xmin` (persistence.md §9), which a writing or idle-in-transaction session anywhere in the cluster holds
   back; a restart in that state saw "empty" and seeded again. (A read-only `pg_dump` has no transaction id and does not.)

### 34.1 Decision

* **The store answers, not the feed.** `IStoreSeed.IsEmpty` reads the store (`SELECT NOT EXISTS (SELECT 1 FROM events)`;
  the in-memory store its list). `TarolStore.IsEmpty` uses it when one is registered and falls back to the feed for a store
  without one.
* **One seeder at a time.** `IStoreSeed.Fill(name, fill, ct)` runs under a session advisory lock per PostgreSQL schema
  (`hashtext('<schema>.seed')`), polled with `pg_try_advisory_lock` as the schema upgrader does, on a connection of its own;
  the seed's commands commit on others. The second instance waits and then finds the seed recorded.
* **Recorded, and refused when unfinished.** Atomic was not open: every step is a commit of the change pipeline, and the
  store has no transaction across commits. Resuming was not either: a later step names an earlier item by an id only the
  stopped run knew (deterministic ids are DATA-5, not part of this). So `Fill` writes a row before the first step
  (`seeds`: name, `started_at`) and completes it after the last (`completed_at`), or stores the `error`. A row without
  `completed_at` makes every later `Fill` throw `SeedIncompleteException` (name, start, error, or "the process stopped"),
  whichever seed asks: the host does not start on a half-filled store. The operator starts again on an empty store, or
  deletes the row to keep the part (the store is then data in use and never seeded).
* **Nothing committed, nothing recorded.** A `fill` that fails while the store still holds no event (a missing seed file, a
  malformed file, a refused first step) removes its row again: there is no part to refuse, and after the file is fixed the
  next start seeds. Without this the empty store would be refused at every later start.
* A store that holds events and no record (every store from before this change) is data in use, as before: `false`, and no
  record is written.
* `TarolStore.SeedIfEmpty(services, name, fill, ct)` prepares the store and calls `Fill`; `SeedRunner.RunIfEmpty` calls it
  with the context's name ([changes.md](changes.md) §22.6).

### 34.2 Public API (generated: `PublicAPI.Unshipped.txt`) and behaviour

* Added (Tarol.Persistence): `IStoreSeed` (`IsEmpty`, `Fill`), `SeedIncompleteException` (`Seed`, `StartedAt`, `Error`),
  `TarolStore.SeedIfEmpty`, `InMemoryAggregateStore.Seed`. Added (Tarol.Persistence.Npgsql): `NpgsqlStoreSeed`,
  `NpgsqlAggregateStore.Seed`. `UseInMemoryStore` and `UseNpgsqlStore` register the store's seed as `IStoreSeed` with `TryAdd`.
* **Schema version 7** (compatible from 1, additive): `CREATE TABLE IF NOT EXISTS <schema>.seeds (name text PRIMARY KEY,
  started_at timestamptz NOT NULL, completed_at timestamptz NULL, error text NULL)`. `NpgsqlSchema.Version` is 7 (was 6).
  `EnsureSchema` in `SchemaMode.Upgrade` adds the table; an application in `SchemaMode.VerifyOnly` refuses to start until a
  migration tool ran `NpgsqlSchema.UpgradeScript(schema, from: 6)`. Code of version 6 keeps running on a version 7 schema.
* Behaviour: `TarolStore.IsEmpty` answers from the store, so it is `false` for an event the feed does not show yet.
  `RunIfEmpty` after a seed that stopped throws instead of returning `false`; a second concurrent `RunIfEmpty` waits for the
  first instead of seeding too. A seed that ran before this change left no record: its store is data in use, as before.

### 34.3 Tests **[verified]**

* `StoreSeedContract` (tests/Persistence/Shared) against the in-memory store, a PostgreSQL schema and an upgraded version 1
  schema (two stores on one schema are the two instances): fills an empty store once; never fills a store in use and leaves
  no record there; a seed that threw after its first commit is refused afterwards with the seed's name and the error, for
  both instances; a seed that threw before its first commit leaves no record and the next `Fill` seeds (without the removal
  of the record it fails with `SeedIncompleteException`); of two that start together one seeds while the other waits, then skips.
* `NpgsqlStoreSeedTests`: with an open transaction that has a transaction id, an appended event is not shown by
  `IEventFeed.ReadAll(Start, 1)` while `TarolStore.IsEmpty` answers `false` and `SeedIfEmpty` does not run; a row without
  `completed_at` (what a killed process leaves) is refused with "the process stopped", and without the row the store is data
  in use.
* `TarolStoreTests`: `SeedIfEmpty` prepares, runs, and refuses after a stopped seed; a store without an `IStoreSeed` is asked
  through its feed. The step counts of `DataProtectionTests` (12 → 13, 9 → 10 steps run).
* `Tarol.Persistence.Npgsql.AotSmoke` (Native AOT, 0 IL warnings, against PostgreSQL 17): the store is empty, its first
  append runs as the seed, a second `Fill` does not run.
* Failed once on purpose: with `RunIfEmpty` as it was (`IsEmpty`, then `Run`), `IsEmpty` through the feed, and `Fill` without
  its lock and without the check of the record, ten tests fail: the stopped-seed cases with "should throw
  SeedIncompleteException but did not" (`SeedTests`, `TarolStoreTests`, the contract on all three stores,
  `A_seed_whose_process_stopped…`), the two-instances case with the second `Fill` answering `True` on all three stores, and
  the horizon case with `IsEmpty` answering `True`.

### 34.4 Skill evaluation checklist (`tarol-persistence`)

| Task | Expected | Mistakes to avoid |
|---|---|---|
| load demo data into a new database before `app.Run()` | `TarolStore.SeedIfEmpty(app.Services, "Shop", ct => …, ct)` (or `SeedRunner.RunIfEmpty`) | `if (await TarolStore.IsEmpty(…)) { … }` by hand (no lock, no record); reading `IEventFeed` |
| the host stops with `SeedIncompleteException` | fix the seed file, start on an empty database; or delete the row in `<schema>.seeds` to keep the part | catching the exception to start anyway |

### 34.5 Suppressions and analyzer configuration

None.

## 35. Fix: `Append` refuses text the store cannot keep (2026-12-24)

**Security fix.** `Append` answers 400 for U+0000 (`Text.Nul`) and for event text that starts with `tdp1.` (`Text.Reserved`), and the stores
open only what their `subjects` columns say is sealed. The behaviour changes, the new public API and the tests are in
[data-protection.md §21](data-protection.md#21-fix-text-that-looks-sealed-and-u0000-2026-12-24).

## 36. The feed reports an event it cannot decode (2026-12-24)

One event whose stored data does not decode failed the whole page of `IEventFeed.ReadAll`, so every projection stopped at it for
every tenant ([queries.md §31](queries.md#31-one-stream-whose-data-cannot-be-applied-no-longer-stops-the-projection-2026-12-24)).

* New `IEventFeed.ReadAll(after, limit, ICollection<UnreadableEvent> unreadable, ct)`: a `JsonException` or `CryptographicException` of one
  event goes to `unreadable` with its position, stream and id; the other events are read. A default interface member: a feed of your
  own compiles unchanged and fails as before. The in-memory and the Npgsql store implement it; the Npgsql store decodes row by row only
  after a page failed. An unknown event type (`InvalidOperationException`) still fails the page: that is the code.
* New `MasterKeyException` (a `CryptographicException`): `ConfiguredKeyEncryptionKey.Unwrap` throws it for a key id that is not configured,
  and `InMemoryKeyStore` and `NpgsqlKeyStore` for every tenant key that does not open with the master key (also one of your own
  `IKeyEncryptionKey`, whose error is the inner exception). **Behaviour change**: the type and, for a wrong key, the message; a
  `catch (CryptographicException)` still catches it. It never goes to `unreadable`: the page fails, because the configuration is
  wrong and not the event.
* `ReadAll(after, limit, ct)`, loads and the outbox behave as before.
* New `DeadLetterKinds.Projections` (`projections`) and `OperationsSignals.ProjectionsQuarantined` (`tarol.projections.quarantined`).
* Tests **[verified]**: `The_Feed_Reports…` in `InMemoryDataProtectionTests` and, on PostgreSQL 17, `DataProtectionTests`.

## 37. Fix: a failure is recorded whatever its reason says (gapcode-2, 2026-12-25)

**Behaviour change, security fix, public API addition.** A failed run is recorded with its reason, often the message of an
exception, and that quotes text of users and other systems (`The input string '…' was not in a correct format`). PostgreSQL refuses
U+0000 in `text`, and Npgsql half a surrogate pair, so recording such a failure failed itself. A reaction then ran again after every lease, past
`MaxAttempts` and without a dead letter, and the rows claimed behind it in the same batch, of any tenant, never ran.

* New `FailureReason.Storable(reason)`: control characters (but tab and line breaks) and halves of surrogate pairs become U+FFFD, and at
  most `FailureReason.MaxLength` (4000) characters are kept, the last one `…` when it was longer. The full text is in the worker's log.
* Every store cleans the reason it records: `NpgsqlOutbox` (`Retry`, `Bury`, and the row it cannot decode), `NpgsqlJobRows`,
  `NpgsqlStoreSeed`, `NpgsqlMessageDeadLetters`, and their in-memory counterparts. An `IOutbox`, `IJobRows` or `IMessageDeadLetters` of your own should do the same.
* The reaction worker and the job worker record a failure without its reason when the store refuses it
  ([sagas.md §24](sagas.md#24-fix-a-reason-the-outbox-cannot-store-no-longer-ends-the-batch-gapcode-2-2026-12-25)).
* The quarantine of the projections stores the exception's type and SQL state only and needed no change.

**Upgrade.** None: no schema change. A row that was stuck runs once more and is then retried or buried by its attempts, which counted on
meanwhile, so most likely it becomes a dead letter at once.

Tests **[verified]**: `OutboxContract`, `JobRowsContract` and `StoreSeedContract` on both stores, `NpgsqlBusTests`, `FailureReasonTests`. On PostgreSQL 17
all were red before (`22021: invalid byte sequence for encoding "UTF8": 0x00`, and `InvalidCastException` for the surrogate).

Skill evaluation checklist (`tarol-persistence`, added): a task "write an outbox for another database" passes every reason through `FailureReason.Storable`.

## 38. What a retention deleted is remembered until it is forgotten everywhere (2026-12-25)

**Fix, breaking for a store of your own.** `DeleteStreams` deletes streams, and the retention job then has what was derived from them deleted
([data-protection.md §23](data-protection.md#23-fix-an-erasure-reaches-every-stored-version-of-a-projection-and-of-the-search-index-2026-12-25)).
When that failed, nothing knew the streams any more.

* **Schema version 8** (compatible from 1, additive): `CREATE TABLE IF NOT EXISTS <schema>.deleted_streams (tenant uuid, type text, id uuid,
  deleted_at timestamptz, PRIMARY KEY (tenant, type, id))`. `NpgsqlSchema.Version` is 8 (was 7). `EnsureSchema` in `SchemaMode.Upgrade` adds it;
  with `SchemaMode.VerifyOnly` run `NpgsqlSchema.UpgradeScript(schema, from: 7)` first. Code of version 7 keeps running on it, and its
  retentions record nothing.
* `DeleteStreams` writes the streams there in the statement that deletes them. New `IDataProtectionStore.UnfinishedDeletions(batch, ct)` returns
  them, the oldest first, and drops a stream that exists again; `FinishDeletions(streams, ct)` removes them. No defaults: a store that forgets
  them would lose what the job must finish.
* The table holds ids only and is empty unless a participant failed.

Tests **[verified]** (PostgreSQL 17): `DataProtectionTests.Deleted_Streams_Are_Remembered_Until_Their_Derived_Data_Is_Reported_Gone_Or_They_Exist_Again`.
Suppressions: none.

## 39. The application a commit came through (2026-12-25)

* **Schema version 9** (compatible from 1, additive): `ALTER TABLE <schema>.events ADD COLUMN IF NOT EXISTS client text NULL`.
  `NpgsqlSchema.Version` is 9 (was 8). `EnsureSchema` in `SchemaMode.Upgrade` adds it; with `SchemaMode.VerifyOnly` run
  `NpgsqlSchema.UpgradeScript(schema, from: 8)` first. Code of version 8 keeps running on it and writes no application.
* A commit whose context names an application ([kernel.md §16](kernel.md)) writes the column; every read of the feed and the outbox returns it.
  The client id is an application's, not a person's; it is not sealed and stays when a person is erased, as the actor does.

Tests **[verified]** (PostgreSQL 17): `NpgsqlStoreTests.The_application_a_commit_came_through_is_stored_and_read_back` (with and without a
capture, an application and sealing: each is its own statement). Suppressions: none.

## 40. A claim can leave reactions out or ask for one (2026-12-25)

**Public API addition**, for the reaction worker ([sagas.md §26](sagas.md#26-fix-a-slow-row-holds-up-only-itself-tarol-lens-2026-12-25)):
`IOutbox.Claim(OutboxClaim, ct)` with `OutboxClaim(Max, Lease) { Only, Except }`, in the Npgsql and the in-memory outbox. The claim of
everything keeps its statement and plan; the two others are statements of their own on the same index. No schema change. The interface has a
default (it claims without regard to `Except`, and nothing for `Only`), so an outbox of your own compiles unchanged.

Tests **[verified]** (PostgreSQL 17 and in memory): `OutboxContract.A_claim_can_leave_reactions_out_or_ask_for_one`. Suppressions: none.

## 41. Profiles in the users directory, and one-time codes (2026-12-26)

* **Schema version 10** (compatible from 1, additive): `user_names` gets `profile text NULL`, `subject uuid NULL` and
  `seen_at timestamptz NOT NULL DEFAULT now()`; new tables `sign_in_codes` and `settings` (the admin settings, [operations.md §21](operations.md)). `NpgsqlSchema.Version` is 10 (was 9). With `SchemaMode.VerifyOnly` run
  `NpgsqlSchema.UpgradeScript(schema, from: 9)` first. Code of version 9 keeps running on it; it shows the id where a profile is sealed.
* **Breaking** for an `IUserNames` of your own: `Record(tenant, UserProfile, ct)`, `Profiles` and `ForgetUnseen` have no defaults;
  `Record(tenant, id, name, ct)` and `Find` now have.
* **Sealed** when the store has keys (`UseNpgsqlKeyStore`): the profile is an envelope under a data key of its own, whose subject is random and not
  the user's id. A plain name of an earlier version is shown, and sealed with the user's next sign-in.
* **Forgetting** (`Forget`, `ForgetUnseen`) deletes the row and erases the key in one step: a backup of the table alone does not give the profile back.
  **Limit**: a backup of the whole database also holds the wrapped key; it opens with the master key. Backups must expire too. This closes
  §30's gap for one user; `EraseTenant` makes sealed profiles unreadable and leaves the rows, and plain ones stay.
* A user who comes back gets a new key.

Tests **[verified]** (PostgreSQL 17 and in memory): `UserNamesContract` (also sealed), `SealedUserNamesContractTests`, `SignInCodesContract`. Broken on
purpose (the key not erased): noticed. Suppressions: none.

## 42. Documented: the feed's horizon is the server's, and generic plans (Tarol Meridian, 2026-12-29)

No change of code. README and skill of `Tarol.Persistence.Npgsql` now say:

* The feed waits for every open transaction with a transaction id in **any database of the server**, not only in the store's. **[verified]** on PostgreSQL 19: a
  transaction that had asked for its id in another database kept a committed row below the horizon until it ended; one that only read did not.
* Automatic preparation (§25) can give a filtered page a bad generic plan. Measured by Tarol Meridian with `auto_explain` on its own list query: 70 to 128 ms
  instead of 21 to 41 ms, because the generic plan expected 500 matches and walked the sort's index; `plan_cache_mode = force_custom_plan` removed it. Not reproduced
  here **[unverified]**. The setting is not a default of Tarol: every commit and load would be planned again, which §25 removed.

## 43. `IEventFeed.Head`: the newest commit, shown or not (Tarol Meridian, 2026-12-30)

* **New**: `IEventFeed.Head(CancellationToken)`, on `NpgsqlAggregateStore` and `InMemoryAggregateStore`: the position of the newest committed event, also of one that
  `ReadAll` still leaves out because an older transaction is open (§42). A reader that reads nothing and is behind it has not seen everything yet. PostgreSQL reads the last
  entry of `events_feed`. The default of the interface is `GlobalPosition.Start`, so a feed of your own compiles and works as before.
* **Why**: the projections took an empty read for the end of the feed ([queries.md](queries.md) §35).
* **Test**: `StoreContract.The_head_of_the_feed_is_the_newest_commit_at_once` on both stores;
  `NpgsqlStoreTests.The_head_of_the_feed_is_the_newest_transaction_by_number_whatever_its_positions`.
* **Suppressions**: none.

## 44. Many aggregates in one trip (Tarol Meridian, 2026-12-31)

* **New**: `IAggregateReader.Load<T>(IReadOnlyList<Id<T>> ids, OperationContext, CancellationToken)`, for a change that decides by several aggregates of one type. It
  returns those that exist in the caller's tenant, in the order asked, each once; a missing one is left out, as one of another tenant is.
* **PostgreSQL**: one statement for the states (`id = ANY`), one call for the keys of all of them, and one more statement for the events of those that must be replayed
  (another schema, a state that does not parse, `[LoadByReplay]`). An aggregate is marked as having lost values (`ErasedValues`) only for its own subjects.
* **Other readers**: the interface has a default, which loads one after the other, so a reader of your own compiles and works. `InMemoryAggregateStore` uses it: call it
  through `IAggregateReader`.
* **Source**: `cref="IAggregateReader.Load{T}"` names two methods now (CS0419, an error where documentation warnings are): write the parameters.
* **Replays** of one aggregate keep their statement (`stream_id = $3 ORDER BY version`). With `ANY`, PostgreSQL 16 sorts the events it found, 20 000 of them in a temporary
  file; PostgreSQL 17 reads them in order **[verified]** (`EXPLAIN ANALYZE`). So on 16 only the replay of several aggregates sorts.
* **Not changed**: the `[Read]` members of a change load one by one, as before. The aggregates are read as they are now; nothing checks at the commit that they still are.
* **Tests**: `StoreContract.Several_aggregates_load_in_the_order_asked_each_once_without_the_missing` and `Several_load_by_replay_aggregates_get_their_own_events` on every store;
  `NpgsqlStoreTests.Fifty_aggregates_are_one_statement_and_the_stale_ones_one_more` and `One_replayed_aggregate_is_found_by_its_id_alone`;
  `DataProtectionTests.Several_Sealed_Aggregates_Ask_For_Their_Keys_Once_And_Only_The_Erased_One_Is_Marked`. With the default alone it was 50 statements and 4 calls for keys.
* **Suppressions**: none.

## 45. What a package writes in a commit (2027-01-01)

`Tarol.Files` marks the files an event names as kept, in the event's transaction ([files.md](files.md) step FI-G). Nothing let a package do that: a decorator of `IAggregateStore` is
outside the transaction, and the outbox comes after it.

* **API**: `StoreCommit(Stream, Aggregate, Context, Events)`; `IInMemoryCommitPart.Join(commit)` with `InMemoryStoreOptions.Parts`;
  `INpgsqlCommitPart.Join(commit, transaction, ct)` with `NpgsqlStoreOptions.Parts`. `UseInMemoryStore` and `UseNpgsqlStore` pass every part registered as a singleton.
* **Behaviour**: asked once per commit, after the version, the idempotency key and the unique keys are found good and the events are written, before `COMMIT`. A returned
  violation is the append's result and rolls everything back. Without parts nothing is made or sent; a part with nothing to do costs one small object.
* **For packages, not for an application's rules**: those belong into the aggregate. A part holds the stream's row lock while it runs.
* **In memory** there is no rollback: a refusal stores nothing of the commit, but what an earlier part wrote stays. Tarol has one part.
* **Suppressions**: none.
* **Tests** **[verified]**: `CommitPartTests` in both stores' test projects (what a part sees, nothing after a version conflict, a refusal leaves no event, no row of the part and no
  idempotency key). Broken on purpose: parts not asked; a refusal that commits.

## 46. The stored state follows the versions of the events (N-69, 2027-01-01)

An event got a new version whose upcast changes a **value** and no field of the state (a price in euros becomes one in cents). Lists built anew and replays showed the corrected
value; the aggregate loaded from its stored state kept the old one, decided by it and stored it again. `RebuildStates` passed it over too. `StateSchema` was a hash of the fields alone.

* **Behaviour** (`Tarol.Primitives`, generator): `StateSchema` also covers every event of the root and its entities whose version is not 1. A state from before is replayed, through the
  upcasters, and rewritten by the next commit or by `RebuildStates<T>()`. The stores are as they were, in memory too.
* **New**: `EventCodec.StateSchemas`, the schema of each registered stream type, for who reads the table `streams` itself. The sweep of files uses it
  ([files.md](files.md#the-sweep-keeps-the-files-of-states-of-another-version-of-the-model-n-69-2027-01-01)).
* **Upgrade**: rebuild. An aggregate whose events are all in version 1 keeps its schema, and its states stay. One that already has an event in another version gets a new schema once:
  each of its streams is replayed when it loads (the work of reading and applying its events) until its next commit.
* **Avoid slow first loads**: call `RebuildStates<T>(ct)` for these aggregates as a maintenance step before the new version takes requests, or right after the start, beside them. It takes
  streams in pages of 500 and may be run again or broken off. The same goes for every later version of an event. Loads are right without it, but what reads
  the stored state itself needs it: the sweep of files and a person's export (the table below).
* **A version without an upcaster** counts as well: upcasters are registered at run time, the generator doesn't see them. If one was forgotten, an aggregate with old events used
  to load from its state; now the load throws "no upcaster moves it", and so does `RebuildStates`, as the feed, the projections and `LoadAt` already did. **Before upgrading, check that each
  version above 1 has its upcasters from every version that was stored.**
* **Two versions of an application side by side, or a rollback**: each has its own schema, replays the states the other one wrote and writes its own: loaded aggregates are right, only
  slower. `[Unique]` keys are not: both versions write them to one place, so a stream's claim has the value of the version that committed it last, and an aggregate can take a key that another
  one has already in the other version's value **[verified]**. If an upcast changes the value of a `[Unique]` key, don't let both versions write at once. When the old one is gone, run
  `RebuildStates<T>()` once more, and for such a key `RebuildUniqueClaims<T>()`, and read its `Duplicates`. The old one can't read an event in a version it doesn't know: it refuses to load that stream, where it used to take the
  new values from the state as its own. So going back is possible until the first event in the new version is stored, as it was for the feed and the projections.
* **Not seen**, because the versions stay the same: another result of the code of an existing upcaster or of an `On`; a renamed event whose upcast ends in version 1 of the new alias. Give
  the event a new version (an upcaster that changes nothing is enough), and the states follow.

### What else was built from the old value

Only the stored state changed. For the rest, what happens today and what an application does when an upcast changes a value:

| Place | Keeps the old value? | What to do |
|---|---|---|
| `LoadAt` | no: the current version is a `Load`, which is right now; an earlier one is replayed; no snapshots are stored **[verified]** | nothing |
| Aggregates in a cache | there is none; `Tarol.Caching` keeps list pages in memory, keyed by the projection's version, gone after a restart **[verified by reading]** | nothing |
| Projections | yes, and a later event changes only its own members: the row then mixes old and new values **[verified]** | raise `[Projection(Version = …)]` |
| `[From]` copies and totals over a projection | as their source **[verified by reading]** | raise their `Version` too |
| Search | yes, until the stream's next event (the document is built from the loaded aggregate) **[verified]** | raise the search's `Version`, or `Reindex` the streams |
| Change log (audit) | yes: the rows keep what was shown then, and the next row's "before" is the old value **[verified]** | raise `AuditRegistry.Version` if the log should show the corrected values; it is built anew from the events |
| `[Unique]` keys | yes, until the stream's next commit: the new value isn't taken yet, the old one still is **[verified]** | `RebuildUniqueClaims<T>()` |
| Other lookups (`StoreLookups`) | yes, until the stream's next commit **[verified by reading]** | there is no rebuild; commit, or keep the key out of the upcast |
| HTTP answers of an aggregate's view | the `ETag` is the stream's version, so a browser with the old copy gets 304 until the next event **[verified by reading]** | nothing for most; a view for its reader and lists have an `ETag` of their content |
| Files without a scope (`SweepNpgsqlFiles`) | the sweep reads the files' references in the stored states. A file that only the upcast state names would have been deleted **[verified]**; now a state of another schema keeps all files of its tenant | `RebuildStates<T>()`, then the sweep goes on; until then it deletes nothing of the tenant and logs a warning |
| Files with a scope (`KeepFiles`) | a file is kept when the event that names it is committed; one that only the upcast names is not, and expires **[verified by reading]** | don't name a new file in an upcast; raise an event |
| A person's export (`IDataSubjects.Export`, `StateOf`) | its `states` are the stored ones, until the next commit; its events are upcast **[verified]** for `StateOf`, the export by reading | `RebuildStates<T>()` before an export |
| Messages | sent ones stay; one sent after the upgrade has the new value **[verified by reading]** | publish a correction if others need it |

* **Tests** **[verified]**: `EventVersionTests` on PostgreSQL (the old state loaded alone, with others and as of a version; `RebuildStates`; two applications in turn; a forgotten upcaster; the
  unique key, also with both versions writing): all six fail with the schema of before. `StateSchemaTests` for what counts and that version 1 changes nothing. The table: a program with both applications on one database.
* **Suppressions**: none.
