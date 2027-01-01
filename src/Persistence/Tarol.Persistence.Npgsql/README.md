# Tarol.Persistence.Npgsql

The **PostgreSQL store** of Tarol, on plain Npgsql (no ORM): it implements `IAggregateStore` and `IEventFeed` of
`Tarol.Persistence`. Every commit writes, in one transaction and one round trip, the events with their metadata, the
aggregate's current state as queryable JSON, the unique lookups and the idempotency key. The tenant of the operation is
the first column of every key. Native-AOT ready. Depends on `Tarol.Persistence` and `Npgsql`.

## Install

```bash
dotnet add package Tarol.Persistence.Npgsql
```

## 30 seconds

```csharp
using Npgsql;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.Validations;

// [JsonSerializable(typeof(Auction.Opened))] … for every event, in your context
var db = new NpgsqlSlimDataSourceBuilder(connectionString).EnableArrays().Build();     // AOT: the slim builder, arrays on
var codec = new EventCodec(ValueObjectJson.Options(AppJson.Default)).Add<Auction>();
var lookups = new StoreLookups().Define<Auction>("lot", a => a.Lot);                   // share with your in-memory tests
var store = new NpgsqlAggregateStore(db, codec, TimeProvider.System, new NpgsqlStoreOptions { Lookups = lookups });
await store.EnsureSchema(ct);                                                          // or NpgsqlSchema.UpgradeScript(schema, 0) + SchemaMode.VerifyOnly

// then exactly as with any IAggregateStore: Load → decide → Prepare → Append(expected, key) → Committed
```

## What it stores

| Table (`tarol.` by default) | Key | Holds |
|---|---|---|
| `streams` | (tenant, type, id) | version (the concurrency guard), `schema`, `state jsonb` (the aggregate's current state) |
| `events` | (tenant, type, stream_id, version) | alias, alias version, entity and parent id, `payload jsonb`, `recorded_at` (one per commit), actor, `client` (schema version 9: the application the commit came through), correlation, causation, `traceparent`, `position` + `tx_id` (the feed) |
| `lookups` | (tenant, type, lookup, key) | the stream owning a unique key |
| `idempotency_keys` | (tenant, scope, key) | the first outcome of a keyed commit |
| `outbox` | id; unique (reaction, event_id) | one row per (event, reaction) from `NpgsqlStoreOptions.Reactions`, written in the commit; `due_at`, `head` (partial index), lease, claim id, attempts, last error |
| `outbox_dead` | id (the row's) | rows given up by the worker, with the last error; re-driven by a human |
| `jobs` | (tenant, name) | one row per (tenant, job): the stored schedule text, `enabled`, the cursor `next_at`, claim id, lease, attempts, last error (step 14) |
| `jobs_dead` | id | occurrences given up by the job host, with the last error and a pending `redrive` flag |
| `user_names` | (tenant, id) | the users directory (schema version 6, S-15): a user id's profile, sealed under a key of its own with a key store, and when the user was last seen (schema version 10) (`store.Users`, the `IUserNames` that `UseNpgsqlStore` registers; written by `Tarol.Changes.AspNetCore`'s `UseTarolUserNames`) |
| `settings` | key | the technical settings an administrator changed (schema version 10; `store.Settings`, `AddAdminSettings`), a secret sealed |
| `sign_in_codes` | (tenant, user_id, id_hash) | one-time codes sent for a change (schema version 10): hashes, what each is for, wrong tries, expiry (`store.SignInCodes`); old rows go with the next code |
| `seeds` | name | the record of a seed (schema version 7, DATA-4): its start, its end (`NULL` = it did not finish) and its error (`store.Seed`, the `IStoreSeed` that `UseNpgsqlStore` registers; written by `TarolStore.SeedIfEmpty`) |
| `deleted_streams` | (tenant, type, id) | the streams a retention deleted (schema version 8) until everything derived from them is gone; normally empty |

`type` is the aggregate's generated `StreamType`; the tenant is `00000000-0000-0000-0000-000000000000` without one.
Query the state with SQL (`state->>'lot'`); add expression or GIN indexes for your queries.

## Behaviour

* **Conflicts are results**: the stream row is updated only at the expected version and the events go in only if it was;
  a lost race returns `Stream.VersionConflict(expected, actual)`, a taken key `Lookup.Taken`, a stored key
  `Idempotency.DuplicateKey`. Nothing of a refused commit is written. Other database errors are exceptions.
* **Loads** read the stored state; another schema (a changed model or a new version of an event), no state, `[LoadByReplay]`, or a state that does
  not parse → the events are replayed, and the next commit rewrites the state. `RebuildStates<T>()` rewrites stale
  states ahead of time. `Load(ids, …)` asks for the states of all of them in one statement.
* **Events are the truth**: an alias or version without an event or upcaster throws on load.
* **The feed** (`ReadAll(GlobalPosition after, limit)`) returns events in (transaction id, position) order and only from
  transactions older than the oldest running one, so it never skips a late commit (`Head` is the newest commit, shown or not). Consequence: **a transaction that has written and
  stays open holds the feed back until it ends, in whatever database of the server it runs**: PostgreSQL counts transactions per
  server, not per database. All read models and the change log then stand still, and a new one answers 503. Set
  `idle_in_transaction_session_timeout` for the whole server, keep long imports and maintenance of other applications off it, and look for
  the cause in `pg_stat_activity` of every database (`backend_xid IS NOT NULL ORDER BY xact_start`).
* **Keys** are kept until you purge them: `PurgeKeys(now - TimeSpan.FromDays(7), 1000)` in a periodic job; a redelivery
  after its key was purged commits again.
* **Outbox** (`IOutbox`): with `Reactions` (the generated `GeneratedReactions.Set`, or `OutboxReactions.From(table)`),
  every commit writes one row per (event, reaction), due at the commit or at a scheduled reaction's `DueAt`.
  `store.Outbox.Claim(max, lease)` hands due **heads** to a worker with `FOR UPDATE SKIP LOCKED`, each with its
  `RecordedEvent` and `Traceparent`: a `head` column marks the oldest row of a (stream, reaction), so one stream's events
  reach a reaction in order, one at a time, and a claim costs the same however long the backlog; rows of a scheduled
  reaction are all heads and run by due time. `Complete` and `Bury` (to `outbox_dead`) promote the next row under a
  share lock on the stream row; `Retry(row, at, reason)` delays it; all return `false` after a lost lease.
  `DeadLetters`/`Redrive(id)` are for the human. `Notify = true` wakes `WaitForRows` at each commit (≈ 7 ms), at a cost to
  writers (≈ 30 % commits/s with 16 writers); the default is polling. The worker is `Tarol.Sagas`.
* **Job rows** (`IJobRows`, `store.Jobs`): the rows of the job host (`Tarol.Jobs`). `Claim(lease)` takes **one** enabled,
  due row (or a row with a pending re-drive, first) with `FOR UPDATE SKIP LOCKED` (~1 ms at any table size, partial index
  `jobs_due`); `Move`, `Advance`, `Extend`, `Retry` and `Bury` are one statement each, guarded by the claim id, and return
  `false` after a lost lease. `Sync` runs in one transaction under an advisory lock. Times are whole seconds; the cursor
  reads back unchanged from `timestamptz`.
* **Schema** (operations.md §4): versioned. `NpgsqlSchema.Script(schema)` is the version 1 baseline; `NpgsqlSchema.Steps`
  follow it (version 2: `operations_audit`, `dead_at` indexes built `CONCURRENTLY`). `EnsureSchema` takes a session advisory
  lock per schema by polling `pg_try_advisory_lock`, runs the baseline only on an empty (or pre-step-15) schema, then the
  missing steps with `lock_timeout` (`SchemaLockTimeout`, 2 s) and up to 5 attempts, and stores the version in the step's
  transaction. `schema_version.compatible_from` lets old and new code share a schema: a newer schema is accepted while it is
  compatible (a rolling deploy), otherwise refused with both versions. With a migration tool run
  `NpgsqlSchema.UpgradeScript(schema, from)` and set `SchemaMode = SchemaMode.VerifyOnly`. Tarol's steps stay additive
  within a major version: no volatile defaults, no plain `CREATE INDEX`, no drops or renames.
* **The feed's wake-up**: `NotifyFeed = true` sends `NOTIFY <schema>_feed` (`FeedChannel`) with every commit, so projection
  hosts (`Tarol.Queries.Npgsql`) wake at once instead of polling; off by default like `Notify`. `Append` returns the
  commit's `GlobalPosition` (its transaction and the position of its last event).

## A store from configuration

```csharp
var tarol = builder.Services.AddTarol(…)
    .UseNpgsqlOrInMemoryStore(builder.Configuration.GetConnectionString("Shop"), builder.Environment, options,
        setting: "ConnectionStrings:Shop");
_ = tarol.UsesInMemoryStore ? tarol.UseInMemoryReadModels() : tarol.UseNpgsqlReadModels();
```

With a connection string this is `UseNpgsqlStore(connectionString, options)`. Without one it is the in-memory store (with
`options.Lookups`), but only in Development: anywhere else it throws an `InvalidOperationException` that names the setting
and the environment, so a container whose connection string is missing or misspelt does not start, answer healthy and lose
its data at the next restart. `allowInMemory: true` permits it (a demo that starts from its seed); the store then still logs
its warning (8020) and `tarol-store` of `Tarol.Operations` is Degraded.

## Operations (step 15)

* The data source `UseNpgsqlStore(connectionString)` builds traces Npgsql commands only inside an activity: an idle
  worker's polls made 51 root spans per second. `TraceRootCommands = true` opts out; `TraceOnlyInActivities()` puts the
  filter on a data source you build.
* Snapshot signals (`tarol.reactions.backlog`, `.oldest_due`, `.dead`, `tarol.jobs.overdue`, `.dead`): index lookups and
  small counts, read once per poll.
* Dead letters: paged queries, `Discard`, and the audited `IDeadLetterSource` acts (`operations_audit` in the same
  statement as the re-drive or discard).

* **Prepared statements and a filtered page**: `UseNpgsqlStore(connectionString)` lets Npgsql prepare what runs often. From the sixth run
  PostgreSQL may use one generic plan for every value. That suits commits and loads, but for a page of your own SQL with a filter
  that is sometimes rare and an `ORDER BY … LIMIT`, it can walk the sort's index over all rows. If such a query is slow only after a few runs, look at it with
  `auto_explain`, and give it a data source of its own whose connection string has `Options=-c plan_cache_mode=force_custom_plan` (or
  `Max Auto Prepare=0`). Do not set it for the whole database: the store's own statements gain from the kept plan.

## Unique keys

The claims of `[Unique]` keys are rows of `lookups` (`lookup = 'unique:<Name>'`; a key over 128 characters is stored as its
SHA-256): no schema change. The commit claims them with the lookup statements in its transaction, so of concurrent
creations with one key exactly one commits and the others get the declared conflict. `RebuildUniqueClaims<T>` runs in one
transaction that locks `lookups` against writes (`SHARE ROW EXCLUSIVE`) first: commits that touch a lookup wait and then
apply their change to the rebuilt rows. Streams of an erased tenant are left out; `DeleteUniqueClaims(tenant)` serves the
erasure.

## Personal data (step 16)

Schema version 3 adds `tenant_keys`, `subject_keys`, nullable `subjects` columns and a GIN index (built concurrently);
version 4 adds the index `streams_retention` on `streams (type, updated_at)` (built concurrently, compatible from 1).
`NpgsqlKeyStore` caches unwrapped keys per process. An erasure writes the tombstone and a `NOTIFY` in one statement, and
every process evicts the key. With `NpgsqlStoreOptions.Keys`, `[PersonalData]` is sealed on `Append` and opened on every
read, personal lookups keep blind indexes, and `EnsureSchema` raises `compatible_from` to 3. The `subjects` columns say
what is sealed, not the text of the JSON: keep them when you copy or restore rows. `SealHistory<T>` seals plaintext written
before. `StreamsOf`, `EventsOf`, `StateOf`, `DeletePersonalLookups` and `DeleteStreams` serve
`Tarol.DataProtection`. Logs 8006–8008 (Debug).

## AOT

No reflection: SQL is plain text, JSON goes through your source-generated context and the generated state code. Use
`NpgsqlSlimDataSourceBuilder` with `EnableArrays()` (and `AutoPrepareUnlessSet()`: `UseNpgsqlStore(connectionString)` sets `Max Auto Prepare=64` unless the connection string sets it; `Max Auto Prepare=0` behind a pooler that cannot keep prepared statements); jsonb is sent and read as text, so `EnableJsonTypes()` is not
needed. The smoke app publishes with 0 IL warnings and runs against PostgreSQL natively.
