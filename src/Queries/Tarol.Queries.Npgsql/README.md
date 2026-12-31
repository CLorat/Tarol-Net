# Tarol.Queries.Npgsql

PostgreSQL read tables for [Tarol](https://github.com/CLorat/Tarol-Net) projections on plain Npgsql: a table per projection
version with typed columns from the generated column map and the row as `jsonb`, the tenant first in every key and index,
an index per sort, the checkpoint moved first and guarded in the same transaction as the rows, the building/current state
of a rebuild, list queries over the columns, SQL projections in the batch transaction, and the `LISTEN` wake-up on the
store's feed `NOTIFY`. Native-AOT ready.

## Install

```bash
dotnet add package Tarol.Queries.Npgsql     # brings Tarol.Queries and Tarol.Persistence.Npgsql
```

## 30 seconds

```csharp
// every process that reads or hosts projections
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>())
    .UseNpgsqlStore(connectionString, new NpgsqlStoreOptions { NotifyFeed = true })   // wake projections at each commit
    .UseNpgsqlReadModels()                                                             // the store's data source and schema
    .AddProjections(p => p.Add<AuctionRow>());                                         // only in the worker

[JsonSerializable(typeof(AuctionRow))]                                                 // the row is stored as jsonb
public sealed partial class AppJson : JsonSerializerContext;
```

## What it stores

```sql
CREATE TABLE tarol.projections (name text, version integer, tx xid8, pos bigint, state text, updated_at timestamptz,
                                PRIMARY KEY (name, version));                -- the checkpoint, 'building' / 'current'
CREATE TABLE tarol.rm_auction_list_v1 (tenant uuid, id uuid, version bigint, title text COLLATE "C", …, ends_at timestamptz,
                                       status integer, highest_bid numeric, doc jsonb, PRIMARY KEY (tenant, id));
CREATE INDEX rm_auction_list_v1_s3 ON tarol.rm_auction_list_v1 (tenant, ends_at, id);       -- one per [Sort]
```

A row with a `[From]` copy also gets `CREATE INDEX rm_<name>_v<n>_r<i> ON … (tenant, <reference>)`: the batch that saw an event
of a referenced stream reads the rows referencing it `FOR UPDATE` and rewrites the copy column and `doc` where the value differs,
in the batch transaction.

A projection that another one rolls up over (`[Count]`, `[Collect]`, `docs/migration/queries.md` §23) through a single `Guid`
reference gets `CREATE INDEX rm_<name>_v<n>_ref_<column> ON … (tenant, <column>)` (a list of ids uses its GIN index). Its
batches, re-folds and deletes recompute the rolled-up rows they referenced before and after with one `SELECT … GROUP BY` per
rollup, in their transaction, under `pg_advisory_xact_lock(hashtextextended('tarol.rollups:<table>', 0))` per rolled-up table;
the rolled-up projection's own writes take the same lock and compute their rows' rollups from the referencing table.

`NpgsqlReadModelSchema.Script<TRow>(schema)` returns the script (idempotent) for a migration tool; the host runs it when it
starts, under an advisory lock when a table, a column or an index is missing: a list that is complete starts while another one fills a new column. Text columns are `COLLATE "C"` so pages sort as in memory.

| Piece | Behaviour |
|---|---|
| `NpgsqlReadModelStore<TRow>` | `Write`: one transaction, first `UPDATE projections … WHERE tx = $from AND pos = $from` (a second runner waits on the row lock, finds 0 rows and re-reads; so does one that would take `current` back to `building`), then one `INSERT … SELECT unnest(…) ON CONFLICT DO UPDATE … WHERE t.version < excluded.version`; `Search`: the checkpoint, the page (`(sort, id) > ($v, $id)` for the cursor) and the count in one round trip; before any host prepared the table, `Checkpoint` is `Building` at the start and `Search` is `Error.Unavailable("Projection.NotPrepared")` |
| `NpgsqlReadModels` | `IReadModels` and `ISqlProjectionStore` (SQL projections: checkpoint guard, then your `Apply` in the same transaction); `DropVersion(name, version)` drops an old version's table and checkpoint (never automatic; refused for a version this process uses) |
| `NpgsqlProjectionQuarantine` | the streams the projections set aside, in `projection_quarantine` next to the checkpoints (created by the hosts); a re-drive or discard writes `operations_audit`. Never purged |
| `NpgsqlFeedSignal` | one `LISTEN <schema>_feed` connection, reconnected after a failure; the feed shows a commit only after every older transaction ended, so a host that a word leads to nothing reads again after 10, 20, 40 ms … up to its poll (1 s) |
| `NpgsqlProjectionPositions` | with `PushCheckpoints`: every batch (row and SQL projections) sends `NOTIFY <schema>_checkpoint, '<name>:<version>:<tx>:<pos>:<state>'` in its transaction after the guarded update (delivered after the commit); this `IProjectionPositions` holds one `LISTEN` connection per process, answers `Checkpoint` from memory and wakes `WaitFor` on the notification; it polls every checkpoint every 1 s and after a reconnect (backoff 250 ms … 10 s) |
| `UseNpgsqlReadModels(options, dataSource)` | registers the above and `IProjectionPositions` (`NpgsqlProjectionPositions` with `PushCheckpoints = true`, set in the worker and the API process); `Schema` and `Listen` default to the store's |

## Rebuild

Raise `Version` on the row record and deploy: the host builds `rm_<name>_v<n+1>` from the start of the feed while the old
version's table keeps serving the old code; the new version reports `Building` until it has every commit there was when it
came to the end of the feed, also those an open transaction of the server holds back. Drop the old one with `DropVersion` once
no running code reads it. Never `ALTER` or `TRUNCATE` a read table.

## Operations (step 15)

* **One runner per projection version** (`SingleRunner`, on by default): `NpgsqlProjectionGate` holds a session
  `pg_try_advisory_lock` per version, all of a process's locks on **one** connection (round 3: one per projection before,
  42 connections for 42 projections); the other hosts wait and take over within a second when the runner's session ends.
  Without it 4 runners wasted 75 % of their batches. The checkpoint guard stays.
* **Connections per process**: the store's pool (`Maximum Pool Size`, default 100) plus at most one session each for the
  gate, `PushCheckpoints` (positions), `Listen` (feed signal), the outbox's `Notify` and the key store's listener; the bus
  on the same `NpgsqlDataSource` (`UseNpgsqlBus()`) adds its `Notify` listener only. Of the pool, the projections borrow
  at most `MaxConcurrentBatches` (default 8) at once however many projections there are; requests, the reaction worker
  (`Workers`, 4; up to four times as many more while reactions are slow; an effect borrows one only to keep its lease and to record its outcome) and
  jobs (`Workers`, 2) borrow the rest. Cap the pool (`Maximum Pool Size=…` in the connection string)
  and size `max_connections` for processes × (pool + 5) plus other clients (Zitadel, tools).
* **`DropVersion`** tries with `lock_timeout` (`DropLockTimeout` 200 ms, `DropAttempts` 5) and throws `TimeoutException`
  while a session reads the old table, so readers never queue behind it.
* **Lag**: the snapshot signal `tarol.projections.lag` (seconds, per projection), for `Tarol.Operations`.

## Links

* Concept: `docs/architecture/queries.md`; decisions and measurements: `docs/migration/queries.md`.
* Agent skill: `skills/tarol-queries-npgsql/SKILL.md` (in this package).
