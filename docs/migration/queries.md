# Queries and read models: evaluation (step 12 design)

Evaluation of [queries.md](../architecture/queries.md): inventory of the old query code, candidates for where projections
run, where read models live and how they are declared, rebuild, list queries and pagination, consistency and the
authorization of lists, measurements against PostgreSQL 17, the owner's answers, and what PRs 12A–12D must do. **Design
only**: this PR changes no package code. Probe and output: [`probes/queries/`](probes/queries/),
[`output.txt`](probes/queries/output.txt), the inventory [`inventory.md`](probes/queries/inventory.md). Labels as in the
[conventions](../architecture/conventions.md). Source of the old code: `CLorat/Tarol@6a62f81`.

## 0. Summary

* **The old code has almost nothing to migrate** **[verified by reading]**: `Tarol.Paginations` is 17 lines (an offset
  request, a token request keyed by `Id<T>` only, a result of `IAsyncEnumerable` + `TotalCount`), with 0 tests and no
  user; the old CQRS `IQuery`/`IQueryHandler` is never implemented; no projection, read model, sort or filter exists.
  Review finding supporting #27 confirmed. Kept as ideas: both pagination shapes, now bounded, with an opaque cursor.
* **Decided model** (QR-1 … QR-7): a projection is a row record with `When` methods and a generated switch (QR-2); a
  `ProjectionHost` per projection reads `IEventFeed` after its stored `GlobalPosition` and writes rows and checkpoint in
  one transaction, guarded by the position it read from (QR-1); a table per projection version with typed columns and the
  row as `jsonb`, rebuilt as a new version next to the old (QR-3); list queries are query records with
  `[Endpoint("GET …")]`, cursor by default, offset bounded (QR-4); the commit's position and an opt-in read-after wait
  (QR-5); `Read<T>` plus claim-bound filters, no row rules on lists (QR-6); `Tarol.Queries`, `Tarol.Queries.Npgsql` and the
  endpoints in `Tarol.Changes.AspNetCore`, four PRs (QR-7).
* **Measured** (4 cores, PostgreSQL 17 in Docker): catch-up of 1e6 events 133k events/s (batch 2,000), the feed alone
  366k/s; the feed loop costs the commit nothing, an outbox row per event +0.5 ms; lag with NOTIFY p50 3.6 / p99 6.1 ms
  (poll 100 ms: 56 / 108 ms); a page of 50 at depth 900,000: offset 3.2 s, cursor 0.6 ms; Native AOT 0 IL warnings,
  7.8 MB, every check natively **[verified]**.
* **Found** (§5): offset repeats a row when an insert lands before the page; PostgreSQL refuses a `timestamptz` column
  generated from `jsonb`; the checkpoint guard serializes two runners by itself; an open transaction anywhere holds every
  projection back; the stored state writes enums as names and a wrong JSON path is silently empty; a rename swap stalls
  concurrent queries.
* **Plan** (QR-7): two new packages and one extended, four PRs 12A–12D; changes against steps 7, 8 and 10 in §10.

## 1. Inventory of the old code **[verified by reading]** (`CLorat/Tarol@6a62f81`)

Condensed; the full inventory with every file:line is [`inventory.md`](probes/queries/inventory.md).

| Project | Size | Public types | Tests | Users | Verdict |
|---|---|---|---|---|---|
| `src/Paginations/Paginations` | 17 lines, 3 files | `IPaginationRequest` (`IPaginationRequest.cs:3-6`, `init` on an interface), `OffsetPagination(Page = 1, PageSize = 10)` and `TokenPagination<T>(Id<T>? Token, PageSize = 10)` (`Pagination.cs:5,8`, no bounds), `PaginationResult<T>(IAsyncEnumerable<T>, int TotalCount)` (`PaginationResult.cs:3-6`) | `Class1.cs`, empty: 0 | template csprojs only | ideas only (§2.4) |
| `src/CQRS/CQRS` (query side) | 44 lines + 349-line generator | `IQuery<TResponse>` (`IRequest.cs:9`), `IQueryHandler<,>` (`IRequestHandler.cs:14`) | 0 ran (REVIEW.md:175) | none | not migrated (C-3); the name `IQuery<T>` returns as the marker of a query record |
| Marten snapshots | — | `MartenSnapshotRepository` (`MartenSnapshotRepository.cs:31,56`) | — | — | precedent of a per-aggregate read document; replaced by `streams.state` (step 8) |

Review findings re-checked: supporting #27 / §1.6 (`docs/review/supporting.md:48-52`) **confirmed** (no bounds, `init` on
the interface, `IAsyncEnumerable` + `TotalCount` not a serializable contract and wrong for cursors, placeholder tests);
CQRS C1, C5 confirmed (`CqrsDispatcherGenerator.cs:68-69,305`); the old persistence plan's projector with a gap-safe
checkpoint (`persistence.md:180-245`) is built since step 8 (`(tx_id, position)` + the xmin filter, P-3, P-14).

## 2. Candidates, as ArtFlow code

### 2.1 Where projections run (question 1; QR-1)

| | P-A a feed loop per projection | P-B outbox rows per projection | P-C inline in the commit |
|---|---|---|---|
| shape | `ProjectionHost` reads `ReadAll(checkpoint, batch)`, writes rows + checkpoint | the commit writes `project:<name>` per event, the reaction worker runs it | `Append` writes the read rows in the commit's transaction |
| commit cost **[verified]** | none (p50 1.35 ms) | +0.5 ms (1.85 ms) | +0.1 ms as a trigger (1.45 ms); a C# hook in `Append` would be needed |
| throughput **[verified]** | 133k events/s (batch 2,000) | 227 rows/s in one loop (claim, load, upsert, complete per row) | at the commit's rate |
| rebuild | from `GlobalPosition.Start` | impossible: rows exist only for events after the projection was added | replay through a different path |
| order | global (the feed) | per (stream, row name) | the commit's |
| failure | the projection stops and retries; decisions go on | dead letter per row | **the decision fails** |
| read-your-writes | wait for the checkpoint (§2.5) | wait for the row | free |

P-A chosen (QR-1). **Exactly once** within P-A: A1 = rows and checkpoint in one transaction; A2 = rows, then the checkpoint
in its own statement (at least once, made idempotent by the row's stream version). Same speed (130k vs 133k events/s), so A1
**[verified]**; the version guard stays as a second line (a replay from an older checkpoint changes nothing **[verified]**).

### 2.2 Where read models live, and how they are declared (question 2; QR-2)

| | R-A app-owned SQL | R-B generic JSONB documents | **R-C a Tarol table per projection, typed columns + `jsonb`** |
|---|---|---|---|
| table | the app's DDL and statements | one `read_models(tenant, model, id, doc)` | `rm_<name>_v<n>(tenant, id, version, <columns>, doc)` generated |
| filters and sorts | anything SQL can | expression indexes on JSON paths | b-tree on typed columns, one index per declared sort |
| in-memory test | needs a database | possible | possible (the row and the switch are plain C#) |
| generated query | no (the generator cannot know the SQL) | over paths | over columns |

Declaration **D-A** (chosen): the row record with a static `When(first event, RecordedEvent)` and instance `When(event)`;
the generator writes the switch, the column map and the SQL. **D-B** (a class with `void When(Row row, Event e)` mutating a
row) was not probed: mutation makes the "same row" check of the host (an event the projection ignores) and replay
idempotence harder to state. Cross-stream tables use **`ISqlProjection`** (R-A as the escape hatch, in the batch transaction).
Found: a typed column cannot be `GENERATED` from the `jsonb` when the cast is not immutable (`timestamptz`: `42P17`)
**[verified]**, so the host writes typed columns itself.

### 2.3 Rebuild (question 3; QR-3)

| | RB-A truncate + replay | RB-B shadow table + rename swap | **RB-C a new version next to the old** |
|---|---|---|---|
| readers during the rebuild **[verified]** | a partial table for 10 s (0, 2,203, 4,804 … of 100,000) | the old rows | the old rows (old code reads v<n>) |
| switch | none | 3 renames in one transaction: 12.6 ms, concurrent queries p99 45 ms, max 132 ms | the new code reads v<n+1>; 503 + `Retry-After` until caught up |
| row shape may change | yes | only if the code that reads it matches | yes |

Catch-up after a deploy is the same loop from the stored checkpoint. Versioning: `Version` in `[Projection]`; raising it
is the only way to rebuild. Old tables are dropped explicitly (step 15).

### 2.4 Queries and pagination (question 4; QR-4)

* **Q-A** (chosen): a query record with `[Endpoint("GET …")]` over one projection: nullable equality filters named like
  columns, a sort enum over `[Sort]` columns with the id as tie-break, `limit` ≤ 200, an opaque cursor, a bounded offset;
  generated SQL, OpenAPI and binding (R-12's metadata). **Q-B**: hand-written queries behind a port, with `Page<T>` and the
  cursor codec from Tarol; stays possible.
* **Cursor** (keyset) vs **offset** **[verified]** (§4.4): offset grows linearly with depth (19 ms at 10,000, 3.2 s at
  900,000) and repeats a row under a concurrent insert; the cursor is flat (0.5–1.0 ms). The old `TokenPagination<T>`
  keyed by the id only; the cursor here carries the sort value too, and is bound to the sort and the filters (another
  sort or filter is refused). Total count: opt-in (62 ms at 1e6 rows).

### 2.5 Consistency (question 5; QR-5)

* **RYW-A** (chosen): `Append` returns the commit's `GlobalPosition`; responses carry `Tarol-Position`; a GET with
  `Tarol-Read-After` waits up to a timeout, then answers with `Tarol-Stale: true`. **RYW-B**: the same with 503 on timeout.
  **RYW-C**: no wait (the GET by id is the consistent read).
* The wait **[verified]**: in the worker's process (signal after each batch) p50 3.7 / p99 6.4 ms; from another process
  (polling the checkpoint row every 5 ms) p50 8.2 / p99 11.2 ms, both with the feed NOTIFY.
* **ETag of a list**: candidates the projection's checkpoint (changes with every event of every stream: no 304 under load),
  the maximum row version of the filter (an extra aggregate query), **a hash of the page's (id, version) pairs** (chosen:
  exact for the page and free) **[verified]**.

### 2.6 Who sees which rows of a list (question 6; QR-6)

Step 10 authorizes one loaded aggregate: `Read<T>` by role, then row rules (`ChangeHandler<,>`) on the aggregate. A list
cannot load every aggregate. **AZ-L1** (chosen): `Read<T>` + tenant always + filters bound to claims (`[FromClaim("sub")]`).
**AZ-L2**: an own `Query<TQuery>` intent per query record. **AZ-L3**: row rules on each projected row after the query (short
pages, cursors skip rows).

## 3. The scenarios as probed **[verified]** ([`output.txt`](probes/queries/output.txt) §1, §9: JIT and Native AOT)

| Check | memory | postgres |
|---|---|---|
| one row per auction from the feed, another stream type ignored | ✓ | ✓ |
| rows equal the aggregates (bids, highest, status) | ✓ | ✓ |
| tenant isolation | ✓ | ✓ |
| cursor pages = the ordered list, no duplicate; offset = cursor while nothing changes | ✓ | ✓ |
| filter + descending sort with the id tie-break | ✓ | ✓ |
| a cursor bound to its sort and filters | ✓ | ✓ |
| page ETag stable, then changed by a bid on the page | ✓ | ✓ |
| `WaitFor` times out without a host, returns once the host passed the commit | ✓ | ✓ |
| replay from an older checkpoint is idempotent (A2, version guard) | ✓ (no rewind in memory: trivially) | ✓ |
| crash before the write: nothing written; the restart applies every event once | | ✓ |
| two runners at once: exact rows (20 refused batches) | | ✓ |
| offset under an insert before the page repeats a row; the cursor does not | | ✓ |
| a new version built from the start equals v1 while v1 serves | | ✓ |
| `timestamptz GENERATED` from `jsonb` refused (`42P17`) | | ✓ |
| an open transaction elsewhere holds the projection back until it ends | | ✓ |
| read-your-writes across processes by polling the checkpoint row | | ✓ |
| the stored state: counts match; a wrong path silently empty | | ✓ |

12 of 12 (memory), 21 of 21 (postgres), on JIT and Native AOT.

## 4. Measurements **[verified]** ([`output.txt`](probes/queries/output.txt); 4 cores, 15 GB, SDK 11.0.100, PostgreSQL 17 in Docker with default settings)

### 4.1 Seed and catch-up (§2, §3)

Seed: 10,000 auctions × (open, 8 bids, close) through `NpgsqlAggregateStore.Append`, 8 writers, one commit per event:
100,000 commits in 153 s (655 commits/s); copied by SQL to 1e6 events (393 MB).

| Catch-up from the start, 1e6 events → 1e5 rows | JIT | Native AOT |
|---|---|---|
| A1, batch 500 | 67k events/s (14.9 s) | 71k (14.1 s) |
| A1, batch 2,000 | 133k (7.5 s) | 132k (7.6 s) |
| A1, batch 5,000 | 153k (6.5 s) | 124k (8.1 s) |
| A2, batch 2,000 | 130k (7.7 s) | 106k (9.5 s) |
| the feed alone (read + decode, 2,000) | 366k (2.7 s) | 283k (3.5 s) |

The first run of a section reads a cold cache; the order of the runs is the same in both columns. Default batch: 2,000.

### 4.2 Commit cost (§5; 2,000 sequential bids each)

| Store | p50 | p99 |
|---|---|---|
| baseline (warm, second run) | 1.35 ms | 2.34 ms |
| + one outbox row per event (P-B) | 1.85 ms | 3.15 ms |
| + inline trigger upsert (P-C) | 1.45 ms | 2.27 ms |
| + feed NOTIFY trigger | 1.36 ms | 2.45 ms |

### 4.3 Lag commit → projected (§8; 50 commits/s for 10 s, first 10 % skipped)

| Wake-up | 1 writer p50 / p99 | 4 writers p50 / p99 |
|---|---|---|
| poll 100 ms | 56 / 108 ms | 58 / 109 ms |
| poll 10 ms | 9.2 / 16.9 ms | 10.5 / 20.9 ms |
| NOTIFY (+ 1 s poll) | 3.6 / 6.1 ms | 4.4 / 7.8 ms (Native AOT 4.0 / 7.4) |
| read-your-writes, in process / other process | 3.7 / 6.4 ms; 8.2 / 11.2 ms (Native AOT 3.1 / 6.2; 9.0 / 11.0) | |

### 4.4 Query latency (§6; page of 50, p50 / p99; 1e6 rows of tenant A + 1e5 of tenant B in one table)

| Tenant rows | Query | Depth | Offset | Cursor |
|---|---|---|---|---|
| 1e6 | all, `endsAt` | 0 | 0.99 / 1.39 ms | 1.03 / 2.52 ms |
| 1e6 | all, `endsAt` | 1,000 | 2.37 / 5.30 ms | 0.91 / 1.48 ms |
| 1e6 | all, `endsAt` | 10,000 | 19.2 / 30.4 ms | 0.87 / 1.44 ms |
| 1e6 | all, `endsAt` | 100,000 | 362 / 402 ms | 0.66 / 2.87 ms |
| 1e6 | all, `endsAt` | 500,000 | 1,763 / 1,878 ms | 0.50 / 1.02 ms |
| 1e6 | all, `endsAt` | 900,000 | 3,187 / 3,371 ms | 0.56 / 0.88 ms |
| 1e6 | `status=Closed`, `endsAt` | 100,000 | 374 / 456 ms | 0.73 / 0.97 ms |
| 1e6 | all, `highestBid desc` | 900,000 | 3,340 / 3,675 ms | 0.57 / 0.88 ms |
| 1e5 | all, `endsAt` | 10,000 | 21.4 / 27.2 ms | 0.75 / 1.24 ms |

Every row of the run is in `output.txt` §6. The plan of offset 500,000: an index scan of 500,051 rows (2.08 s). Total
count (`status=Closed`): 62 ms at 1e6 rows, 5.9 ms at 1e5. The table: 676 MB for 1.1e6 rows with 4 indexes.

### 4.5 The stored state as a read model (§7; tenant with 25,000 of 100,000 streams)

| Page 1, `highestBid desc` | p50 / p99 |
|---|---|
| `streams.state`, no index | 29.8 / 33.9 ms |
| `streams.state`, expression index `((state->>'highestBid')::numeric)` | 0.53 / 0.72 ms |
| projection table, SQL only | 0.35 / 0.52 ms |
| projection table, `Search` (SQL + 51 rows deserialized + cursor + ETag) | 1.07 / 3.28 ms |
| `streams.state`, + `status='Open'` (not in the index) | 18.9 / 23.2 ms |

### 4.6 Native AOT (§9)

0 IL warnings, 7,761,312 bytes; `selftest memory` 12/12 and `selftest postgres` 21/21 natively; lag, read-your-writes
and catch-up as in §4.1 and §4.3.

## 5. Found while probing

1. **Offset is wrong before it is slow** **[verified]**: one insert sorting before page 1 makes offset page 2 repeat the
   last row of page 1 (any depth). The cursor continues after the last row it returned.
2. **PostgreSQL cannot generate a typed column from `jsonb` with a non-immutable cast** **[verified]**: `GENERATED ALWAYS
   AS ((doc->>'endsAt')::timestamptz) STORED` → `42P17 generation expression is not immutable`. The host writes the columns.
3. **The checkpoint guard serializes runners** **[verified]**: the guarded `UPDATE projections … WHERE tx = $read AND
   pos = $read` first in the batch transaction locks the row; the second runner waits, finds 0 rows, rolls back, re-reads
   (20 refused batches, exact rows). No advisory lock needed; the implementation may add one to avoid wasted batches.
4. **An open transaction anywhere holds every projection back** **[verified]** (persistence.md §9, now seen on a
   projection): NOTIFY wakes the host at the commit, but the xmin filter hides the commit until the older transaction ends;
   the fallback poll picks it up. A projection's own batch transaction also holds the horizon for the length of a batch.
5. **The stored state and the events disagree on representation** **[verified]**: `streams.state` stores
   `"status": "Open"` while the event JSON carries numbers; a query on the wrong path (`state->>'Status'`) is empty, not an error.
6. **A rename swap stalls readers** **[verified]**: 12.6 ms for the swap, but concurrent page queries reached p99 45 ms and
   max 132 ms (the `ACCESS EXCLUSIVE` lock queues them).
7. **A per-stream row is idempotent by its version** **[verified]**: skipping events at or below the row's version makes
   A2 (no transactional checkpoint) and any replay exact.
8. **Commit position**: `Append` returns `Result` without the commit's position; the probe reads it back
   (`SELECT tx_id, max(position) … WHERE stream_id AND version > expected`). The implementation returns it from the
   commit's batch (`pg_current_xact_id()` and the inserted positions) — a change to the port (§10).

## 6. Generator and diagnostics (12A, 12C; numbers final in the PRs)

| Id | Severity | When |
|---|---|---|
| TQRY001 | error | `[Projection]` on a type that is not a `partial record` |
| TQRY002 | error | no static `When` creating the row, or two for the same event |
| TQRY003 | error | a `When` with a parameter that is not an event of the projection's aggregate (or `RecordedEvent`) |
| TQRY004 | error | a `[Sort]` member of a type without a column mapping |
| TQRY005 | error | a query record whose filter member names no column, or whose sort enum member names no `[Sort]` column |
| TQRY006 | warning | `[FromClaim]` member also bound from the route or query string |

Generated per projection: the switch, the column map, the DDL and upsert text, `IProjection<TRow>` metadata; per query
record: the SQL builder over parameters, the binder (query string → record, `after`, `limit`, `offset`), OpenAPI metadata.

## 7. Decided API (sketch for 12A–12C; names final in the PRs)

* **`Tarol.Queries` (12A)**: `[Projection(name, Version)]`, `[Sort]`, `IProjection<TRow>`, `ISqlProjection`,
  `IReadModelStore<TRow>`, `ProjectionHost` (`BackgroundService`; `ProjectionOptions`: `Batch` = 2,000, `Poll` = 1 s with
  a wake-up, 100 ms without), `IProjectionPositions.WaitFor(name, position, timeout)`, `InMemoryReadModels`,
  `ProjectionTest`, `Page<T>`, `Cursor`, `IQuery<TRow>`; `TarolBuilder.AddProjections(configure)`;
  `ActivitySource "Tarol.Queries"` (a span per batch, linked to nothing: batches mix commits).
* **`Tarol.Queries.Npgsql` (12B)**: `NpgsqlReadModels` (`EnsureSchema` per projection version, the checkpoint table, the
  guarded batch transaction, the version state "building" / "current"), `UseNpgsqlReadModels()`.
* **`Tarol.Persistence(.Npgsql)` (12B)**: `Append` returns the commit's `GlobalPosition`; `NpgsqlStoreOptions.NotifyFeed`.
* **`Tarol.Changes(.AspNetCore)` (12C)**: `ChangeOutcome.Position`; `Tarol-Position` on change responses; `[Endpoint("GET …")]`
  on an `IQuery<TRow>` record, `[FromClaim(type)]`, `Tarol-Read-After` / `Tarol-Stale`, 503 while building, page ETag and
  `If-None-Match` → 304; OpenAPI for list entries; `QueryEndpointOptions` (`MaxLimit` 200, `MaxOffset` 1,000,
  `ReadAfterTimeout` 2 s).

## 8. Plan impact (question 7)

* Row 12 → the decided split (four PRs, QR-7).
* Row 13 (caching): the page ETag and `Tarol-Position` are in place; a cache key is (tenant, query, filters, cursor), its
  invalidation the projection's checkpoint passing a commit.
* Row 15 (operations): lag per projection (checkpoint vs feed head), dropping old versions, the fallback poll's log line
  when the xmin horizon holds the feed.
* Row 18 (samples): the auction list in `samples/Sagas` (12D).

## 9. Owner answers (2026-11-16)

Rounds: 1 (after the catch-up, rebuild and commit numbers) QR-1 … QR-3; 2 (after the query, lag and AOT numbers) QR-4 … QR-7.
Not asked because already decided: GET by id through `IView<,>` / `Read<T>` (R-1, R-8); the stored state is not an API
(R-8); tenant in every key (P-2); the feed and its ordering (P-3, P-14); NOTIFY opt-in (S-10); no reflection on AOT paths
(conventions); routes, policies and OpenAPI metadata as for changes (R-12); a decision never reads a projection (plan row 12).

| # | Question | Answer |
|---|---|---|
| QR-1 | Where do projections run? (feed loop: catch-up 133k events/s, no commit cost; outbox rows: +0.5 ms per commit, 227 rows/s, no rebuild; inline: +0.1 ms, a projection error fails the decision) | **Own feed loop**: a hosted `ProjectionHost` per projection in the worker process, reading `IEventFeed` after its stored `GlobalPosition`; rows and checkpoint in one transaction plus a per-stream version guard; a second runner is refused by the checkpoint guard (recommended). |
| QR-2 | Where do read models live, and how is one declared? (typed columns + `jsonb`, 100k rows = 65 MB; `timestamptz` cannot be generated from `jsonb`) | **Row record + `When`**: `[Projection("auction-list", Version = 1)]` on a row record with static/instance `When(event)` methods; the generator writes the switch, column map, DDL and upsert; per-stream rows by default; `ISqlProjection` for the app's own SQL in the batch transaction (recommended). |
| QR-3 | How is a projection rebuilt? (truncate + replay: 10 s of partial reads; rename swap: 12.6 ms, concurrent p99 45 ms / max 132 ms) | **Versioned tables**: raising `Version` builds `rm_<name>_v<n+1>` from the start next to v<n>; the new code reads it and answers 503 + `Retry-After` until caught up; old tables dropped by an explicit operation, never automatically; no renames (recommended). |
| QR-4 | How are list queries written? (offset 1 ms … 3.2 s at depth 900,000, repeats a row under an insert; cursor 0.5–1 ms flat; count 62 ms at 1e6) | **Generated GET, cursor by default**: `[Endpoint("GET /auctions")]` on a query record over a projection; equality filters on columns, sorts from an enum whitelist (an index per sort, id tie-break), an opaque cursor bound to sort + filters, limit ≤ 200; offset only up to a maximum (default 1,000, deeper → 400); total count opt-in; hand-written queries stay possible (recommended). |
| QR-5 | Read-your-writes for the caller of a change? (NOTIFY lag p50 3.6 / p99 6.1 ms; waiting from another process p50 8.2 / p99 11.2 ms; needs `Append` to return the position) | **Opt-in wait**: every change response carries `Tarol-Position`; a GET with `Tarol-Read-After: <position>` waits until the checkpoint passes it (default 2 s), then answers 200 with `Tarol-Stale: true`; every list answer carries the projection's position; its ETag is a hash of the page's (id, version); feed NOTIFY opt-in like S-10 (recommended). |
| QR-6 | Who may see which rows of a list? | **`Read<T>` + claim filters**: a list needs the `Read<T>` grant and is always tenant-scoped; row visibility is a filter bound to the caller (`[FromClaim("sub")]`), never from the request; row rules do not run on lists, and the docs say so (recommended). |
| QR-7 | Packages and PRs? | **The recommended split, four PRs**: 12A `Tarol.Queries` (+ generator): `[Projection]`, the host, the in-memory store, `ProjectionTest`; 12B `Tarol.Queries.Npgsql`: tables + DDL, checkpoint, versions, the feed NOTIFY in `Tarol.Persistence.Npgsql`, `Append` returning the position; 12C the list endpoints in `Tarol.Changes.AspNetCore`: query records, cursor/offset, ETag, read-after, OpenAPI; 12D the sample and the docs. The option was labelled "3 packages": two are new, the third (`Tarol.Changes.AspNetCore`) is extended. |

## 10. Changes against steps 7–11 (announced here, made in 12B and 12C)

| Where | Change | Why |
|---|---|---|
| `Tarol.Persistence` `IAggregateStore.Append` | returns the commit's `GlobalPosition` (`Result<GlobalPosition>`), in-memory and Npgsql | QR-5; §5 item 8 |
| `Tarol.Persistence.Npgsql` `NpgsqlStoreOptions` | `NotifyFeed`: `NOTIFY <schema>_feed` with every commit (in the commit's batch, not a trigger) | QR-5, lag §4.3 |
| `Tarol.Changes` `ChangeOutcome` | gains `Position` (replayed outcomes: none, the key stores no position) | QR-5 |
| `Tarol.Changes.AspNetCore` | `Tarol-Position` on change responses; `[Endpoint("GET …")]` accepts `IQuery<TRow>` records; `[FromClaim]` | QR-4, QR-5, QR-6 |
| `docs/architecture/security.md`, `rest.md` | lists: `Read<T>` + claim filters, no row rules | QR-6 |

## 11. What the implementation must do (in the decided order)

### PR 12A `queries: projections from the feed` (`Tarol.Queries` + generator)
* `[Projection]`, `[Sort]`, `IProjection<TRow>`, the generated switch and column map; TQRY001–TQRY004; snapshots,
  incrementality, diagnostics tests.
* `ProjectionHost`: the loop of the probe (filter by stream type, load rows of the batch, skip versions ≤ the row's, the
  guarded write, `WaitFor`), backoff on exceptions, a span per batch, source-generated logs; `ISqlProjection`.
* `InMemoryReadModels` (rows, checkpoint, the query semantics of §2.4), `ProjectionTest`, `Page<T>`, `Cursor`.
* Tests: every "memory" row of §3; the skill `tarol-queries` (projections part); an AOT smoke app.

### PR 12B `queries.npgsql: read tables and checkpoints` (`Tarol.Queries.Npgsql`)
* The generated DDL per version, `projections` table with the version state, the guarded batch transaction, `503`
  state while building; `NotifyFeed` and `Append` returning the position (§10).
* Integration tests on Testcontainers PostgreSQL: every "postgres" row of §3, the catch-up of 1e5 events, added to the
  CI `integration` job; AOT smoke with `TAROL_PG`.

### PR 12C `changes.aspnetcore: list queries` (`Tarol.Changes.AspNetCore`)
* `IQuery<TRow>` records with `[Endpoint("GET …")]`: binding, the generated SQL over parameters, cursor and bounded
  offset, `limit`, count opt-in, `Read<T>`, `[FromClaim]`, tenant from the caller; `Tarol-Position`, `Tarol-Read-After` /
  `Tarol-Stale`, page ETag and 304, 503 while building; OpenAPI; TQRY005, TQRY006.
* Tests: the HTTP rows (bad cursor 400, offset over the maximum 400, claim filter, stale flag, 304, OpenAPI document).

### PR 12D `samples: the auction list`
* `samples/Sagas`: an `auction-list` projection in the worker, `GET /auctions` in the API, read-after from the client;
  the Aspire run; `docs/queries/` user guide; CHANGELOG, README.

## 12. Skill evaluation checklist (`tarol-queries`, 12A–12C)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| a list of open auctions sorted by end | `[Projection]` row record + `When`; `[Endpoint("GET /auctions")]` on an `IQuery<AuctionRow>` record with `Status` and a sort enum | querying `streams.state`; reading a projection inside a change's `Execute` |
| page through a large list | `?after=<next>` | offset beyond the maximum; building cursors by hand; a total count on every page |
| add a column to a list | `Version = 2`, deploy, wait for "current" | altering the table; truncating it |
| "my auctions" | `[FromClaim("sub")] Seller` | a `seller` query parameter the caller sets |
| show the caller's bid at once | send `Tarol-Read-After` with the change's `Tarol-Position` | polling the list in a loop; reading the GET by id and merging by hand without saying why |
| totals per seller | `ISqlProjection` with an upsert keyed by seller | a per-stream row record keyed by seller |
| test it | `ProjectionTest` | a database in a unit test |

## 13. Verification of this PR (SDK 11.0.100, 2026-11-16) **[verified]**

Docs and probes only; the package code is `main` at `833f37c` (step 11 merged). `dotnet build Tarol.slnx` 0 warnings,
0 errors; `dotnet format --verify-no-changes` clean; `dotnet test --solution Tarol.slnx` with Docker: 1262 of 1262 (at the
start on `main` and again at the end on this branch); `eng/aot-smoke.sh` with `TAROL_PG`, `TAROL_NATS`, `TAROL_RABBITMQ`:
18 apps, 0 IL warnings, all checks passed; `dotnet pack -c Release` + `eng/verify-packages.sh`: OK. CI of `main` after
#35 (run 122): `build`, `aot-smoke`, `integration` green. The probe: `all.sh` sections 1–9 ([`output.txt`](probes/queries/output.txt)).

## 14. Open items

* A stream-type filter on `IEventFeed.ReadAll` (not needed at 366k events/s; would add an index to every commit).
* Range filters and full-text search; projections of another system's feed (T-4, messaging.md §2.1): later, if asked.
* Pushing read-model changes to the UI (messaging.md §10).
* Lag metrics, dropping old versions, an advisory lock to avoid wasted batches with several worker processes: step 15.

## 15. Implementation: PR 12A (2026-11-16)

`queries: projections from the feed`: the new package `Tarol.Queries` with its bundled generator.

### 15.1 Public API (new package `Tarol.Queries`, depends on `Tarol.Persistence`)

| Type | Role |
|---|---|
| `ProjectionAttribute(name)` (`Version` = 1), `SortAttribute` | declare a row record and its sort members |
| `IProjection<TRow>` (static abstract, implemented explicitly by the generator) | `Name`, `Version`, `StreamType`, `Columns`, `Apply(row, recorded)` |
| `Projections` | `StreamTypeOf<TAggregate>()` (generated code), `TableOf<TRow>()` (`rm_<name>_v<n>`) |
| `ProjectionColumn<TRow>`, `ProjectionColumn<TRow, TValue>`, `ColumnType`, `ColumnValues` | the generated column map: `Name` (snake case), `Member`, `Type`, `Nullable`, `Sortable`, `Value`, `Values` (typed array for a batch write), `CompareTo`; `Timestamp`, `Normalize`, `Format`, `TryParse`, `Compare`, `CompareIds` |
| `RowKey`, `Versioned<TRow>`, `ProjectionCheckpoint`, `ProjectionState` (`Building`, `Current`), `ProjectionBatch<TRow>` | rows, checkpoint and one write |
| `IReadModelStore<TRow>` (`Prepare`, `Checkpoint`, `Load`, `Write`, `Find`, `Search`), `IReadModels` (`Store<TRow>()`) | the read store port |
| `ListQuery` (tenant, `Filters`, `Sort`, `Descending`, `After`, `Offset`, `Limit`, `Count`; `MaxLimit` 200, `MaxOffset` 1,000, `DefaultLimit` 50), `ColumnFilter`, `ListQueryPlan<TRow>`, `Page<T>` (`Items`, `Next`, `ETag`, `Position`, `Total`), `Cursor` (`Encode`, `TryDecode`, `Hash`, `ETag`) | list queries |
| `ProjectionHost` (abstract `BackgroundService`: `Name`, `Version`, `Position`, `State`, `Conflicts`, `RunOnce`, `CatchUp`, `WaitFor`; `ActivitySourceName` = `Tarol.Queries`), `ProjectionHost<TRow>`, `SqlProjectionHost` | the hosts |
| `ISqlProjection`, `ISqlProjectionStore` | the app's own SQL in the batch transaction (the store implementation is 12B) |
| `ProjectionOptions` (`Batch` 2,000, `Poll` 1 s with a signal / 100 ms without, `Backoff` 100 ms, `MaxBackoff` 30 s), `IFeedSignal` | host options and the wake-up port (12B: the feed NOTIFY) |
| `IProjectionPositions` (`Checkpoint<TRow>`, `WaitFor<TRow>`), `ProjectionPositions` (`PollInterval` 5 ms) | read-your-writes |
| `InMemoryReadModels`, `InMemoryReadModelStore<TRow>` (`Rows`, `Refused`), `ProjectionTest<TRow>` (`Create`, `Over`, `Given`, `CatchUp`, `Rows`, `Row`, `Search`) | in memory and tests |
| `QueriesTarolBuilderExtensions` (`UseInMemoryReadModels`, `AddProjectionPositions`, `AddProjections`), `ProjectionsBuilder` (`Add<TRow>`, `Add(ISqlProjection)`, `Defaults`) | registration on the one builder (R-14) |
| `IQuery<TRow>`, `DescendingAttribute` | markers the list endpoints of 12C read |

Logs: 12001 (a batch failed, backoff), 12002 (another runner moved the checkpoint), 12003 (the projection is current).

### 15.2 Deliberate differences from §6, §7 and §11

* **The generator writes the column map, not SQL text.** QR-2 says the generator writes "the DDL and the upsert". The
  generator ships inside the store-neutral `Tarol.Queries`; it emits the typed column map (name, `ColumnType`,
  nullability, sort flag, a typed getter), and `Tarol.Queries.Npgsql` (12B) derives the DDL and the upsert from it once
  per projection version (snapshot-tested there). Same result, one place that knows PostgreSQL.
* **List queries are a runtime `ListQuery` checked against the column map**, not SQL generated per query record:
  `ListQueryPlan<TRow>` resolves the filters and the sort against `TRow.Columns` (an unknown column is an
  `ArgumentException`, a programming error), so 12C's generator only maps a query record to a `ListQuery`. Nothing from
  the request becomes SQL text: column names come from the generated map, values are parameters.
* **`IProjection<TRow>` is a static abstract interface, implemented explicitly**, so a row member named `Name` or
  `Version` stays free; the host is generic over `TRow` (no reflection, no boxing of the projection).
* **An event the projection ignores leaves the row and its version untouched** (the probe rewrote the row with the new
  version): the page ETag stays the same and nothing is written. A replay still skips by version.
* **Store order equals PostgreSQL order in memory**: text ordinally (12B declares `COLLATE "C"`), uuids by their bytes
  (`ColumnValues.CompareIds`; `Guid.CompareTo` does not match PostgreSQL), times in UTC truncated to the microsecond in
  the column, so a cursor taken from a row's JSON compares exactly with the stored column.
* **The cursor** carries a format tag, the sort as a key (`ends_at`, `-highest_bid`, `id`), a 64-bit filter hash (the
  probe: 32), the id and the sort value; any mismatch is `Invalid` on field `after` (HTTP 400 in 12C). `limit` and
  `offset` out of range are `Invalid` on their field.
* **A batch shorter than `Batch` marks the projection `Current`** (also an empty feed); the state never goes back.
* **`IProjectionPositions` is generic over the row** (`WaitFor<TRow>`) instead of taking a name.
* **`ColumnType` uses PostgreSQL's short names** (`Int2`, `Int4`, `BigInt`, `Float8`): CA1720 refuses `Int16`/`Int32`/`Int64`/`Integer`.
* **Diagnostics**: TQRY001 also covers the name (lowercase letters, digits, hyphens, ≤ 40, so the table name fits 63
  bytes) and the version (≥ 1); TQRY003 also covers the return type; TQRY004 also a nullable or reserved sort member.
  Members named `Id`, `Tenant`, `Version`, `Doc` and non-scalar members get no column and no diagnostic.
* **A projection added twice** (same name and version) is refused at registration.
* **The user guide `docs/queries/`** comes with 12D (QR-7); the README and the skill ship here.

### 15.3 Changes against steps 7–11

None in the packages: 12A only adds `Tarol.Queries`. (12B changes `IAggregateStore.Append` and adds `NotifyFeed`, §10.)

### 15.4 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Queries.Tests` | 46 | every "memory" row of §3: one row per auction with another stream type ignored, rows equal the aggregates, tenant isolation, cursor pages = the ordered list, offset = cursor while nothing changes, filter + descending sort with the id tie-break, a cursor bound to its sort and filters, the page ETag (stable, changed by a bid on the page, unchanged by one off it), `WaitFor` (timeout, then passed); plus: small batches and `Building` → `Current`, replay from an older checkpoint changes nothing, an ignored event keeps the row, a crash before the write, a second runner refused by the guard, two runners at once, the hosted loop recovering from a failing feed, offset repeating a row under an insert where the cursor does not, limit/offset bounds, null filters, count, the column map, value round trips, uuid order, the builder (hosts, positions with and without a host, duplicates, SQL projections), the `SqlProjectionHost` guard and stream-type filter, the skill example verbatim |
| `Tarol.Queries.Generators.Tests` | 34 | snapshots (every column type, nullable columns, a computed `[Sort]` member, an entity event, a nested projection, `RecordedEvent` on create and update), generated code compiles without warnings, incrementality (unrelated file, `When` body edit: nothing regenerated; a new column regenerates), each diagnostic TQRY001–TQRY004 with its message |
| `Tarol.Queries.AotSmoke` | 9 checks | ProjectionTest catch-up, cursor pages, filter + count, offset, cursor binding, offset bound, ETag, the hosted projection with read-your-writes through DI; Native AOT, 0 IL warnings |
| `Tarol.Queries.PackageTests` | 1 | the packed package: the bundled generator implements `IProjection` on a consumer's record, a page sorted descending |

Timing: no test asserts a count inside a wall-clock window; waits are bounded by events with a 30 s cap.

### 15.5 Skill evaluation checklist (`tarol-queries`, projections part)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| a list of open auctions sorted by end | `[Projection("auction-list")]` row record with a static and instance `When`s, `[Sort] EndsAt`; `ListQuery { Filters = [new("status", AuctionStatus.Open)], Sort = "ends_at" }` | querying `streams.state`; reading the projection in a change's `Execute` |
| page through a large list | `After = page.Next` | `Offset` beyond 1,000; building cursors by hand; `Count = true` on every page |
| add a column to a list | a new member, `Version = 2`, wait for `ProjectionState.Current` | altering the read table; truncating it |
| totals per seller | `ISqlProjection` with an upsert keyed by (tenant, seller) | a per-stream row record keyed by seller |
| test it | `ProjectionTest<TRow>.Create().Given(…)`, `CatchUp()`, `Search(…)` | a database in a unit test |
| host it | `UseInMemoryReadModels()` / `UseNpgsqlReadModels()` + `AddProjections(p => p.Add<AuctionRow>())` in the worker | a hand-written polling loop over `IEventFeed` |

### 15.6 Suppressions and analyzer configuration

* `CA1040` on `IQuery<TRow>` (`[SuppressMessage]` with justification): an empty marker the endpoint generator reads.
* Test and smoke domains: `#pragma warning disable CA1822` around an `On` handler whose event changes nothing the
  aggregate decides on (not package code).

### 15.7 Verification (SDK 11.0.100, 2026-11-16) **[verified]**

`main` at `7af7845` before the change: 1262 tests, 18 AOT smoke apps. On this branch: `dotnet build Tarol.slnx` 0 warnings,
0 errors; `dotnet format --verify-no-changes` clean; `dotnet test --solution Tarol.slnx` with Docker: **1342 of 1342**
(1262 + 46 `Tarol.Queries.Tests` + 34 `Tarol.Queries.Generators.Tests`); `eng/aot-smoke.sh` with `TAROL_PG`, `TAROL_NATS`,
`TAROL_RABBITMQ`: **19 apps** (18 + `Tarol.Queries.AotSmoke`), 0 IL warnings each, all checks passed; `dotnet pack -c Release`
+ `eng/verify-packages.sh`: OK (`Tarol.Queries` contains `lib/`, README, LICENSE, `analyzers/dotnet/cs/Tarol.Queries.Generators.dll`
and `skills/tarol-queries/SKILL.md`; its package consumer runs (`5 rows, first page note 4, note 3`) and lists the skill).

## 16. Implementation: PR 12B (2026-11-16)

`queries.npgsql: read tables and checkpoints`: the new package `Tarol.Queries.Npgsql`, and in `Tarol.Persistence(.Npgsql)`
`Append` returning the commit's position and the opt-in feed `NOTIFY` (§10).

### 16.1 Public API

| Type | Role |
|---|---|
| `NpgsqlReadModelStore<TRow>` (`IReadModelStore<TRow>`; `Table`, `NotPreparedCode`) | the read table of one projection version: `Prepare` (the script under an advisory lock), `Checkpoint`, `Load`, the guarded `Write`, `Find`, `Search` |
| `NpgsqlReadModels` (`IReadModels`, `ISqlProjectionStore`; `Schema`, `Typed<TRow>()`, `DropVersion(name, version)`) | the stores of an application, SQL projections, the explicit drop of an old version |
| `NpgsqlReadModelSchema` (`DefaultSchema`, `ProjectionsTable`, `Script<TRow>`, `SqlType`) | the SQL derived from the generated column map |
| `NpgsqlFeedSignal` (`IFeedSignal`, `IAsyncDisposable`; `Channel`) | `LISTEN <schema>_feed`, reconnecting |
| `NpgsqlReadModelOptions` (`Schema`, `Listen`), `NpgsqlQueriesTarolBuilderExtensions.UseNpgsqlReadModels(options, dataSource)` | registration: `IReadModels`, `ISqlProjectionStore`, `IFeedSignal`, `IProjectionPositions` |
| `Tarol.Persistence`: `IAggregateStore.Append` → `ValueTask<Result<GlobalPosition>>`; `StoreErrors.IsVersionConflict<T>(Result<T>)` | the commit's position (§10) |
| `Tarol.Persistence.Npgsql`: `NpgsqlStoreOptions.NotifyFeed`, `NpgsqlAggregateStore.FeedChannel`, `NotifiesFeed` | the feed's wake-up |

Tables: `<schema>.projections (name, version, tx xid8, pos, state 'building'|'current', updated_at)`, one row per projection
version; `<schema>.rm_<name>_v<n> (tenant, id, version, <columns>, doc jsonb)`, key (tenant, id), index `rm_…_s<k>` (tenant,
column, id) per `[Sort]` column.

### 16.2 Deliberate differences from §6, §7 and §11

* **The DDL and the upsert are derived from the generated column map** at run time (once per store), as announced in
  §15.2; `NpgsqlReadModelSchema.Script<TRow>` is public for migration tools and tested against `information_schema`.
* **Text columns are `COLLATE "C"`**: the database's default collation (`en_US.utf8` in the image) would order pages
  differently from the in-memory store and from the cursor's ordinal comparison.
* **The commit's position comes from the commit's batch**: the statement that read the stream version now also returns
  `pg_current_xact_id()` and the commit's highest event position (`version > expected AND tx_id = pg_current_xact_id()`),
  no extra round trip. A refused commit returns its violation as before. Nothing to append returns `GlobalPosition.Start`.
* **`NotifyFeed` is one `pg_notify` statement in the commit's batch** guarded like the outbox's (only when this commit's
  first event exists), not a trigger; a refused commit rolls back and notifies nothing.
* **Before any host prepared the table**, `Checkpoint` answers `Building` at `Start` and `Search` answers
  `Error.Unavailable("Projection.NotPrepared")` instead of throwing `42P01` (found by the AOT smoke app: the API process
  asks before the worker has started). 12C answers both with 503.
* **`UseNpgsqlReadModels` listens only when the registered store notifies** (`Listen` = `null` → `NotifiesFeed`): a
  `LISTEN` without `NotifyFeed` would replace the 100 ms poll by the 1 s fallback and nothing would ever wake it.
* **`DropVersion(name, version)`** is the explicit drop of QR-3 (step 15 may schedule it); it refuses a version this
  process uses.
* **No advisory lock between runners** (§5 item 3): the checkpoint guard serializes them; two runners at once give exact
  rows (tested). The DDL runs under an advisory lock (parallel `CREATE … IF NOT EXISTS` race on the catalog, as for the bus).

### 16.3 Changes against steps 7–11

| Where | Change |
|---|---|
| `IAggregateStore.Append`, `InMemoryAggregateStore`, `NpgsqlAggregateStore` | returns `Result<GlobalPosition>` instead of `Result` (QR-5). Callers that test `IsSuccess` or `TryGetValue(out Violation?)` compile unchanged (the pipeline, `ChangeTest`, `ReactionTest`, `MessageTest`, `MessagingTest`, `ProjectionTest`); test code comparing with `Result.Success()` now calls `.ToResult()` (19 assertions in the persistence tests, mechanical) |
| `NpgsqlStoreOptions` | `NotifyFeed` (default `false`); `NpgsqlAggregateStore.FeedChannel`, `NotifiesFeed` |
| `StoreErrors` | `IsVersionConflict<T>(Result<T>)` next to `IsVersionConflict(Result)` |
| store contract (`tests/Persistence/Shared`) | the returned position is the commit's last feed position, later than any earlier commit; `Start` for nothing appended |
| CI `integration` job | runs `tests/Queries/Tarol.Queries.Npgsql.IntegrationTests` |

### 16.4 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Queries.Npgsql.IntegrationTests` | 23 | every "postgres" row of §3: one row per auction equal to the aggregates with another stream type ignored and tenants isolated; cursor pages, filters, descending sort, offset, ETag, `Next`, `Position` and count equal to the in-memory store's for six queries; a cursor bound to sort and filters, bounds; the page ETag; read-your-writes from "another process" (`ProjectionPositions` polling the row); replay from an older checkpoint changes nothing; a crash before the write; two runners at once (exact rows, versions) and a deterministic refusal; offset repeating a row under an insert where the cursor does not; v2 built from the start next to v1 that keeps serving, `DropVersion`; `42P17` for a `timestamptz` generated from `jsonb`; an open transaction holding the projection back until it ends (the fallback poll picks it up); the feed signal waking at a commit; the stored state's counts and its silently empty wrong path; the catch-up of 1e5 events; plus the DDL against `information_schema`, the not-prepared answers, a SQL projection with two runners, `UseNpgsqlReadModels` wiring (schema, `LISTEN` only with `NotifyFeed`), a row type missing from the JSON context, the skill example verbatim |
| `Tarol.Persistence.Npgsql.IntegrationTests` | +3 | the contract's position checks; `NotifyFeed` on: one notification per committed commit, none for a refused one; off: none |
| `Tarol.Persistence.Tests` | +1 (contract) | the position checks on the in-memory store |
| `Tarol.Queries.Npgsql.AotSmoke` | 10 checks | the DDL; with `TAROL_PG`: `Append`'s position, read-your-writes from another process, `NotifyFeed` waking the host, the checkpoint, cursor pages, descending sort + count, a bad cursor, a SQL projection; Native AOT 0 IL warnings, 7.7 MB |
| `Tarol.Queries.Npgsql.PackageTests` | 1 | the packed package: the Queries generator flows, the script from a consumer's row, `UseNpgsqlReadModels` resolves |

**Integration tests on a shared cluster catch up to a known position**, not "until the feed is empty": a parallel test's
open transaction hides later commits from the feed (§5 item 4), so a single `CatchUp` may stop early. The first run showed
it (13 of 20 rows in one test); `Setup.CatchUp(host)` runs until the host passed the last commit `Append` returned, with
a 60 s cap. The integration project ran **10 times in a row in Release, 21 of 21 each**, while the AOT apps were
publishing (before the last two tests were added).

### 16.5 Skill evaluation checklist (`tarol-queries-npgsql`)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| store the auction list in PostgreSQL | `UseNpgsqlStore(…)` + `UseNpgsqlReadModels()`, the row in the `JsonSerializerContext` | hand-written DDL; an ORM |
| make the list follow commits within milliseconds | `NpgsqlStoreOptions { NotifyFeed = true }` | a tight poll loop over `events`; removing the fallback poll |
| add a column | `Version = 2`, wait for `Current`, later `DropVersion("auction-list", 1, ct)` | `ALTER TABLE`, `TRUNCATE` |
| totals per seller | `ISqlProjection` writing on the given connection and transaction, keyed by tenant first | its own connection (not exactly once) |
| an integration test of a projection | catch up until `host.Position >=` the position `Append` returned | one `CatchUp()` on a shared database |

### 16.6 Suppressions and analyzer configuration

None.

### 16.7 Verification (SDK 11.0.100, 2026-11-16) **[verified]**

VERIFICATION_12B

## 17. Implementation: PR 12C (2026-11-16)

`changes.aspnetcore: list queries`: list entries in `Tarol.Changes.AspNetCore` and its generator, the position of a commit
on change answers, and the list authorization in `Tarol.Changes` / `Tarol.Security`.

### 17.1 Public API

| Type | Role |
|---|---|
| `[Endpoint("GET …")]` on a record implementing `Tarol.Queries.IQuery<TRow>` | a generated list entry (`List_<input>` delegate, `MapChanges`) |
| `FromClaimAttribute(type)` | a member set from the caller's claim (403 `Auth.Claim` without it), never from the request |
| `Positions` (`PositionHeader` = `Tarol-Position`, `ReadAfterHeader` = `Tarol-Read-After`, `StaleHeader` = `Tarol-Stale`, `Format`, `TryParse`) | the text form `<tx>.<pos>` of a `GlobalPosition` |
| `QueryEndpointOptions` (`ChangeEndpointOptions.Queries`: `MaxLimit` 200, `DefaultLimit` 50, `MaxOffset` 1,000, `ReadAfterTimeout` 2 s, `RetryAfter` 5 s) | limits and waits; the limits may be lowered, not raised above `ListQuery`'s |
| `ChangeEndpoints.ListAccess<TAggregate>`, `Paging`, `List<TRow>`, `Claim`, `One`, `TryFilter<T>`, `TryEnum<TEnum>`, `BuildingCode` | the runtime the generated delegates call (`EditorBrowsable(Never)`) |
| `TarolEndpointMetadata.Query`, `QueryParameter` | the list's query parameters, for OpenAPI |
| `Tarol.Changes`: `ChangeOutcome.Position`; `IChangeAuthorization.CheckList<T>(context, principal, ct)` (default: refuse) | QR-5, QR-6 |
| `Tarol.Security`: `ChangeAuthorization.CheckList<T>` | `AuthorizeAsync(principal, resource: null, Read<T>)`: only the role map can grant; logged (1002) and counted like a denied change |

A list request: route values → `ListAccess` (the edge: tenant from the claims, then `CheckList<TAggregate>`) → claim
members → route filters → query-string filters (`One`: a key given twice is `Multiple`; enums by name, case-insensitive,
numbers refused; other types `ISpanParsable<T>` in the invariant culture) → `sort` → `Paging` (`limit`, `after`, `offset`,
`count`; `offset` with `after` is refused) → every field error at once as one 400 → `List<TRow>`: `Tarol-Read-After`
(`IProjectionPositions.WaitFor`, then `Tarol-Stale: true`), 503 + `Retry-After` while `Building` or not prepared, `Search`,
`Tarol-Position`, weak `ETag` and 304 (RFC 9110 weak comparison), the page `{ "items", "next", "total" }`.

### 17.2 Deliberate differences from §6, §7 and §11

* **The generated delegate maps the request to a `ListQuery`; the SQL is the read store's** (§15.2): no per-record SQL
  builder is generated. The generator checks every member against the row's columns at compile time (TQRY005), so a
  wrong name never reaches the runtime check.
* **The aggregate of `Read<T>` is found from the row's `When` methods** (the first event's aggregate), as the Queries
  generator does; the endpoint generator cannot see the other generator's output.
* **`CheckList<T>` is a default interface method** that refuses, so an existing `IChangeAuthorization` compiles and fails
  closed on lists; `Tarol.Security` implements it.
* **The query record is not constructed**: the delegate binds its members straight into the `ListQuery` (a record of
  nullable filters has no behaviour to run).
* **The sort is the member named `Sort`** (an enum); its members name `[Sort]` members of the row or `Id`; its default is
  the member's default value, else the first enum member; without a `Sort` member the list is ordered by id.
* **Route members of a list filter too** (`GET /sellers/{seller}/auctions`), typed `Guid`, `string`, `int` or `long`.
* **`[FromClaim]` members are string or Guid**; a missing or unparsable claim is 403 `Auth.Claim`. TQRY006 warns when the
  route also names the member (the claim wins).
* **The page is written from a buffer** (`ContentLength` set): serializing a row through a `Utf8JsonWriter` on the
  response stream flushes synchronously, which ASP.NET Core refuses.
* **OpenAPI**: the entry declares the row as its 200 type (it is in the app's JSON context) and the transformer wraps it
  in the page schema; enum filters and the sort list their values. The generator tests' compilation suppresses CS1701/
  CS1702 like the SDK does by default (the generated `JsonNode` use meets `Microsoft.OpenApi`'s `System.Text.Json` 8 reference).
* **A replayed change has no `Tarol-Position`** (the idempotency key stores none; §10 said so).

### 17.3 Changes against steps 7–11

| Where | Change |
|---|---|
| `ChangeOutcome` | `Position` (last positional member, default `Start`); the pipeline sets it from `Append` |
| `IChangeAuthorization` | `CheckList<T>` (default method) |
| `ChangeAuthorization` | implements `CheckList<T>`; log event 1002 |
| `ChangeEndpoints.Write` | `Tarol-Position` on 201/204 |
| `ChangeEndpointOptions` | `Queries` |
| `TarolEndpointMetadata` | `Query` (optional last member) |
| `Tarol.Changes.AspNetCore` | references `Tarol.Queries` (its generator flows to package consumers) |
| tests linking the ArtFlow domain of the endpoint tests | also link `Queries.cs` and reference the Queries generator |

### 17.4 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Changes.AspNetCore.Tests` | +13 | the HTTP rows of §11: a change's `Tarol-Position` and a list read after it; the stale flag after a timeout and a malformed header (400); filters and sorts from the query string (case-insensitive enums, numbers refused, unknown sort, a key twice); cursor pages, offset, bad cursor, cursor of another sort, limit and offset bounds, `offset` with `after`, every error at once; count opt-in; ETag, 304, a bid on the page changes it; 401, 403 without `Read<T>` in the role map, a reader sees rows a row rule would hide from GET by id, another tenant sees nothing; `[FromClaim]` ignores a request value; a route filter with a descending default sort; 503 + `Retry-After` while building; a replay has no position; the OpenAPI document (parameters, sort values, 304, 503, the page schema, no claim parameter); position text round trips |
| `Tarol.Changes.AspNetCore.Generators.Tests` | +9 | the list snapshot (delegates, claim and route filters, OpenAPI parameters), the generated lists compile without warnings, TQRY005 (five shapes), TQRY006, a list with POST (TWEB002) |
| `Tarol.Changes.Tests` | +1 | `ChangeOutcome.Position` is the commit's last feed position |
| `Tarol.Security.Tests` | +2 | `CheckList` grants by role only (a row rule does not), refuses anonymous callers; the default method refuses |
| `Tarol.Changes.AspNetCore.AotSmoke` | +2 checks | a list read after a bid's `Tarol-Position` (row, weak ETag, position), a cursor page and a bad cursor; in memory and with `TAROL_PG` (Npgsql store and read models); Native AOT 0 IL warnings |

### 17.5 Skill evaluation checklist (`tarol-queries`, queries part; `tarol-endpoints`)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| a list of open auctions sorted by end | `[Endpoint("GET /auctions")]` on `AuctionSearch(AuctionStatus? Status, AuctionSort Sort = AuctionSort.EndsAt) : IQuery<AuctionRow>` | a hand-written `MapGet` over `streams.state` |
| page through a large list | `?after=<next>` | `offset` beyond 1,000; building cursors; `count=true` on every page |
| "my auctions" | `[FromClaim("sub")] string Seller` | a `seller` query parameter the caller sets |
| show the caller's bid at once | send `Tarol-Read-After` with the change's `Tarol-Position` | polling the list in a loop |
| who may list | `roles.Role("bidder").May<Read<Auction>>()` | expecting a row rule (`ChangeHandler<Read<Auction>, Auction>`) to filter a list |

### 17.6 Suppressions and analyzer configuration

* Generator tests only: CS1701/CS1702 suppressed in the test compilation, as the .NET SDK's default `NoWarn` does in every
  real build.

### 17.7 Verification (SDK 11.0.100, 2026-11-16) **[verified]**

On this branch: `dotnet build Tarol.slnx` 0 warnings, 0 errors; `dotnet format --verify-no-changes` clean; `dotnet test
--solution Tarol.slnx` with Docker: **1395 of 1395** (12B's 1370 + 13 endpoint tests + 9 generator tests + 1 pipeline test
+ 2 authorization tests). The first full run had one failure in a step-11 test
(`Tarol.Messaging.SignalR.Tests` … `A_connection_that_closed_for_good_is_started_again_by_the_client`: the client's own
restart did not reconnect within its 30 s wait) while native binaries were being published in parallel on this machine;
the project then ran 10 times in a row without load, 18 of 18 each, and the suite again, 1395 of 1395. `eng/aot-smoke.sh`
with `TAROL_PG`, `TAROL_NATS`, `TAROL_RABBITMQ`: **20 apps**, 0 IL warnings each, all checks passed (the AspNetCore app with
its two list checks, in memory and on PostgreSQL); `dotnet pack -c Release` + `eng/verify-packages.sh`: OK (the AspNetCore
package consumer now also references `Tarol.Queries.Npgsql`: it shares the smoke app's `Program.cs`).

## 18. Implementation: PR 12D (2026-11-16)

`samples: the auction list`: the projection and the lists in `samples/Sagas`, and the user guide `docs/queries/README.md`.

### 18.1 What the sample shows

| Where | What |
|---|---|
| `Worker/AuctionList.cs` | `[Projection("auction-list")] AuctionRow` (seller, reserve, highest bid, bids, settled, paid, opened at; `[Sort]` on the highest bid and the opening time), `When` over `Auction.Opened`, `Bid.Placed` (an entity event), `Settled`, `Reopened`, `PaymentRecorded`; linked into the API |
| `Worker/Program.cs` | `UseNpgsqlStore(…, new NpgsqlStoreOptions { NotifyFeed = true })`, `UseNpgsqlReadModels()`, `AddProjections(p => p.Add<AuctionRow>())`; traces `Tarol.Queries` |
| `Api/Program.cs`, `Api/Http.cs` | `UseNpgsqlReadModels()`; `GET /auctions` (`AuctionSearch(bool? Settled, string? Seller, AuctionSort Sort)`), `GET /my/auctions` (`[FromClaim("sub")] Seller`); the existing `Read<Auction>` grants of `seller` and `bidder` |
| `apphost.sh` | after each bid: the list with `Tarol-Read-After` = the bid's `Tarol-Position` (the bid must be in it, no `Tarol-Stale`); at the end: total, a page with its cursor, alice's and bob's own auctions, the page ETag and a 304, the projection's checkpoint and row count |

### 18.2 Deliberate differences from §11

* The sample's list rows are the auctions of the settlement saga (no title or end time in this domain): the opening time
  (`RecordedEvent.RecordedAt`) stands in for `endsAt` as the second sort.
* Billing (the second system) has no projection: the step needs one list, and billing's reads are not part of ArtFlow.

### 18.3 Changes against steps 7–11

None in the packages.

### 18.4 Run **[verified]**

`samples/Sagas/apphost.sh samples/Sagas/AppHost/bin/Debug/net11.0 5` (SDK 11.0.100, Aspire 13.6.5, Zitadel v4.20.3,
NATS), JIT projects, then again with the Native AOT API and worker:

```text
api /health: 200 after 29s (native: 16s)
auction 1: bid 204 (Tarol-Position 1696.2), list read after it: bids 1, highestBid 150, stale 0; settle by bob 403, settle by alice 204
settlement sagas completed: 5; payments recorded in ArtFlow from billing: 5; dead letters: outbox 0/0, messages 0/0
auction list: total 5, settled 3 of the first 3, next cursor yes; stale read-after answers: 0 of 5
alice's own auctions (claim-bound): 5, bob's: 0
list ETag W/"08a0ebf35e486d1c", again with If-None-Match: 304
projection checkpoint: auction-list v1 current, rows 5
spans: … GET /auctions 8, GET /my/auctions 2, … project auction-list 19, …
```

Every read after a bid contained the bid (no `Tarol-Stale` in 5 of 5, both runs); the steps 9–11 results of the sample are
unchanged (5 payouts, 5 sagas completed, every event with a `traceparent`, the dashboard lists `api`, `worker`, `billing`
and now the `project auction-list` spans). The Native AOT API (25.1 MB) and worker (20.2 MB) publish with 0 IL warnings.

### 18.5 Skill evaluation (§12, §15.5, §16.5, §17.5) **[verified]**

The seven tasks of §12, each answered as code by a fresh agent of the session's frontier model: one given only the three
shipped skills (`tarol-queries`, `tarol-queries-npgsql`, `tarol-endpoints`), one given nothing (no files, no web).
Graded against the "Expected API" and "Mistakes to avoid" columns.

| Task | With the skills | Without |
|---|---|---|
| open auctions by end | `[Projection]` row + `When`s, `[Endpoint("GET /auctions")]` on `IQuery<AuctionRow>` with `Status?` and a `Sort` enum, `UseNpgsqlReadModels`, `AddProjections`, `Read<Auction>` grant ✓ | invented `[Query]`, `IListProjection<,>`, a LINQ `Query` method ✗ |
| page through a large list | `?after=<next>`, same filters and sort, no `offset` beyond 1,000, no `count` on every page ✓ | cursor idea right, names invented |
| add a column | `Version = 2`, wait for current, `DropVersion` later ✓ (called it as a static method ✗) | `Version = 2` on an invented attribute |
| my auctions | `[FromClaim("sub")] string Seller` ✓ | a claim-based LINQ filter on an invented API |
| caller's bid at once | `Tarol-Read-After` with the change's `Tarol-Position` ✓ | an invented `Tarol-Min-Position` / `If-Match` |
| totals per seller | `ISqlProjection` on the given connection and transaction, tenant first ✓ | an invented key-by-seller row projection (the mistake the checklist names) |
| test it | `ProjectionTest<AuctionRow>.Create().Given(…).CatchUp()`, `Search` ✓ | an invented `ProjectionTester` |
| tokens | 3 skills read, ≈ 77k tokens for the run | ≈ 64k tokens; confidence in its own names "20–30 %" |

With the skills: 7 of 7 on the expected API, none of the listed mistakes; without: the right concepts, no correct API name.
The gaps the skilled agent named were closed in this PR: the `sort` key, its default direction and the default `limit`,
the text form of `Tarol-Position`, that the claim column must hold the subject, that only the row goes into the JSON
context and that SQL projections are not served by list endpoints (`tarol-queries`), and that `DropVersion` is called
on the registered `NpgsqlReadModels` (`tarol-queries-npgsql`).

### 18.6 Verification (SDK 11.0.100, 2026-11-16) **[verified]**

The packages and tests are those of 12C (§17.7: 1395 of 1395, 20 AOT apps, packages OK); this PR changes only the sample
(not in `Tarol.slnx`), documentation and two skills (text only): `eng/verify-packages.sh` OK with the edited skills. `dotnet build samples/Sagas/AppHost` 0 warnings (besides the AppHost's
existing ASPIRE010 note), `dotnet publish -c Release -r linux-x64` of the API and the worker: 0 IL warnings; the run above.

## 19. TN-6: lists scoped by the caller's rows (2026-11-24)

Feedback from Tatalu ([docs/feedback/tatalu.md](../feedback/tatalu.md#proposed-changes), TN-6): "parents see only their own
children" (a parent with two children, a substitute assigned to three children for two weeks). Row rules do not run on lists
and `[FromClaim]` binds one claim value with equality; the set is domain data. This step adds a server-side hook per query
and set filters.

### 19.1 Public API (all additions)

| Package | API | Role |
|---|---|---|
| `Tarol.Queries` | `SetFilter(Column, Values)`, `SetFilter.Of<T>`, `SetFilter.IdColumn` (`"id"`) | `column = ANY(values)`; over an array column the array shares a value (`&&`); `id` is the row id. An empty set matches no row |
| | `ListQuery.Sets`, `ListQuery.Within(ListScope)` | the set filters of a query; adds a scope's filters to the request's own |
| | `ListScope` (`All`, `None`, `In<T>`, `Where`, `AndIn<T>`, `AndWhere`, `Filters`, `Sets`, `IsAll`) | what a scope answers; `None` is a set filter on the id with an empty set |
| | `ProjectionArrayColumn<TRow, TElement>`, `ProjectionColumn<TRow>.IsArray`, `.Matches(row, set)` | array columns (generated for `T[]` and `IReadOnlyList<T>` of Guid, string, short, int, long, an int enum) |
| | `ListQueryPlan<TRow>.Sets`, `SetFilterPlan<TRow>` | the checked sets: distinct values in stored order, the column (`null` = the id) |
| | `Cursor.Hash(filters, sets)` | the filter hash with sets; without sets it equals `Cursor.Hash(filters)`, so existing cursors stay valid |
| `Tarol.Queries.Npgsql` | `NpgsqlReadModelSchema.SqlType<TRow>(column)` | `uuid[]`, `text[] COLLATE "C"`, … for an array column |
| `Tarol.Changes.AspNetCore` | `IListScope<TQuery>.Scope(ChangeContext, ClaimsPrincipal, CancellationToken)` | the hook, resolved per request from the request's services |
| | `EndpointAttribute.RequiresScope` | the registration is mandatory: `MapChanges` throws without it (fail closed at startup) |
| | `TarolEndpointMetadata.Scoped` | a list with a registered scope; OpenAPI `x-tarol-scoped: true` and a "Scope:" paragraph |
| | `ChangeEndpoints.Scope<TQuery>`, `ChangeEndpoints.HasScope<TQuery>` | the runtime the generated code calls (`EditorBrowsable(Never)`) |

### 19.2 Behaviour changes

* **Array members become columns.** A `Guid[]`, `string[]`, `int[]`, `long[]`, `short[]`, int enum array or
  `IReadOnlyList<T>` of those member was jsonb-only; it is now an array column with a GIN index. Its read table gains the
  column: `NpgsqlReadModelStore.Prepare` adds missing columns to an existing table, fills them from the stored rows' `doc`
  (the row's shape is the version's, so the JSON still reads; batches of 500 in the prepare transaction under its advisory
  lock), sets `NOT NULL` where the member is not nullable, then creates the indexes. The checkpoint does not move; nothing
  is rebuilt. A migration tool that runs `NpgsqlReadModelSchema.Script` on an existing table does not get the new column
  (`CREATE TABLE IF NOT EXISTS`): let `Prepare` run once, or add the column yourself.
* `[Sort]` on an array member is TQRY004 "an array column takes set filters only" (it was "has no column type").
* An equality filter (`ColumnFilter`) on an array column throws `ArgumentException`.
* A filter or set may name the member (`nameof(Row.Children)`) as well as the column (`children`).
* `RequiresScope = true` on a change or a view is TWEB002.
* Every generated list delegate calls `ChangeEndpoints.Scope<TQuery>` after the request's filters; without a registered
  `IListScope<TQuery>` (and without `RequiresScope`) the list answers as before.
* `PageKey` (`Tarol.Caching`) includes the set filters: two callers of one tenant with different scopes never share a
  cached page. Without the fix they did: `PageKeyTests.Two_callers_of_one_tenant_with_different_scopes_never_share_a_page`
  fails on the previous `PageKey` **[verified]**.

### 19.3 Design notes

* **The scope is per query record** (`IListScope<TQuery>`), as the request needs ("z. B. IListScope<TQuery>"): two lists over
  one row can be scoped differently ("my entries" and "the group's"). It runs after `CheckList` and gets what `CheckList`
  gets (`ChangeContext` with the tenant, actor and `Now`, and the principal), so a period that ends ("for two weeks") is
  checked against the same clock as the change pipeline.
* **An empty set is an empty page.** SQL `= ANY('{}')` and `&& '{}'` are false; the in-memory store matches nothing. A scope
  that means "the caller sees nothing" returns `ListScope.None` or an empty set; `ListScope.All` means no restriction.
* **The cursor is bound to the scope**: a cursor read under one scope is a 400 under another (the set changed, e.g. a
  child was assigned), never a page of other rows. Set order and duplicates do not matter (sorted, distinct).
* **Array columns travel as text arrays of PostgreSQL array literals** in the batch upsert: `unnest` over an array of
  arrays would flatten it. Every element is quoted and escaped (`\`, `"`); the test stores `a "quoted", {odd} \ label`.
* **Search** (`MapTarolSearch`) is not scoped by `IListScope`; it has its own audience (`[SearchAudience]`, step 18D).

### 19.4 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Queries.Tests` | +9 (`ListScopeTests`) | a parent with two children (uuid column); overlap over a uuid[] column; `None` and empty sets give an empty page with `total` 0 and no `next`; the id; with the request's filters; never another tenant; the cursor bound to the set but not its order or duplicates; the hash without sets is unchanged; programming errors |
| `Tarol.Queries.Npgsql.IntegrationTests` | +3 (`ListScopeTests`) | seven scopes answer like the in-memory store, with counts; uuid[] and text[] stored as arrays (escaping) with GIN indexes; `Prepare` adds, fills and sets `NOT NULL` on columns a table of 0.1.0-preview.5 lacks, without moving the checkpoint |
| `Tarol.Changes.AspNetCore.Tests` | +6 (`ListScopeEndpointTests`) | a parent sees two sellers' rows; a substitute sees three within the period and none after it; an empty scope answers an empty page; request filters with the scope, the cursor of another scope is 400, ETags differ; `x-tarol-scoped` and the description in the document; `RequiresScope` without a registration fails at startup |
| `Tarol.Caching.Tests` | +1 | the page key of each scope differs; order and duplicates do not |
| `Tarol.Queries.Generators.Tests` | snapshot, TQRY004 | `Guid[]?`, `IReadOnlyList<string>`, an enum array and `int[]` as array columns; `[Sort]` on an array |
| `Tarol.Changes.AspNetCore.Generators.Tests` | snapshot, +1, TWEB002 | the list snapshot with `RequiresScope`; the skill's scope example compiles; `RequiresScope` on a change |
| AOT smoke | +2 checks | `Tarol.Queries.Npgsql.AotSmoke`: a set over a text[] column and `ListScope.None` on PostgreSQL; `Tarol.Changes.AspNetCore.AotSmoke`: a scoped list natively (a parent's rows, a stranger's empty page), in memory and with `TAROL_PG` |

### 19.5 Skill evaluation checklist (`tarol-queries`, `tarol-endpoints`, `tarol-caching`)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| "parents see only their children's daily logs" | `IListScope<DailyLogs>` returning `ListScope.In(nameof(Row.Child), children)`; `[Endpoint(…, RequiresScope = true)]` | a row per (child, viewer); a hand-written endpoint; a claim with the child ids; a row rule |
| a group entry naming several children | a `Guid[]` member and `ListScope.In("tagged", children)` | `ColumnFilter` on the array (throws); one row per child |
| a substitute for two weeks | compare the period with `context.Now` in the scope | `DateTimeOffset.UtcNow`; caching the set across requests |
| the caller may see nothing | `ListScope.None` or an empty set | `ListScope.All` (every row) |

### 19.6 Suppressions and analyzer configuration

None.

### 19.7 Verification (SDK 11.0.100, 2026-11-24) **[verified]**

`dotnet build Tarol.slnx` 0 warnings, 0 errors; `dotnet format --verify-no-changes` clean; `dotnet test --solution Tarol.slnx`
with Docker: **2143 of 2143** (one earlier full run had `PushTests.A_timed_out_restart_attempt_does_not_end_the_restarts` fail
on timing under load; the project then ran three times, 31 of 31 each); `dotnet pack -c Release` + `eng/verify-packages.sh`:
OK; `eng/aot-smoke.sh` with `TAROL_PG`: **28 apps**, 0 IL warnings each, all checks passed.

## 20. TN-7: DateOnly and TimeOnly columns (2026-11-24)

Feedback from Tatalu (TN-7): attendance by day, the monthly list per child, closing days and validity periods
(`MembershipRow.ValidUntil`) are calendar days. Until now only `Guid, string, bool, short, int, long, decimal, double,
DateTimeOffset, enum` got columns; a `DateOnly` lived in the row's jsonb only, so it could be neither filtered nor sorted.

### 20.1 Public API (additions)

| Package | API | Role |
|---|---|---|
| `Tarol.Queries` | `ColumnType.Date` (`date`), `ColumnType.Time` (`time`), appended after `TimestampTz` (the existing numbers stay) | the stored types |
| | `ColumnValues.Time(TimeOnly)`, `ColumnValues.Time(TimeOnly?)` | a time of day as `time` stores it: truncated to the microsecond |
| `Tarol.Changes.AspNetCore` | `ChangeEndpoints.TryDate`, `ChangeEndpoints.TryTime` (`EditorBrowsable(Never)`) | the binder of a `DateOnly?` / `TimeOnly?` filter member |

### 20.2 Behaviour changes

* A `DateOnly` / `TimeOnly` (or nullable) member of a projection row is a column; `[Sort]` on one is allowed. An existing read
  table gets the column through `Prepare`'s upgrade (§19.2: added, filled from `doc`, `NOT NULL` where the member is not
  nullable, indexes created; no rebuild).
* A list query record may filter on such a member: `?endsOn=2026-11-24` (RFC 3339 `full-date` only) and `?at=08:15`,
  `08:15:30` or `08:15:30.1234567` (no zone: a `TimeOnly` has none). Any other form (`24.11.2026`, `11/24/2026`, a
  `date-time`, `9pm`, an offset) is the field error `Format`. The OpenAPI parameters carry `format: date` / `time`; a value
  object over `TimeOnly` is `{type: string, format: time}`.
* The cursor carries a day as its day number and a time of day as its ticks; a cursor of another column type does not decode.

### 20.3 tarol-codegen

`tarol-codegen` types a `{type: string, format: date|time}` parameter or member as `string` (it only special-cases
`uuid` with `x-tarol-id`, `generate.ts:238`) **[verified by reading]**; the client sends the text as it is. No client change
is needed; the clients format a day as `yyyy-MM-dd`.

### 20.4 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Queries.Tests` | +6 (`DateColumnTests`) | the column map; a day as equality filter and as descending sort with cursor pages; a nullable day (`IS NULL`, a value) and a set of days; a time of day stored to the microsecond; cursor text round trips and bounds; an instant is not a day |
| `Tarol.Queries.Npgsql.IntegrationTests` | +3 | `date` / `time without time zone` columns; six queries answer like the in-memory store; `Prepare` adds and fills the columns on a table without them, with their sort indexes, without moving the checkpoint |
| `Tarol.Changes.AspNetCore.Tests` | +7 (`DateFilterEndpointTests`) | day and time filters and the day sort over HTTP, the row's JSON; five wrong formats are 400 `Format`; the document's `format: date` / `time` |
| generator snapshots | | a `[Sort] DateOnly` and a `TimeOnly?` column; the list binder with `TryDate` / `TryTime` and their OpenAPI kinds |

Red before the fix **[verified]**: the test domain built on the TN-6 commit fails with `TQRY004: [Sort] on
'AttendanceRow.Day': System.DateOnly has no column type` (and the same for `TimeOnly`).

### 20.5 Skill evaluation checklist (`tarol-queries`)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| attendance per day | a `[Sort] DateOnly Day` row member; `?day=2026-11-24` | a `DateTimeOffset` at midnight in some zone; filtering in memory |
| a validity period ends on a day | `DateOnly? ValidUntil` | a `string` column with a formatted date |

### 20.6 Suppressions

None.

### 20.7 Verification (SDK 11.0.100, 2026-11-24) **[verified]**

`dotnet build` 0 warnings; `dotnet format --verify-no-changes` clean; `dotnet test --solution Tarol.slnx` with Docker:
**2158 of 2159** — the one failure was `Tarol.Messaging.SignalR.Tests` `PushTests.A_connection_that_closes_again_while_the_client_restarts_is_started_again`
(timing, while other builds ran on the machine); the project then ran three times, 31 of 31 each. `dotnet pack` +
`eng/verify-packages.sh`: OK. `eng/aot-smoke.sh` with `TAROL_PG`: 28 apps, 0 IL warnings, all checks passed (the new
`DateOnly`/`TimeOnly` check of `Tarol.Queries.Npgsql.AotSmoke` among them).

## 21. Columns copied from a referenced row (Tarol Atlas 03, 2026-12-05)

Request from Tarol Atlas (`CLorat/Tarol-Atlas`, `catalogue/docs/upstream/tarol-net-03-reference-columns.md`): a row belongs to
one aggregate's stream and a `When` for another aggregate's event is TQRY003, so a list of components cannot show its system's
name; the catalogue joins the lists in the browser, which can neither filter nor sort by the referenced name on the server.

### 21.1 Design: ordering across streams and a rebuild (decided before the code)

A row member declared `[From<SystemRow>(nameof(System), nameof(SystemRow.Name))]` is a **copy**: it holds the `Name` of the
`SystemRow` whose id is the row's `System` column, in the row's tenant, or the member type's empty value (`""` for a
non-nullable `string`, `null` for a nullable member, `default` otherwise) when there is none. The copy is a column like any
other (filters, `[Sort]`, ranges, sets).

**Where the value comes from.** The referencing projection does not fold the referenced aggregate's events itself (that would
store a second copy of the referenced rows per referencing projection and run another projection's `When` code twice). It
reads the **referenced projection's rows** (`IReadModels.Store<SystemRow>()`): the one place that already says what a system's
row is.

**The invariant.** A copy is right when, at the referencing projection's checkpoint `C`, it equals the referenced row as of a
position `>= C`. Two rules keep it:

1. **Never read past the referenced projection.** A batch of the referencing projection reads the feed only up to the lowest
   checkpoint of the projections it copies from (`ProjectionHost<TRow>` caps the batch; the rest of the feed is read once the
   referenced projection has passed it). So whenever a batch looks a value up, the referenced table already holds every event
   up to the batch's last position, and possibly more.
2. **Every change of a referenced row is a feed event the referencing projection still handles.** A batch collects the
   streams of the referenced aggregate it read events of (`ProjectionBatch<TRow>.Referenced`); the store re-copies the value
   into every row that references one of them (Npgsql: the rows `WHERE (tenant, system) IN (…)`, in the batch's transaction,
   read `FOR UPDATE` and rewritten only where the value differs), and copies the value into every row the batch writes.

Being **ahead** is harmless: a referenced row read at a position `P' > C` may show a rename at `P'`, but that rename is a feed
event after `C`, so the referencing projection re-copies it when it gets there and sees the same (or a later) value. Being
**behind** is what would be wrong (a rename the referenced table does not hold yet, and no later event to re-copy it), and
rule 1 excludes it. Ordering across streams follows: a component created before its system's row exists copies the empty
value; the system's creating event is a referenced event later in the feed, and its batch fills every row that references it.

**Rebuild.** A rebuild of the referencing projection (a new `Version`) reads the feed from the start while the referenced
projection is current (ahead): by the two rules each batch ends with the copies equal to the referenced rows, and when the
rebuild reaches the head the rows equal those of the projection it replaces. A rebuild of the **referenced** projection (its
`Version` raised) makes the referencing projection read the new version's table (the type names the projection, the version
comes with it): while the new version builds from the start, the referencing projection's cap is that version's checkpoint, so
it stops reading and serves its rows as they are, then continues once the new version has passed its checkpoint. Its existing
copies are not recomputed; if the copied member's meaning changed, raise the referencing projection's `Version` too (both are
then rebuilt from the start together). So of the two options of the request ("both rebuilt together, or the lookup reads the
other projection's table at the same position"), the second one is taken, refined: the lookup reads the other table **at the
same position or later**, never earlier; "the same position" exactly would need the referenced projection to keep history.

**State.** A referencing projection whose batch was capped is `Current` when every referenced projection is current; before,
it stays `Building` (lists answer 503). A projection whose referenced projection is hosted nowhere never moves past `Start`:
host both (in one process, or in the workers that run projections).

**Cycles.** `A` copying from `B` while `B` copies from `A` (or a row copying from itself) would wait on each other forever:
the generator refuses a self-reference (TQRY007) and `ProjectionsBuilder.Add<TRow>()` throws on a cycle through several rows.

**Erasure and retention.** A copy may hold personal data of the referenced subject, and an erasure's re-fold or a retention
delete changes the referenced rows **without** a feed event. The referencing projection's erasure participant therefore clears
the copies whose reference is an erased or deleted stream of the referenced aggregate (`IReadModelStore.ClearCopies`), whatever
order the participants run in; a later event of the row or of the referenced stream copies the value again from the referenced
row as it is then (after erasure, with its erased fields). A copy of a copy names the row between, not the erased stream: the participant
follows the chain and computes it again without the erased row (`IReadModelStore.RefreshCopies`,
[data-protection.md §23](data-protection.md#23-fix-an-erasure-reaches-every-stored-version-of-a-projection-and-of-the-search-index-2026-12-25)). A re-fold of the referencing rows themselves fills their copies from
the referenced rows before it replaces them.

**What was chosen against.** (a) Folding the referenced aggregate inside the referencing projection: deterministic at exactly
the same position, but a hidden second read model per pair, the referenced `When` code run twice, and no `Apply` that takes an
event of another stream type without changing `IProjection`. (b) A SQL join at query time: no stored column, so no index for
the sort, and the in-memory store would need a second query engine. (c) Waiting in the store's write until the referenced
checkpoint passes: the batch would hold its transaction open; capping the read is the same rule without the wait.

### 21.2 Deliberate differences from the request

* **The attribute names the referenced row, not the aggregate**: `[From<SystemRow>(nameof(System), nameof(SystemRow.Name))]`
  instead of `[From<SoftwareSystem>(nameof(System))]`. An aggregate can have several projections and versions; the row type
  fixes both, gives the generator the member's type at compile time (TQRY007 compares it), and lets `nameof` check the member.
  The copied member is named explicitly (`SystemName` copies `Name`); there is no naming rule that would find it.
* **The lookup reads the referenced table at the same position or later**, not exactly at it (§21.1).
* **Chains of copies** (a link copying its component's copy of the system's name) are kept in step, which the request did not
  ask for but its "link: Webshop/shop-api → CRM/crm-api" needs: found while testing, a system rename left the link stale,
  because the component rows changed on a system event and the link projection saw no component event. The host now expands
  the referenced streams through the chain (`IReadModelStore.Referencing` finds the intermediate rows by their reference
  column). A reference that is itself a copy is refused (TQRY007): the order in which the two copies apply would decide the
  value.
* **Npgsql re-copies in C#, not with one `UPDATE … SET col = (SELECT …)`**: the row is also stored as `jsonb`, whose property
  names come from the application's `JsonSerializerOptions` (naming policy, `[JsonPropertyName]`), so a SQL `jsonb_set` could
  write the wrong key. The batch reads the referencing rows `FOR UPDATE` through a `(tenant, reference)` index and rewrites
  only those whose value differs (one `SELECT`, one upsert per batch), in the batch transaction.

### 21.3 Public API (all additions)

| Package | API | Role |
|---|---|---|
| `Tarol.Queries` | `FromAttribute<TFrom>(reference, member)` (`Reference`, `Member`) | declares a copy on a property or positional parameter |
| | `IProjection<TRow>.Copies` (static virtual, default empty; generated) | the copies of a row |
| | `ProjectionCopy<TRow>` (`Member`, `Reference`, `Column`, `ReferenceColumn`, `FromName`, `FromVersion`, `FromStreamType`, `ReferenceOf`), `ProjectionCopy<TRow, TFrom, TValue>` (constructor for generated code) | the descriptor of one copy; delegates, no reflection |
| | `ProjectionCopies<TRow>` (`Any`, `Load`, `Apply`, `References`, `Clear`, `Cap`, `ThrowOnCycle`) | what the stores, the host and the eraser call |
| | `ProjectionBatch<TRow>.Referenced` (init, default empty) | the referenced rows a batch's events may have changed |
| | `IReadModelStore<TRow>.ReadModels` (default `null`), `.ClearCopies(referenced, ct)` (default: 0 without copies, else `NotSupportedException`), `.Referencing(column, referenced, ct)` (default `NotSupportedException`) | default interface members, so other stores still compile |
| | `InMemoryReadModelStore<TRow>.ReadModels` (init), `.ClearCopies`, `.Referencing` | |
| | `ProjectionTest<TRow>.Models`, `.Referenced` | the test's `InMemoryReadModels`; the hosts of the referenced projections |
| `Tarol.Queries.Npgsql` | `NpgsqlReadModelStore<TRow>.ReadModels` (init), `.ClearCopies`, `.Referencing` | |
| generator | TQRY007 | a `[From]` the store cannot keep in step (TQRY005 and TQRY006 are the list endpoints' diagnostics, in `Tarol.Changes.AspNetCore`) |

### 21.4 Behaviour changes

* A row with `[From]` members: its host reads the feed no further than the lowest checkpoint of the projections it copies
  from; a batch cut there is `Current` when they all are. Without such members nothing changes (the cap is `null`).
* `ProjectionHost<TRow>.Prepare` throws `InvalidOperationException` for a row with copies over a store whose `ReadModels` is
  `null` (`new InMemoryReadModelStore<TRow>()`), and on a cycle; `ProjectionsBuilder.Add<TRow>()` throws on a cycle.
* `InMemoryReadModels` and `NpgsqlReadModels` set `ReadModels` on the stores they create.
* `ProjectionTest<TRow>` creates its store through an `InMemoryReadModels` (`ReadModels` is still the
  `InMemoryReadModelStore<TRow>`), hosts the referenced projections and catches them up first.
* `ProjectionEraser<TRow>` of a row with copies fills the copies of re-folded rows before `Replace`, and clears the copies of
  erased (`Forget`, `ForgetTenant`) or deleted (`Deleted`) streams of the referenced aggregates.
* The Npgsql read table of a row with copies gets an index `rm_<name>_v<n>_r<i> (tenant, <reference>)`.

### 21.5 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Queries.Tests` | +13 (`CopyTests`) | the descriptor; a rename reaches every component; a component created before its system is filled later; a move copies the other name; the tenant; the cap; a rebuild gives the same rows; sort and filter by the copy; a chain (links); retention and erasure clear; a store that cannot copy; a cycle |
| `Tarol.Queries.Generators.Tests` | +16 | the snapshot (`copies`: a positional and a body member, a nullable copy, two references), it compiles without warnings; two valid copies; TQRY007: 12 cases |
| `Tarol.Queries.Npgsql.IntegrationTests` | +5 (`CopyTests`) | a rename rewrites column and `doc` in the batch, the index; a component before its system; sort, filter and set on the copy answer like the in-memory store; a rebuild (another schema, batch 2, two tenants) gives the same rows; a chain and `ClearCopies` |
| AOT smoke | +1 each | `Tarol.Queries.AotSmoke` (in memory) and `Tarol.Queries.Npgsql.AotSmoke` (PostgreSQL): a copy follows a rename |

Red without the change **[verified]**, each mechanism switched off on its own:

| Switched off | Failing |
|---|---|
| the re-copy of referencing rows (in-memory store) | `Renaming_a_system_renames_it_in_every_component_row`, `A_component_created_before_its_system_…`, `Rebuilding_the_projection_gives_the_same_rows`, `A_link_copies_through_a_chain_…` |
| the re-copy in the Npgsql batch | the Npgsql `Renaming_a_system_updates_the_components_rows_in_the_batch`, `A_component_created_before_its_system_…`, `Rebuilding_…`, `A_chain_reaches_the_links_…` |
| filling the batch's rows (Npgsql) | the Npgsql `Rebuilding_the_projection_gives_the_same_rows` |
| the cap | `The_host_never_reads_past_the_projection_it_copies_from` |
| the chain expansion | `A_link_copies_through_a_chain_of_two_projections` (found this way, §21.2) |
| clearing on erasure and retention | `Retention_of_a_referenced_stream_clears_the_copy`, `Erasing_a_referenced_stream_clears_the_copy_…` |

### 21.6 Skill evaluation checklist (`tarol-queries`, copies)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| a component list showing its system's name, sortable | `[From<SystemRow>(nameof(System), nameof(SystemRow.Name))] [Sort] public string SystemName { get; init; } = "";`, a new `Version`, `p.Add<SystemRow>().Add<ComponentRow>()` | a `When(SoftwareSystem.Renamed)` on the component row (TQRY003); joining two lists in the client; hosting only the component projection (it stays at the start) |
| a link list "Webshop/shop-api → CRM/crm-api" | `[From<ComponentRow>(nameof(From), nameof(ComponentRow.SystemName))]` and `… nameof(ComponentRow.Name)` | copying the system id into the link and then a second copy through it (TQRY007) |
| test it without a database | `ProjectionTest<ComponentRow>.Create()`: the systems host comes with it | `new InMemoryReadModelStore<ComponentRow>()` with a hand-made host (`InvalidOperationException`) |

`tarol-queries` grows to 9.7 KB (over the 8 KB guide, as `tarol-queries-npgsql` at 8.4 KB): the copies need their rules
next to the projection rules they change.

### 21.7 Suppressions and analyzer configuration

None.

### 21.8 Verification (SDK 11.0.100, 2026-12-05) **[verified]**

`dotnet build Tarol.slnx` 0 warnings, 0 errors; `dotnet format --verify-no-changes` clean; `dotnet test --solution Tarol.slnx`
with Docker: **2452 of 2452** (the first full run failed the OpenSearch, Typesense, NATS and RabbitMQ suites at 0 ms: Docker Hub
answered the image pulls with 429; with the images pulled from a mirror those four projects passed, 21 + 21 + 19 + 30);
`dotnet pack -c Release` + `eng/verify-packages.sh`: OK; `eng/aot-smoke.sh` with `TAROL_PG`: **30 apps**, 0 IL warnings each,
all checks passed (the `[From]` checks of `Tarol.Queries.AotSmoke` and `Tarol.Queries.Npgsql.AotSmoke` among them).

## 22. N-19: set filters from the request (2026-12-05)

Asked by Tarol-Language (`docs/framework-changes.md` there, N-19): its `filter` on a list column (D-29; Tarol-Atlas's "the
components that use .NET 6") had no request parameter, because a list endpoint bound only scalar equality filters and ranges.
TN-6 (§19) added `SetFilter` and array columns, but only a scope (`IListScope<TQuery>`) could use them. Now a query member
can too.

### 22.1 Public API

| Package | API | Role |
|---|---|---|
| `Tarol.Changes.AspNetCore` | `QueryParameter.Multiple` (`init`, default `false`) | the parameter repeats its key: the OpenAPI document describes an array of the element's schema |

### 22.2 Behaviour

* A nullable array member of an `IQuery<TRow>` record (`T[]?` or `IReadOnlyList<T>?`, `T` a non-nullable scalar the list
  binder parses: string, Guid, a number, an enum, `DateOnly`, `TimeOnly`, …) is a set filter read from the repeated query key
  (`?tags=a&tags=b`), added to `ListQuery.Sets`:
  * on an array column whose element type is `T`: the row's array shares a value with the set (overlap, `&&`);
  * on a scalar column of type `T`: the row's value is one of them (IN, `= ANY`).
* Absent key: no filter. A value that does not parse: 400 with a `Format` field error, as for a scalar filter. The set binds
  the cursor (another set's cursor is a 400) through `Cursor.Hash(filters, sets)` (§19). The number of values is not capped
  beyond what the request line allows.
* Repeated keys, not commas: `?tags=a,b` is one value `a,b`. This is OpenAPI's default for an array in the query
  (`style: form`, `explode: true`), so a client generated from the document sends what the endpoint reads.
* OpenAPI: the parameter's schema is `{ type: array, items: <the element's schema> }` (enum names, `format: date`, …); the
  description says "A value (repeat the key for more) in the row's tags" (array column) or "One of the values (repeat the key)
  equal to the row's status" (scalar column).
* New TQRY005 messages: an array member with `[FromClaim]`, a route value or `[AtLeast]` / `[AtMost]`; an array member naming no
  column; a different element type (`int[]? Tags` on `string[] Tags`: "the array column 'tags' holds string, not int"); a
  non-nullable array member. A scalar member on an array column now says "the column 'tags' is an array: filter it with an array
  member (string[]? Tags), a set filter" (before: "has no typed column").
* Unchanged: a query without array members binds and documents exactly as before (the generated code is the same, the
  `lists`, `openapi` and `topics` snapshots change only by the new fixture query).

### 22.3 Tests **[verified]**

| Project | Tests | What |
|---|---|---|
| `Tarol.Changes.AspNetCore.Generators.Tests` | +6 TQRY005 cases; `lists` / `openapi` / `topics` snapshots | `TaggedOrders(string[]? Tags, OrderState[]? State, IReadOnlyList<DateOnly>? Day)`: the binder with `TryEnum` / `TryDate` per value, `Sets = sets`, and the array parameters in the document |
| `Tarol.Changes.AspNetCore.Tests` | +6 (`SetFilterEndpointTests`) | `AuctionWordsRow.Words` (`string[]`): overlap with one and two words, duplicates, no match, case; IN on `Status` combined with the words and a scalar filter; two wrong enum values are 400 `Format`; the set binds the cursor; the document's array schema, enum items and form/explode defaults |

Red before the fix **[verified]**: with `src/` as on `main` (f5bd8f7) the test app fails to build with `TQRY005:
'AuctionsByWords.Words': AuctionWordsRow has no typed column 'Words'` and `TQRY005: 'AuctionsByWords.Status': the column
'status' holds …AuctionStatus, not …IReadOnlyList<…AuctionStatus>`, and 9 of the 43 generator tests fail (the four snapshot
tests and five of the six new TQRY005 cases; the sixth, a non-nullable `string[] Tags`, was refused before too, with another
message).

### 22.4 Skill evaluation checklist (`tarol-list-endpoints`)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| the components that use one of several frameworks | `string[]? Frameworks` on a `string[] Frameworks` column; `?frameworks=a&frameworks=b` | a comma-separated `string?`; filtering the page in memory |
| auctions in one of two states | `AuctionStatus[]? Status` on the scalar `Status` column | two endpoints; a `[FromClaim]` set |
| a set of ids from domain data the caller may see | `IListScope<TQuery>` (§19), not a request parameter | trusting a client-sent set for authorization |

### 22.5 Suppressions

None.

### 22.6 Verification (SDK 11.0.100, 2026-12-05) **[verified]**

On `main` 1496a6a plus this change: `dotnet build Tarol.slnx` 0 warnings, 0 errors; `dotnet format Tarol.slnx
--verify-no-changes` exit 0; `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration"`: **2009 of
2009**; with Docker (Docker Hub answered 429, so `postgres:17` was pulled from `mirror.gcr.io` and tagged):
`Tarol.Queries.Npgsql.IntegrationTests` **56 of 56**, `Tarol.Changes.AspNetCore.IntegrationTests` **3 of 3** (the other
integration suites were not run: the change touches neither); `dotnet pack -c Release` + `eng/verify-packages.sh`: OK (before
the rebase); `eng/aot-smoke.sh` without `TAROL_PG`: 24 apps, 0 IL warnings, all checks passed (the Npgsql database checks
were not run).

## 23. Rollup columns: computed from the rows that reference a row (Tarol Atlas 07, 2026-12-06)

Request from Tarol Atlas (`CLorat/Tarol-Atlas`, branch `claude/inspiring-newton-c8cinr`,
`catalogue/docs/upstream/tarol-net-07-rollup-columns.md`): the catalogue's lists need values computed from the rows of
another projection that **reference** a row, the reverse of a `[From]` copy (§21): how many active components a system has,
the vendors' systems, the components a component needs and is needed by (links). Without them the browser loads every
component, counts per system and sorts the page itself, which neither scales nor sorts on the server.

### 23.1 Design: what the value is, when it is written, rebuild and ordering (decided before the code)

A member `[Count<ComponentRow>(nameof(ComponentRow.System), Where = nameof(ComponentRow.IsActive))] public int Components`
of `SystemRow` is a **rollup**: the number of `ComponentRow` rows of the row's tenant whose `System` column holds the system's
id and whose `IsActive` column is `true`. `[Collect<TFrom>(reference, member)]` holds the **distinct values** of `member` of
those rows, sorted like the store sorts (`ColumnValues.Compare`: PostgreSQL's order, ids in `uuid` order); `nameof(TFrom.Id)`
collects their ids. The reference is a `Guid`/`Guid?` column or a list of ids (`Guid[]`, `IReadOnlyList<Guid>`, a GIN-indexed
array column): a row counts once for every distinct id it lists. `member` may be a scalar column (nulls skipped) or an array
column (the union). The rollup is a column like any other: filters, `[Sort]`, ranges, sets, the OpenAPI schema.

**The invariant.** A rollup is a function of the **referencing table as it is now**, not of the feed: unlike a copy it needs
no feed cap (§21.1 rule 1). It is right when, after every committed write of either table, it equals the function over the
referencing table's current rows. Three writes keep it:

1. **A write of the referencing projection** (`ComponentRow`: a batch, a re-fold, an erasure, a retention delete, a copy
   re-fill) recomputes, in its own transaction, every rolled-up row the written rows referenced **before or after**, but only
   when the reference, the `Where` or the collected column changed (`RollupDependent<TFrom>.Touched`). A move updates both
   systems; a decommission updates one; a list of vendors that drops one updates that vendor.
2. **A write of the rolled-up projection** (`SystemRow`) computes the rollups of the rows it writes from the referencing table
   as it is (`FillIn`), so the order of the two streams in the feed does not matter: a component added before its system is
   counted when the system's row is written.
3. **The batch that makes the referencing projection current** (its stored state goes from `Building` to `Current`)
   recomputes **every** rollup over it once. During a rebuild of the referencing projection the rolled-up rows were computed
   from its partial table (and an older writer of another version may have written over them); this is the point after which
   rule 1 suffices.

**Concurrency.** Rules 1 and 2 read one table and write the other. In PostgreSQL's `READ COMMITTED` a component written in a
transaction that has not committed is invisible to a system's write that computes the count at the same time, while the
component's own recompute ran before the system's row existed: a lost update. Every participating write therefore takes a
transaction-scoped advisory lock per rolled-up table (`pg_advisory_xact_lock(hashtextextended('tarol.rollups:' || table, 0))`,
after the checkpoint advance, in table-name order, so two writers cannot deadlock on them): the system's write waits for the
component's transaction, then sees it. In memory a `SemaphoreSlim` per `InMemoryReadModels` does the same. Writes of
projections without rollups and without dependents take no lock.

**Rebuild.** Raising either side's `Version` rebuilds it alone:

* the **rolled-up** projection (`SystemRow` v3) fills each row it writes from the current referencing table (rule 2), and the
  referencing writes during its build recompute its rows too (the new version's store is the one `IReadModels` returns), so it
  ends with the same rows;
* the **referencing** projection (`ComponentRow` v2) recomputes the rows its batches touch while it builds (rule 1) and every
  rollup over it when it becomes current (rule 3), so the rolled-up rows equal those computed from the complete table.
  Between the two, lists of the rolled-up projection answer **503**: `IProjectionPositions.Checkpoint<SystemRow>` reports
  `Building` while a projection it rolls up over builds, and `WaitFor<SystemRow>` (read-your-writes) waits for those
  projections too, because a change to a component reaches the system's row through the components' write.

**Registry.** The referencing store must know who rolls up over it. `ProjectionRollups<TRow>.Register()` (called by
`ProjectionHost<TRow>`, `ProjectionsBuilder.Add<TRow>()`, `InMemoryReadModels.Store<TRow>()` and `NpgsqlReadModels.Typed<TRow>()`)
registers each rollup of `TRow` at `ProjectionRollups<TFrom>.Dependents`: every process that writes either side has both
types loaded and registers them when it hosts or opens them.

**What was chosen against.** (a) Incrementing a counter on each event: wrong on moves, filters, list references and
rebuilds, and a collected list cannot be decremented without knowing the other rows. (b) Computing at query time (a SQL
join): no stored column to index for the sort, and the in-memory store would need a second query engine. (c) An SQL
projection (`ISqlProjection`): no in-memory store, no `When`, and the user would write the recompute for every case above.
(d) A feed cap as for copies: the rolled-up row would stop at the referencing projection's checkpoint for no gain, since its
value does not depend on the order of events.

### 23.2 Deliberate differences from the request and limits

* **The attributes name the referencing row**, as `[From<TRow>]` does: `[Count<ComponentRow>(nameof(ComponentRow.System))]`.
* **Count and Collect only.** Sum, min and max are not offered (not asked for; the same machinery would carry them). Max and
  min were added in §26.
* **Unsupported chains are refused, not computed.** A rollup whose reference, `Where` or collected column is itself a rollup
  of `TFrom` is TQRY008 (its value changes without a write of `TFrom`); a `[From]` copy of a rollup is TQRY007 (the copying
  projection sees no event when it changes). A rollup over a **copied** column works: the copy's re-fill is a write of the
  referencing projection (rule 1) **[verified by reading]** (`NpgsqlReadModelStore.Write` touches after the re-copy;
  `InMemoryReadModelStore.Write` likewise); no test covers this case.
* **Transitive closures are out of scope** (everything a component depends on, recursively). A later step could add them as
  a `[Closure<LinkRow>]` computed with a recursive CTE, but the invariant changes: one link changes the closure of every
  component upstream of it, so rule 1 becomes "recompute every row that reaches the changed one", which can be the whole
  table. Recommendation: only when the catalogue needs it in a list (filter or sort); for one component's detail page a
  query endpoint that walks the links is cheaper and needs no framework change.
* **Npgsql computes in SQL, writes the document in C#.** The values come from one `SELECT … GROUP BY` per rollup
  (`count(DISTINCT c.id)`, `CROSS JOIN LATERAL unnest(…)` for list references and array columns); the row's `jsonb` is
  written in C#, as for copies (§21.2), because its property names come from the application's `JsonSerializerOptions`.
* **Every rolled-up write waits for the advisory lock** of its table while a referencing write holds it. Writes of one
  pair serialize; other projections are not affected.

### 23.3 Public API (all additions)

| Package | API | Role |
|---|---|---|
| `Tarol.Queries` | `CountAttribute<TFrom>(reference)` (`Reference`, `Where`), `CollectAttribute<TFrom>(reference, member)` (`Reference`, `Member`, `Where`) | declare a rollup on a property |
| | `IProjection<TRow>.Rollups` (static virtual, default empty; generated) | the rollups of a row |
| | `RollupKind`, `ProjectionRollup<TRow>` (`Member`, `Kind`, `Reference`, `Of`, `Where`, `Column`, `FromName`, `FromVersion`, `ReferenceColumn`, `ReferenceIsArray`, `OfColumn`, `OfIsArray`, `WhereColumn`, `Apply`, `PrepareFrom`), `ProjectionRollup<TRow, TFrom>`, `ProjectionCount<TRow, TFrom>`, `ProjectionCollect<TRow, TFrom, TElement>` (constructors for generated code) | the descriptor of one rollup; delegates, no reflection |
| | `RollupValues` (`SetCount`, `Add`, `CountOf`, `ValuesOf`) | computed values a store hands to `Apply` |
| | `RollupDependent<TFrom>` (`Name`, `Version`, `Touched`, `Store`) | a rollup over `TFrom`, seen from the referencing store |
| | `ProjectionRollups<TRow>` (`Any`, `Dependents`, `Participates`, `Register`, `Touched`, `Apply`, `Checkpoint`, `Sources`, `WaitForSources`) | what the stores, hosts and positions call |
| `Tarol.Queries.Npgsql` | none (the store and positions changed behaviour only) | |
| generator | TQRY008 | a rollup the store cannot keep in step |

### 23.4 Behaviour changes

* A row with rollups: `ProjectionHost<TRow>.Prepare` throws `InvalidOperationException` over a store whose `ReadModels` is
  `null`; its stores fill the rollups of every row they write; `ProjectionPositions.Checkpoint<TRow>` and
  `NpgsqlProjectionPositions.Checkpoint<TRow>` report `Building` while a projection it rolls up over is not current, so its
  lists answer 503; `WaitFor<TRow>` waits for those projections too (one level).
* A projection something rolls up over: its writes recompute the rolled-up rows in the same transaction. In PostgreSQL,
  `Replace` (an erasure's re-fold), `Remove` and `RemoveStreams` (retention) of such a projection, or of one with rollups, now
  run in one transaction with the lock and the recompute (before: one statement each); `ClearCopies` takes the lock and
  recomputes in its transaction; `Write` reads the previous rows of its batch `FOR UPDATE` and, when something rolls up over
  the projection, the checkpoint's state `FOR UPDATE` to see rule 3.
* The Npgsql table of a projection something rolls up over through a single `Guid` reference gets an index
  `rm_<name>_v<n>_ref_<column>` on `(tenant, <column>)`; a list reference uses the array column's GIN index.
* `ProjectionTest<TRow>` hosts the projections `TRow` rolls up over (and theirs, for their copies), and `CatchUp` now runs
  the hosts in rounds until none reads anything (before: each host once, referenced first), because rollups and copies may
  depend on each other in both directions.
* **A page's ETag** (`ListQueryPlan<TRow>.ToPage`) of a row with copies or rollups hashes those columns' values next to
  (id, version): they change without a new version of the row's stream. This also fixes a gap of §21: after a system's
  rename the components' pages kept their ETag, so `If-None-Match` answered 304 with the old name. Rows without copies and
  rollups keep exactly the tags they had.
* **A row read** (`IRowQuery<TRow>`, `Tarol.Changes.AspNetCore`) of a row with copies or rollups never answers 304: its
  `ETag` stays the stream's version (`"<version>"`, which clients use as the version), but that version does not cover the
  copied or rolled-up columns (the §21 gap again).
* **`Tarol.Caching`** caches no page of a row with rollups ([caching.md §19](caching.md)): the batches that change it do not
  move its own checkpoint, the cache's stamp. Copies are unaffected (the copying projection's own batch re-copies).
* Unchanged: projections without rollups and without dependents write exactly as before (no lock, no extra read).

* 2026-12-26: the rollups' indexes are created under the advisory lock of the tables (`tarol.read-models:<schema>`), one transaction per
  index. Before, hosts preparing the same rollups for the first time at once could fail with `23505` on `pg_class_relname_nsp_index`; a
  running host retried, a `CatchUp` called by you threw. Test: `Hosts_that_prepare_the_same_rollups_at_the_same_time_all_succeed`.

### 23.5 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Queries.Tests` | +16 (`RollupTests`), +1 (`RollupSkillExampleTests`), 1 assertion in `CopyTests` (the ETag after a rename) | the descriptors; add, decommission, move (both sides); a component before its system; retention (`Deleted`) and an erasure's re-fold (`Forget`); a link retargeted and removed (`Where`); a list of vendor ids that drops one (and lists one twice); two runners of the referencing projection; filter, sort, range and set on the rollup columns; a rebuild of the components alone while the links stay current and a link is written mid-rebuild; a rebuild of the links alone; recompute-all when the links become current; stale without the recompute (test hook `SkipDependents`); 503 via `ProjectionPositions`; read-after-write waits for the referencing projection; a page's ETag moves with a rollup; a store without `IReadModels`; the skill's example |
| `Tarol.Queries.Generators.Tests` | +23 | the `rollups` snapshot (a positional and a body count, `Where`, `Collect` of `Id`, of a string over a list reference, of an `int[]` column) and that it compiles without warnings; valid rollups have no diagnostics; TQRY008: 17 cases, an SQL projection, a copy and a rollup on one member; TQRY007: a copy of a rollup |
| `Tarol.Queries.Npgsql.IntegrationTests` | +13 (`RollupTests`) | the same cases in PostgreSQL 17 (Testcontainers): column and `doc` agree, the `(tenant, estate)` index; erasure; list references; filter, sort, range and set answer like the in-memory store; both sides written concurrently; **the lost-update window** (a deferred constraint trigger holds a component's transaction at commit while the system's row is written); a rebuild of each side alone into another schema; recompute-all; stale without the recompute; 503 via `NpgsqlProjectionPositions` |
| `Tarol.Changes.AspNetCore.Tests` | +3 (`RollupEndpointTests`) | `GET /auctions/bid-counts?minBids=1` filtered and sorted by a count over the bids (a per-entity projection) with `Tarol-Read-After`; `GET /auction-bids/{auction}` with the previous `If-None-Match` after a bid is 200 with the new count; the OpenAPI document: the count `integer`/`int32`, the collected ids `array` of `string`/`uuid`, the filter parameter and the sort enum |
| `Tarol.Caching.Tests` | +1 (`RollupCacheTests`) | a list with rollups is read from the store after the referencing projection's batch |
| AOT smoke | +1 each | `Tarol.Queries.AotSmoke` (in memory) and `Tarol.Queries.Npgsql.AotSmoke` (PostgreSQL): a count and collected ids over the listings, sorted / filtered |

Red without the change **[verified]**, each mechanism switched off on its own:

| Switched off | Failing |
|---|---|
| the recompute on a referencing write (in-memory) | 10 of the in-memory `RollupTests` |
| filling the rollups on a rolled-up write (in-memory) | `A_component_added_before_its_system_…`, `Rebuilding_the_referenced_projection_…`, `A_list_of_ids_that_drops_an_id_…` |
| recompute-all on becoming current (in-memory) | `A_referencing_projection_that_becomes_current_recomputes_every_rollup_over_it` |
| the recompute in the Npgsql store (`Touch`) | 10 of the 12 Npgsql `RollupTests` written before the lock test |
| `FillIn` in the Npgsql store | `A_module_added_before_its_estate_…`, `Rebuilding_the_referenced_projection_…`, `A_list_of_ids_that_drops_an_id_…` |
| recompute-all in the Npgsql store | `A_referencing_projection_that_becomes_current_recomputes_every_rollup_over_it` |
| the advisory lock | `An_estate_written_while_a_module_write_is_uncommitted_waits_for_it` (the concurrent test `Both_sides_written_at_the_same_time_…` passed 5 of 5 runs without the lock: it does not prove the lock, the trigger test does) |
| the rollup and copy columns in the page ETag | `A_pages_ETag_changes_with_a_rollup_and_not_without_a_change`, `CopyTests.Renaming_a_system_renames_it_in_every_component_row` |
| no 304 for a row with copies or rollups | `A_row_with_rollups_is_never_not_modified` (304 instead of 200) |
| the cache bypass | `A_list_with_rollups_is_read_from_the_store_every_time` (the stale count 0) |
| waiting for the referencing projection in `WaitFor` | `A_read_after_a_change_waits_for_the_referencing_projection_too` (the HTTP test passed 3 of 3 without it: the bid host is too fast to show the race) |

### 23.6 Skill evaluation checklist (`tarol-queries-rollups`)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| systems with their number of active components, sortable | `[Count<ComponentRow>(nameof(ComponentRow.System), Where = nameof(ComponentRow.IsActive))] [Sort] public int Components { get; init; }`, a new `Version`, `p.Add<SystemRow>().Add<ComponentRow>()` | a `When(Component.Added)` on `SystemRow` (TQRY003); counting in the client; a `long` count (TQRY008); hosting only the systems |
| the frameworks of a system's components | `[Collect<ComponentRow>(nameof(ComponentRow.System), nameof(ComponentRow.Frameworks))] public IReadOnlyList<string> Frameworks` | `List<string>` (TQRY008); expecting duplicates or event order |
| vendors with the systems that list them | `[Count<SystemRow>(nameof(SystemRow.SupportedBy))]`, `[Collect<SystemRow>(nameof(SystemRow.SupportedBy), nameof(SystemRow.Id))]` over an `IReadOnlyList<Guid>` column | a `string` reference; the key `Id` as the reference (TQRY008) |
| the links into and out of a component | two `[Collect<LinkRow>]` (`Target` → `Source`, `Source` → `Target`) | a closure over the links (not offered); a rollup over a rollup (TQRY008) |
| show the system's component count on each component | not a copy of the rollup (TQRY007): show it from the systems list, or count the components with the same `System` | |
| test it without a database | `ProjectionTest<SystemRow>.Create()` (hosts the components) | `new InMemoryReadModelStore<SystemRow>()` (`InvalidOperationException`) |

The skill is a skill of its own (6.4 KB) next to `tarol-queries` (which gains two lines pointing to it): `tarol-queries` is
already over the 8 KB guide (§21.6).

### 23.7 Suppressions and analyzer configuration

None.

### 23.8 Verification (SDK 11.0.100, 2026-12-06) **[verified]**

On `main` 7379b3d plus this change (before the rebase): `dotnet build Tarol.slnx` 0 warnings, 0 errors; `dotnet format Tarol.slnx
--verify-no-changes` exit 0; `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration"`: **2109 of
2109**; with Docker: `Tarol.Queries.Npgsql.IntegrationTests` **69 of 69**, `Tarol.Caching.IntegrationTests` **3 of 3**,
`Tarol.Changes.AspNetCore.IntegrationTests` **3 of 3** (the other integration suites were not run: the change touches neither
their packages nor what they read); `dotnet pack -c Release` + `eng/verify-packages.sh`: OK (`skills/tarol-queries-rollups/SKILL.md`
in the package and in the consumer's `project.assets.json`); `eng/aot-smoke.sh` with `TAROL_PG`: **30 apps**, 0 IL warnings
each, all checks passed. The first commit (in memory) also builds and passes `Tarol.Queries.Tests` on its own. After the
rebase onto `main` c9acfe0 (an audit OpenAPI change): build 0 warnings, format clean, `Tarol.Changes.AspNetCore.Tests` **170 of
170**, `Tarol.Queries.Tests` **111 of 111**.

## 24. Findings over projection rows (Tarol-Language 06, 2026-12-06)

Asked by Tarol Atlas through Tarol-Language (`catalogue/docs/upstream/tarol-language-06-findings.md` in Tarol-Atlas):
findings declared in the model, evaluated by the server, filtered and counted there, typed for clients. Where they are
evaluated was measured and is a proposal for the owner ([architecture/queries.md §11](../architecture/queries.md), FD-1).

### 24.1 Public API

| Package | API | Role |
|---|---|---|
| `Tarol.Queries` | `RangeBound.Above`, `RangeBound.Below` | strict bounds (`>`, `<`): `endOfSupport < today` without an off-by-one day |
| `Tarol.Queries` | `RangeBounds.Operator`, `RangeBounds.Holds` | a bound's SQL operator and its in-memory test (the two stores share them) |
| `Tarol.Queries` | `FindingRule`, `FindingRule<TRow, TAggregate>` | a finding: code, the rule's filters and ranges (`select(clock, query)`), the item's id, severity and message values per row |
| `Tarol.Queries` | `FindingRegistry` (`Add`, `Rules`, `TimeZone`, `MaxFindings`), `QueriesTarolBuilderExtensions.AddFindings` | the application's findings |
| `Tarol.Queries` | `IFindings`, `Findings`, `FindingsQuery`, `FindingsPage`, `Finding`, `FindingSeverity`, `FindingClock`, `FindingValues`, `IFindingAccess` | reading them |
| `Tarol.Queries` | `FindingAccess.All` | every finding, unscoped: for tests and jobs that run inside the process, never for a caller |
| `Tarol.Queries` | `ProjectionTest<TRow>.Findings(rules)` | the findings of a test's rows (generated model tests: `then finding … on … at …`) |
| `Tarol.Changes.AspNetCore` | `FindingsEndpoints.MapTarolFindings`, `IFindingScope<TAggregate>` | `GET /findings`, and "only my own" for a role whose read grant has a condition |

### 24.2 Behaviour

* `IFindings.List` runs, per rule the filters keep (code, aggregate) and the caller may read (`IFindingAccess`: `null` =
  none), one list query: the tenant, `id` (a set filter on the row id), the caller's scope, **then** the rule's own filters,
  sets and ranges (added, never replacing: see 24.3). It pages through the store (200 a page), maps rows to `Finding`s,
  filters severities, sorts by severity (Error, Warning, Info), aggregate, code, id, and answers a page by offset; the cursor
  (`next` / `after`) encodes the offset bound to the filters and the day (another filter's cursor is a 400 `after`).
* More than `MaxFindings` (10,000) in one request: 400 `Findings.TooMany` on field `code`.
* `FindingsPage.Position` is the lowest checkpoint read; `State` is `Building` while any rule's projection builds (503 +
  `Retry-After`, `Projection.Building`). `WaitFor` waits for every rule's projection (`Tarol-Read-After`).
* ETag: FNV-1a over the page's codes, severities, ids and values, the cursor and the total (stable across processes).
* `MapTarolFindings`: an authenticated caller (401), the tenant from the edge, `today` from the app's `TimeProvider` in
  `FindingRegistry.TimeZone`; `Read<T>` per aggregate (`CheckList<T>`), then `IFindingScope<T>` if registered; query keys
  `code`, `severity`, `aggregate` (repeatable, checked against the registry: 400 `Format`), `id`, `after`, `limit`, `offset`,
  `count`. OpenAPI: `x-tarol-kind: list`, the item schema `{code, severity, aggregate, id, values}` with `code`, `severity`
  and `aggregate` as enums and `values` as a string map.
* `MapTarolFindings` needs `FindingRegistry` (`AddFindings`) at map time and resolves the read stores per request, as a list
  does: a host that only writes its OpenAPI document (no `IReadModels`) maps it.
* Unchanged: a `RangeFilter` with `AtLeast` / `AtMost` answers and hashes its cursor as before.

### 24.3 Tests **[verified]**

| Project | Tests | What |
|---|---|---|
| `Tarol.Queries.Tests` | +9 (`FindingTests`) | `ProjectionTest.Findings` with `FindingAccess.All`; appears after the causing event, goes after the resolving one; changes with `today` only (no row written); a scope and no access hide rows; order and every filter; cursor, count, a foreign cursor, a bad limit, a stable ETag; `MaxFindings`; kebab-case and duplicate codes; strict bounds and `FindingClock.At` across midnight in Berlin |
| `Tarol.Queries.Npgsql.IntegrationTests` | +5 (`FindingTests`) | the same three behaviours on PostgreSQL; five days answered like the in-memory store; strict bounds in SQL; the measurement (opt-in) |
| `Tarol.Changes.AspNetCore.Tests` | +5 (`FindingEndpointTests`) | mapping without read stores, and its error without `AddFindings`; read-after, ETag and 304, a close resolves; bidder, reader with a scope, no `Read<Auction>`, another tenant, 401; filters and four field errors at once; the OpenAPI enums |

Red when broken **[verified]**:
* The first version let a rule's `q with { Filters = … }` **replace** the caller's scope: `Read_access_hides_the_findings_of_rows_the_caller_may_not_read`
  failed (`bob's` listed to a caller scoped to `ada`). Fixed by adding the rule's filters to the scoped query.
* Mapping through `IFindings` (which needs `IReadModels`): `Mapping_needs_the_rules_and_not_the_read_stores` fails ("needs
  AddFindings"), and the Tarol-Language rentals host fails at startup.
* `RangeBound.Below` evaluated as `<=` (and `<=` in SQL): 4 of 8 in-memory tests and 2 of 5 Npgsql tests fail.

### 24.4 Skill evaluation checklist (`tarol-findings`)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| certificates expiring within 30 days, warning for manual renewal | a `bool` column + `AtLeast`/`AtMost` on `c.Today`; severity function | a `bool` member computed with the clock; a nightly job |
| a component of a retired system | `[From<SystemRow>]` copy of the state, a computed `bool` | joining in the client; reading the system in a `When` |
| only the findings of a rider's own rentals | `IFindingScope<Rental>` with `ListScope.Where("rider", sub)` | a row rule (does not run on lists); `ListScope.All` when the caller may see none |
| a system's page lists its findings | `GET /findings?id=…` | a second evaluation in the view |

### 24.5 Suppressions

None.

### 24.6 Verification (SDK 11.0.100, 2026-12-06)

* `dotnet build Tarol.slnx`: 0 warnings, 0 errors. `dotnet format Tarol.slnx --verify-no-changes`: clean.
* `dotnet test --solution Tarol.slnx` (Docker, PostgreSQL 17 in Testcontainers): 2,573 tests, 0 failed. The three OpenAPI
  generator snapshots changed by `FindingSchema` only and were accepted after review.
* `eng/aot-smoke.sh`: all checks passed, 0 IL warnings.
* The measurement: `TAROL_MEASURE=1 dotnet test --project tests/Queries/Tarol.Queries.Npgsql.IntegrationTests -- --filter-method "*Measure*"`.

## 25. Projection observers (Tarol-Language N-10, 2026-12-08)

The UI push of findings needs to know when a projection wrote rows; the step is described with its other half in
[messaging.md §34](messaging.md#34-findings-changed-the-ui-hears-of-a-new-finding-at-once-tarol-language-n-10-thermosphere-gap-48-2026-12-08).

* **New** `IProjectionObserver.Written(ProjectionWritten)`, `ProjectionWritten(Projection, Version, Tenants, Position, State)`,
  `ProjectionHost.Observers { get; init; }`, `FindingRule.Reads`.
* **Behaviour**: `AddProjections` gives each host (row and SQL) the observers in DI. After the checkpoint moved, a written
  batch that changed rows tells them the tenants of those rows (a row host: changed and copy-refreshed rows; an SQL host: the
  batch's events' tenants when it reported rows). A throwing observer is logged (12012); the projection goes on. No
  observers, no change. Tests: `ProjectionObserverTests` (5).

## 26. Max and min rollups (Tarol Atlas D-21, Tarol-Language upstream suggestion 36, 2026-12-14)

Tarol Atlas lets each process rate its own protection need (`ProtectionLevel`: Public, Internal, Restricted, HighSecurity;
`ProtectionNeed` per confidentiality, integrity and availability). Its needs lists copy those ratings from the process
(`[From]`, §21). A space or application must show the **highest** rating of the processes that need it. Today the browser
computes it (`ui/src/lib/protection.ts`), so the Spaces and Applications lists can neither filter by it nor page through it on
the server. Tarol-Language's N-23 names the gap: "sums, minimums, maximums and closures are not in Tarol-Net".

### 26.1 Design

`[Max<TFrom>(reference, member)]` and `[Min<TFrom>(reference, member)]` are two more rollups next to `[Count]` and `[Collect]`
(§23), built on the same machinery. Nothing about when a rollup is written changes: the three rules of §23.1 (a referencing
write recomputes the rows it referenced before and after, a rolled-up write computes from the referencing table, the batch
that makes the referencing projection current recomputes all), the advisory lock, the 503 while the referencing projection
builds, and read-your-writes all apply unchanged. Only the value is new:

* **The value.** Among the referencing rows of the same tenant whose reference holds the row's id and whose `Where` column is
  `true`, the highest (lowest) non-null value of `member`. With no such value the member is **`null`**. The member is
  therefore `T?`; a non-nullable member is TQRY008, so "no row" can never read as the first enum member or 0.
* **Orderable types.** An enum, `short`, `int`, `long`, `decimal`, `DateOnly`, `DateTimeOffset`, `string`. The source column
  is `T` or `T?` of the same type, a scalar (no arrays, not `Id`).
  * **Enums are ordered by declaration.** The store keeps an enum as its number, and PostgreSQL's `max` compares numbers.
    So the generator requires the numbers to rise in declaration order (TQRY008 "the values of … do not rise in declaration
    order"). Then the number order is the declaration order, and both stores need no mapping table.
  * **`string`** is cheap: text columns are `COLLATE "C"` and the in-memory store compares ordinally (§3). It is offered.
  * **Not offered:** `double` (PostgreSQL orders `NaN` above every number; .NET puts it below), `TimeOnly`, `bool`,
    `Guid` (no meaning as a maximum). These are refused rather than given a value that differs between the stores.
* **`Where` over a copied column works**, as for `[Count]`. A process re-rated, or taken out of scope, re-copies into its
  needs (§21). That re-fill is a write of the needs projection, which compares the old and new `member` and `Where` values
  (`RollupDependent.Touched`) and recomputes the spaces. §23.2 claimed this "[verified by reading]" with no test. It is
  now tested in memory and in PostgreSQL, for both the maximised column and the filter.
* **Computation.** In memory: the distinct candidate values are gathered as for `[Collect]` and `Apply` keeps the extreme
  (`ColumnValues.Compare`, the store's order). In PostgreSQL: `SELECT tenant, ref, max(col) … WHERE … AND col IS NOT NULL
  GROUP BY 1, 2`, one value per key. `Apply` then picks it from a set of one. A `timestamptz` is read as `DateTimeOffset`
  (Npgsql 11's `GetValue` gives a `DateTime`). A `date` is read as `DateOnly`, which `GetValue` already gives.
* **Descriptor.** `ProjectionMax<TRow, TFrom, TValue>` / `ProjectionMin<…>`, where `TValue` is the member's nullable type. The
  generated `value` delegate converts the stored form, for example `static v => (global::Ns.ProtectionLevel)(int)v`. No
  reflection.

### 26.2 Deliberate limits and follow-ups (not built)

* **A max or min cannot be `[Sort]`.** Sort members are non-nullable (TQRY004), because the keyset cursor compares
  `(column, id) > ($1, $2)`, which is `NULL` for a `NULL` column. The member is nullable by requirement, so it filters and
  ranges but does not sort. A follow-up "nullable `[Sort]`" step would need four things:
  * `NULLS LAST` ascending and `NULLS FIRST` descending. That is PostgreSQL's default, and `ColumnValues.Compare` already
    puts `null` last.
  * A keyset predicate split on `IS NULL`.
  * A null marker in the cursor. Today an empty `string` value and "no value" share the empty text.
  * Tests in both stores.

  It changes cursors and the TQRY004 contract, so it is a step of its own. Tarol-Language's `sort` on a `max` column waits
  for it.
* **Transitive rollup over a hierarchy (asked, not built).** Atlas wants a space to show the highest rating of its own needs
  **and** of every space inside it (`Space.parent`, recursively). A proposal for a later step:
  * **Declaration.** `[Max<NeedRow>(nameof(NeedRow.Space), nameof(NeedRow.ProcessProtection), Where = …, Within = nameof(SpaceRow.Parent))]`:
    the referencing rows of this row or of any row below it through `Parent` (a `Guid?` column of `TRow` itself).
  * **Value.** PostgreSQL: a recursive CTE from the row down through `parent`, joined to the referencing table, with
    `max(…)`. In memory: a walk over the row's own store. A cycle stops at the first repeated id, and the generator cannot
    rule cycles out.
  * **Invariant.** Today a referencing write recomputes the rows it referenced. With `Within` it must recompute those rows
    **and all their ancestors**: one need changes every space above it. A **re-parenting** of a space (a write of `TRow`
    itself) must recompute its old and new ancestor chains, because `TRow` becomes a dependent of itself. This is new: rule 2
    today computes only the written rows.
  * **Cost.** One recursive query per touched chain, at most the depth of the tree. Atlas's trees are a few levels deep.
  * **Why not now.** A row that depends on its own projection's other rows breaks the one-level `WaitForSources` and the
    "rollup over a rollup is TQRY008" rule. Both need rethinking.

  Recommendation: build `Within` as its own step once Atlas confirms that filtering or sorting by the subtree value is needed in a list. For a
  detail page, a query endpoint that walks the tree is enough.

  **Built in §27** (2026-12-15) for a max or min, with `WithinWhere`; the self-dependency is solved by registering the
  hierarchy as a dependent of its own projection, so the one-level wait and the TQRY008 rule stay as they are.

### 26.3 Public API (all additions)

| Package | API | Role |
|---|---|---|
| `Tarol.Queries` | `MaxAttribute<TFrom>(reference, member)`, `MinAttribute<TFrom>(reference, member)` (`Reference`, `Member`, `Where`) | declare a max or min |
| | `RollupKind.Max`, `RollupKind.Min` | the descriptor's kind |
| | `ProjectionMax<TRow, TFrom, TValue>`, `ProjectionMin<TRow, TFrom, TValue>` (constructor, `Apply`) | the generated descriptors |
| generator | TQRY008 covers `[Max]`/`[Min]`; TQRY007's message names them | |

### 26.4 Behaviour changes

* `RollupKind` has two more members: a `switch` over it without a default now misses them (no code in the repository did).
* `RollupValues` may hold `decimal`, `DateOnly` and `DateTimeOffset` values (documented; no signature changed).
* The Npgsql store reads a `Max`/`Min` value with `GetFieldValue<DateOnly>` / `<DateTimeOffset>` for `date` / `timestamptz`.
  Count and collect read as before.
* Unchanged: every existing rollup, copy and row.

### 26.5 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Queries.Tests` | +10 (`MaxMinTests`), +1 (`RollupSkillExampleTests.The_skill_max_example_runs`) | the descriptors (kind, columns, nullable column types); a room nothing needs is `null` in every max/min; add, re-rate upstream (a copied column), retire (stops matching `Where`), move (both rooms); a process scoped out (a `Where` over a copied column); the enum by declaration, not by name; a need before its room; retention; filter (value and `null`) and range on the max; a rebuild of the rooms alone and of the needs alone equal the incremental rows; the skill's example |
| `Tarol.Queries.Generators.Tests` | +18 | the `rollups` snapshot gains a max of an enum (with `Where`), a min of a nullable `DateOnly` over a list reference, a max of a `decimal` and of a `string?`; every orderable type without diagnostics; TQRY008 for a list, `bool`, `Guid`, `double`, `TimeOnly`, `Id`, an enum whose numbers fall, a non-nullable member (enum, `int`, `string`), a type mismatch, a missing member, a rollup source, a non-bool `Where`, a non-reference; TQRY007 for a copy of a max |
| `Tarol.Queries.Npgsql.IntegrationTests` | +6 (`MaxMinTests`) | PostgreSQL 17 (Testcontainers): column and `doc` agree, `NULL` columns for an empty bay; add, re-rate upstream, scope out (copied `Where`), retire, move; a claim before its bay with the enum by declaration; erasure; filter and range in SQL; a rebuild of the bays alone and of the claims alone into another schema equal the incremental rows |
| AOT smoke | +1 each | `Tarol.Queries.AotSmoke` (in memory) and `Tarol.Queries.Npgsql.AotSmoke` (PostgreSQL): the largest enum and the shortest title over the listings, `null` for none, filtered; 0 IL warnings |

Red without the change **[verified]**, each switched off on its own:

| Switched off | Failing |
|---|---|
| the in-memory max ignores `Where` | `Adding_rerating_retiring_and_moving_…`, `A_process_taken_out_of_scope_…` |
| the SQL max ignores `Where` | Npgsql `Adding_rerating_retiring_and_moving_claims_…` |
| a max takes the lowest | 4 of the in-memory `MaxMinTests` (incl. `The_enum_orders_by_declaration_not_by_name`) |
| "none" gives the first enum member / 0 | `A_room_nothing_needs_has_no_value_never_a_default_member` and 3 more |
| a changed max column does not recompute (a re-rated process) | `Adding_rerating_retiring_and_moving_…` |
| `timestamptz` read with `GetValue` | 2 Npgsql `MaxMinTests` (`InvalidCastException`) |
| the generator's enum-order check | `TQRY008_a_max_or_min_the_store_cannot_keep` (Shuffled) |

Not red: reading `date` with `GetValue`. Npgsql 11 already gives a `DateOnly`; the explicit read stays as a guard.

### 26.6 Skill evaluation checklist (`tarol-queries-rollups`)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| a space shows the highest protection level of its active needs | `[Max<NeedRow>(nameof(NeedRow.Space), nameof(NeedRow.ProcessProtection), Where = nameof(NeedRow.IsActive))] public ProtectionLevel? Protection`, the level copied into the need with `[From<ProcessRow>]` | a non-nullable member (TQRY008); computing it in the client; a `When(Process.Rated)` on the space row (TQRY003) |
| the next review date of a space | `[Min<NeedRow>(…, nameof(NeedRow.Review))] public DateOnly? NextReview` | `DateTime` (no column) |
| spaces at least Restricted | `new RangeFilter("protection", RangeBound.AtLeast, ProtectionLevel.Restricted)` | `[Sort]` on the max (TQRY004) |
| an enum declared `{ High = 3, Low = 1 }` | reorder it so its numbers rise | expecting name or declaration order without that (TQRY008) |

The skill grows to 8.1 KB (the guide is ≈ 8 KB): one rule, one example, two mistakes.

### 26.7 Suppressions and analyzer configuration

None.

### 26.8 Verification (SDK 11.0.101, 2026-12-14) **[verified]**

* `dotnet build Tarol.slnx`: 0 warnings, 0 errors. `dotnet format Tarol.slnx --verify-no-changes`: clean.
* `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration"`: 2,240 tests, 0 failed (the generator
  tests 97, the in-memory max/min tests 10). The two `rollups` generator snapshots changed by the new members only and were
  accepted after review.
* Integration tests with Docker (PostgreSQL in Testcontainers): `Tarol.Queries.Npgsql.IntegrationTests` 80/80 (the new
  `MaxMinTests` 6), Caching 3/3, Changes.AspNetCore 3/3.
* `dotnet pack Tarol.slnx -c Release` and `eng/verify-packages.sh`: OK; the skill is in the package.
* `eng/aot-smoke.sh` with `TAROL_PG` set: all 30 apps published with Native AOT, 0 IL warnings, all checks passed (the
  new max/min checks in `Tarol.Queries.AotSmoke` and `Tarol.Queries.Npgsql.AotSmoke` included).
* Every new check was broken once on purpose and failed as §26.5 lists.

## 27. A max or min within a hierarchy (Tarol Atlas upstream suggestion 45, 2026-12-15)

Tarol Atlas computes what a space or technical system **earns** in the browser (`ui/src/lib/protection.ts`, about 300 lines,
over pages of 200 rows, so wrong past 200 rows), because a `[Max]` follows one reference (§26.2 "transitive rollup … asked,
not built"; Tarol-Language D-59 "not chosen"). Atlas suggestion 45 names three shapes:

1. **a hierarchy**: a space earns the highest level of the active spaces inside it (`Space.parent`, recursively); a technical
   system the highest C/I/A of its parts in use (`TechnicalSystem.parent`, recursively);
2. **a second reference**: a space earns the needs of its *type* by an active process whose sites include the space's site;
3. **a chain**: a host earns from the systems of the applications and data stores on it (a list of hosts on the component),
   and from the hosts running on it (`Host.runsOn`, recursively).

This step builds (1). (2) and (3) are assessed in §27.7; neither is built.

### 27.1 Design

`Within` and `WithinWhere` on `[Max]` and `[Min]`:

```csharp
[Projection("spaces", Version = 3)]
public sealed partial record SpaceRow(Guid Id, string Name, Guid? Parent, bool IsActive)
{
    [Max<NeedRow>(nameof(NeedRow.Space), nameof(NeedRow.ProcessProtection), Where = nameof(NeedRow.IsActive),
        Within = nameof(Parent), WithinWhere = nameof(IsActive))]
    public ProtectionLevel? Protection { get; init; }
}
```

* **The value.** The highest (lowest) non-null `member` among the referencing rows (same tenant, `Where` true) of the row
  itself **and of every row below it**: a row `c` is below `r` when `c.Parent = r.Id` or `c.Parent` is a row below `r`. With
  `WithinWhere`, a row below is entered (with the rows below it) only where that `bool` column is true. The row itself always
  counts, whatever its own `WithinWhere`: Atlas shows a retired space's own level on its page, and lists filter by state anyway.
* **Loops.** The model has no cycle check (Atlas D-20, Tarol-Language 43), so a loop must end. Every walk keeps the rows it
  has seen: in memory a `HashSet`, in PostgreSQL `WITH RECURSIVE … UNION` (not `UNION ALL`), which drops a row already
  produced, so a walk over `(tenant, root, id)` is finite. In a loop every row is below every other, so each earns the loop's
  highest value. A row naming itself as its parent changes nothing.
* **Only max and min.** A count or a collection within a hierarchy is the same walk but was not asked; the descriptor's
  `Register` refuses it (`InvalidOperationException`) and the attributes do not offer `Within`.
* **`Within` and `WithinWhere` are this row's own columns** (`Guid`/`Guid?` and non-nullable `bool`), not a copy and not a
  rollup (TQRY008), so every change to them is a write of this projection.

**The invariant.** A rollup within a hierarchy is a function of the referencing table **and of this projection's own table**.
The three rules of §23.1 keep the referencing side. The new part:

1. **A row's ancestors are recomputed with it.** Every recompute of a set of rows (the stores' `RecomputeIn` /
   `IInMemoryRollups.Recompute`) first adds the rows above them (`ProjectionRollups<TRow>.Above`, an upward walk through the
   parent column while the row may be entered). So a need written deep down recomputes its space and every space above.
2. **This projection is a dependent of itself.** `ProjectionRollups<TRow>.Register()` registers a `RollupHierarchy<TRow>` at
   `ProjectionRollups<TRow>.Dependents` when a rollup has `Within`. Its `Touched` gives, for a row whose parent or
   `WithinWhere` changed, or that was created or removed, its parent **before and after**; rule 1 adds their ancestors. All the
   existing write paths (a batch, a re-fold, an erasure, retention, a copy re-fill) already call `Touch` for every dependent in
   the writing transaction, so a move recomputes the old and the new chain with no new path. A batch that writes a parent and its
   children together is right because `Touch` runs after the batch's rows are stored.

   That the union of the old and new parents' chains in the *new* hierarchy covers every row whose value can change, also when
   one batch moves several rows of one chain, follows by induction over the moved edges on a path: the nearest moved edge's
   old (or new) parent is touched, and the walk up from it reaches the row. Tested by the rebuilds below, in one-event and large batches.
3. Rule 3 of §23.1 (the batch that makes a projection current recomputes all its dependents) now also recomputes every row of
   this projection when **it** becomes current, which a rebuild of it needs.

**Concurrency.** Unchanged: the rollup lock of §23.1 is per rolled-up table, and the hierarchy's dependent is that same table,
so a write of either side serializes on it.

**PostgreSQL.**

* The value: `WITH RECURSIVE w(tenant, root, id) AS (SELECT k.tenant, k.id, k.id FROM unnest($1, $2) AS k(tenant, id) UNION
  SELECT w.tenant, w.root, t.id FROM w JOIN <table> t ON t.tenant = w.tenant AND t.parent = w.id [AND t.is_active])
  SELECT w.tenant, w.root, max(c.<of>) FROM w JOIN <from> c ON c.tenant = w.tenant AND c.<ref> = w.id WHERE … GROUP BY 1, 2`
  (a list reference: `c.<ref> @> ARRAY[w.id]`, the GIN index).
* The ancestors: `WITH RECURSIVE a(tenant, id) AS (SELECT * FROM unnest($1, $2) UNION SELECT t.tenant, t.parent FROM a JOIN
  <table> t ON t.tenant = a.tenant AND t.id = a.id WHERE t.parent IS NOT NULL [AND t.is_active]) SELECT tenant, id FROM a`.
* An index `rm_<name>_v<n>_within_<parent>` on `(tenant, parent)` of the row's own table, created with the table.
* **Cost.** One recursive query per rollup per recompute. The walk above starts at every row of the chain at once, so its cost is
  the sum of the subtrees: quadratic in the depth. §32 replaced it.

**What was chosen against.** (a) A closure table (every ancestor–descendant pair as rows): a second table to keep in step on
every move, for trees of a few levels. (b) Computing at query time: no stored column to filter by, and the in-memory store would
need a query engine. (c) Recomputing every row of the projection on each write: right, but a cost per write of the whole table.

### 27.2 Public API (all additions)

| Package | API | Role |
|---|---|---|
| `Tarol.Queries` | `MaxAttribute<TFrom>.Within`, `.WithinWhere`, `MinAttribute<TFrom>.Within`, `.WithinWhere` | declare the hierarchy |
| | `ProjectionRollup<TRow>.Within`, `.WithinWhere` (`init`), `.WithinColumn`, `.WithinWhereColumn` | the descriptor's hierarchy (generated: `new ProjectionMax<…>(…) { Within = "Parent", WithinWhere = "IsActive" }`) |
| | `ProjectionRollups<TRow>.Hierarchies`, `ProjectionRollups<TRow>.Above(keys, find)` | for a store: the hierarchies and the rows above a set of rows |
| generator | TQRY008 covers `Within` and `WithinWhere` | |

### 27.3 Behaviour changes

* A row with a rollup within a hierarchy is a rollup dependent of its own projection: its writes take the Npgsql path of a
  projection with dependents (§23.4: the previous rows read `FOR UPDATE`, the checkpoint's state `FOR UPDATE`, `Replace`,
  `Remove`, `RemoveStreams` in one transaction with the recompute).
* Its Npgsql table gets the index `rm_<name>_v<n>_within_<parent>` when it is prepared.
* `NpgsqlReadModelStore` builds the `(tenant, reference)` index name of §23 with a helper now; the names are the same.
* Unchanged: every rollup without `Within`, its SQL and its writes (`AboveIn` / `Above` return the keys as they are when no
  rollup has `Within`).

### 27.4 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Queries.Tests` | +14 (`WithinTests`), 1 assertion in `RollupSkillExampleTests` | the descriptors and `Hierarchies`; four levels deep, with `Own` (no `Within`) unchanged; a need re-rated, moved to another branch and closed (every row above); a zone moved, and moved to the top (old and new chain); a zone retired (`WithinWhere`: not entered; the row itself still counts; `NextDue` without `WithinWhere` keeps it); a loop of two and a row inside itself, then the loop broken; a zone written before its parent; a list reference below; a row removed (retention); filter and range on the value; rebuilds of the zones alone and of the needs alone in batches of 1 and 1000 against a history with a move, a retirement, a loop of three and moved and closed needs |
| `Tarol.Queries.Generators.Tests` | +12 | the `rollups` snapshot gains a max within a hierarchy with `WithinWhere` and a min over a list reference within one; no diagnostics for `Guid?` and `Guid` parents and a computed `WithinWhere`; TQRY008: `WithinWhere` without `Within`, a missing member, a `string`, a list, `Id`, a copy and a rollup as `Within`, a non-bool, missing and copied `WithinWhere` |
| `Tarol.Queries.Npgsql.IntegrationTests` | +11 (`WithinTests`) | PostgreSQL 17 (Testcontainers): column and `doc` agree, the index exists; the cases of the in-memory tests (deep re-rate, move and close; a deck moved and retired; a loop; a deck before its parent with a list reference; a row removed; filter and range in SQL); rebuilds of either side alone into another schema in batches of 1 and 1000 |
| AOT smoke | +1 each | `Tarol.Queries.AotSmoke` (in memory) and `Tarol.Queries.Npgsql.AotSmoke` (PostgreSQL): a house's largest lot within the houses inside it; 0 IL warnings |

Red when broken **[verified]**, each switched off on its own:

| Switched off | Failing |
|---|---|
| the self-dependent (`RollupHierarchy` not registered) | 11 of 14 in-memory `WithinTests` |
| the ancestors in memory (`Above` returns the keys) | 8 of 14 in-memory `WithinTests` (deep re-rate, moves, retirement, removal, the four rebuilds) |
| `WithinWhere` ignored by the walk down (in memory) | `A_retired_zone_no_longer_lends_its_level_…` |
| the loop guard of the walk down (in memory) | `A_loop_in_the_hierarchy_…` fails after 48 s (memory), the run hangs |
| the loop guard of the walk up (in memory) | the run hangs (stopped by a 90 s timeout) |
| `Within` ignored in SQL | 8 of 11 Npgsql `WithinTests` |
| the ancestors in SQL (`AboveIn` returns the keys) | 7 of 11 Npgsql `WithinTests` |
| `WithinWhere` ignored in SQL | `Moving_and_retiring_a_deck_…` |
| `UNION ALL` in the walk down (SQL) | `A_loop_in_the_hierarchy_ends_in_SQL` (the command timeout, 30 s) |
| `UNION ALL` in the walk up (SQL) | the run hangs (stopped by a 150 s timeout) |
| the generator's copy check, `WithinWhere` without `Within` | the two `TQRY008_a_hierarchy_the_store_cannot_follow` cases |

Not red, by design: ignoring `WithinWhere` on the walk **up** only recomputes more rows than needed (their values do not change).

### 27.5 Skill evaluation checklist (`tarol-queries-rollups`)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| a space shows the highest level of its active needs and of the active spaces inside it | `[Max<NeedRow>(…, Where = nameof(NeedRow.IsActive), Within = nameof(Parent), WithinWhere = nameof(IsActive))] public ProtectionLevel? Protection` | computing it in the client; a `[From]` copy of the parent's value (TQRY007); a count `Within` (not offered) |
| a system shows the highest C, I and A of its parts | three `[Max<SystemNeedRow>(…, Within = nameof(Parent))]` | a rollup over its own rows (`[Max<SystemRow>]` inside `SystemRow`, TQRY008) |
| the hierarchy may contain a loop | nothing: the walk ends | a guard in the application |

The skill grows to 8.9 KB (the guide is ≈ 8 KB): one rule, one example member, one mistake row, one line on how it stays right.

### 27.6 Suppressions and analyzer configuration

None.

### 27.7 Not built: a second reference and a chain (assessed)

Built since in §29 (Tarol Atlas 55): `On`/`AndReference`/`AndOn` for (2), a rollup over a rollup for (3). The assessment as it was:

**(2) A second reference: a space earns the needs of its type by an active process at its site.** The type need's row
(`SpaceTypeNeedRow`: `SpaceType`, a copied list of the process's sites, a copied "process active") is matched to a space by two of
the **space's** columns, `Type` and `Site`, not by its id. A sound design:

* `On = nameof(SpaceRow.Type)`: the reference matches this row's column instead of its id; and a second pair
  (`AndReference = nameof(SpaceTypeNeedRow.Sites)`, `AndOn = nameof(SpaceRow.Site)`) for "the list holds the site".
* Rule 2 (a write of the space) holds unchanged: the value depends on the row's own columns and the referencing table.
* Rule 1 changes: a type need's write touches **values** (`(tenant, type)`), not rows; the store resolves them with
  `WHERE (tenant, type) IN …` (an index on `(tenant, type)`). One need of a type touches every space of that type.
* With `Within` it joins the walk's rows to their columns: `JOIN spaces m ON m.id = w.id JOIN type_needs c ON c.space_type =
  m.type AND m.site = ANY(c.sites)`.
* Atlas then needs **one** filterable column, the higher of the two rollups. A computed member over two rollup members
  (`public ProtectionLevel? Earned => Max(Protection, TypeProtection)`) is written from the row after the rollups are applied,
  so it may already work **[unverified]**; it needs a test before anyone relies on it.

Not built here: it is a new kind of reference (by value) with its own touched-set path in both stores, generator checks and
tests, a step of its own. Recommendation: build it as the next step, with the computed member tested.

**(3) A chain: a host earns from the systems on it.** A host's value is the maximum over the applications and data stores
listing the host of their **system's earned value** (itself a rollup within `TechnicalSystem.parent`), and over the hosts
running on it (`Within = nameof(HostRow.RunsOn)`, which this step offers). The first part is a **rollup over a rollup**, which
TQRY008 refuses today, for two reasons that hold:

* A rollup recompute is a write of the rolled-up table, but it does **not** call `Touch` for that table's own dependents, so a
  rollup over it would go stale. Making `RecomputeIn` touch recursively is the core of it, and then:
  * the rollup lock must cover the **transitive** dependents' tables, taken up front in name order (deadlock freedom);
  * `Checkpoint` (503) and `WaitForSources` (read-your-writes) must follow the chain, not one level;
  * rule 3 must cascade; and a cycle of rollups (A over B over A) must be refused when registered.
* Atlas's "a part nothing needs is covered by its whole" (`covering` in `protection.ts`) is not a maximum: it is the first
  ancestor with a value. It would need a rollup kind of its own ("nearest above"), or Atlas keeps that rule.

A `by` through a copied reference (the system's earned value copied into the application) is a `[From]` copy of a rollup,
TQRY007, for the same reason: the copying projection hears of a change only through the referenced aggregate's events.

Not built: the transitive registry changes the lock, wait and 503 contracts of §23 for every rollup, which needs its own
design review. Recommendation: after (2), and only if Atlas confirms that hosts must be filtered by what they earn in a list
(the Protection needs page can read the systems' and hosts' rows and take the maximum of one host's few components).

### 27.8 Verification (SDK 11.0.101, 2026-12-15) **[verified]**

* `dotnet build Tarol.slnx`: 0 warnings, 0 errors. `dotnet format Tarol.slnx --verify-no-changes`: clean.
* `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration"`: 2,265 tests, 0 failed (`Tarol.Queries.Tests`
  150, `Tarol.Queries.Generators.Tests` 108). The `rollups` generator snapshot changed by the two new members only and was
  accepted after review.
* `Tarol.Queries.Npgsql.IntegrationTests` 91/91 (PostgreSQL 17 in Testcontainers; the image pulled from `mirror.gcr.io`, Docker
  Hub answered 429).
* `eng/aot-smoke.sh` for the two queries smoke apps with `TAROL_PG`: 0 IL warnings, all checks passed.
* `dotnet pack Tarol.slnx -c Release` and `eng/verify-packages.sh`: OK; the skill is in the package.
* Not run: the other integration suites (Caching, Changes.AspNetCore): the change touches neither their packages nor what
  they read, beyond the queries packages whose own integration suite ran.
* Tarol-Language (branch `claude/rollup-within`, D-60) generates `within parent [where …]` and its example builds and passes
  its tests against this branch packed into a local feed (`eng/verify-net.sh examples/rentals <feed>`).
* Every new check was broken once on purpose and failed as §27.4 lists.

## 28. Facet counts: a list's figures without its rows (Tarol Atlas, Tarol-Svelte suggestion 47, 2026-12-15)

Tarol Atlas's overview (`ui/src/lib/Overview.svelte`, `overview.ts`, `context.ts`, `leadership.ts`) reads one page of up to
200 rows of about 25 lists only to count them: open sites per site category (a list column), requirements in force per
source, active processes per kind, policies in force, drafts, open objectives. Past 200 rows its figures are wrong
**[verified by reading]** (`overview()` filters the page it was given). Atlas filed it as Tarol-Svelte suggestion 47: "a list's
facet counts (`?facets=state,kind` → counts per value)".

### 28.1 Design

* **The store counts.** `ListQuery.Facets` names columns (by column name or member); `Page<T>.Facets` answers one `Facet`
  per column, in the query's order: `Values` (`FacetCount(Value, Count)`) and `Capped`. The query's filters, sets and ranges
  apply, so a list scope (TN-6) limits the counts to the rows the caller may read; the cursor, offset, limit and sort do not.
  A page with `Limit = 1` is the cheapest way to ask.
* **Which columns.** An id (`uuid`), a text, a boolean or an integer column (an enum is stored as its number), or an array of
  those, counted **per element**, a row once however often its array holds a value. A `null` of a nullable column is a value
  of its own (Atlas's "without category"); an empty array adds nothing. Other types (`numeric`, `double`, dates, times) are an
  `ArgumentException`: a count per amount or instant is no figure, and `double`'s `NaN` would differ between the stores (§26).
* **Order and cap.** The most frequent first, equal counts by value (`ColumnValues.Compare`, null last: the same order in both
  stores, text ordinal as `COLLATE "C"`). At most `ListQuery.MaxFacetValues` (500) values per facet; `Capped` says more
  exist. At most `ListQuery.MaxFacets` (8) facets per query (`Invalid` `facets` otherwise).
* **In PostgreSQL** each facet is one more command in the page's batch (one round trip): `GROUP BY` the column under the
  page's `WHERE`, or for an array `unnest` over `SELECT DISTINCT id, v`, `ORDER BY count(*) DESC, v`, `LIMIT 501`. The values
  are read with the typed getters. No new index: the counts read the rows the filters select, like `Count`.
* **Caching.** The page's ETag covers the counts (`Cursor.ETag(rows, next, total, facets)`): a row on another page that
  changes a count changes the tag. Without facets the tag is the one of before. `PageKey` adds `g<column>;` per facet, so a
  page with counts never answers a request without them. While adding this, `PageKey` was found to leave the **range filters**
  out of the key, so a ranged and an unranged list shared a cached page: fixed in its own commit (caching.md §20).
* **Over HTTP** the facets of a generated list are its **own query-string filters** of an enum, a `bool?` or a `Guid?`
  (and set filters over them, `Guid[]?` or an enum list, per element): `?facets=state,categories` or the key repeated. A
  facet reads like the filter it counts, so a client turns a value straight into a filter, and a column that is not a filter
  is no facet (the list's author decides what may be counted). Text filters are no facets (unbounded). The answer adds
  `"facets": { "state": [{ "value": "Open", "count": 4 }, …] }` (an enum by its member's name, an id as a UUID, a boolean as
  `true`/`false`, `null` for the rows without one) and `"facetsCapped": [names]`. An unknown name is 400 `facets: Unknown`; a
  list without such a filter refuses the key as an unknown key, as before.
* **OpenAPI.** The `facets` parameter is an exploded array of the facet names (`maxItems` 8); the page schema gains
  `facets` (per name an array of `{ value, count }`, `value` typed as its filter's parameter plus `null`, `count` int64) and
  `facetsCapped`. Tarol-Svelte's codegen types them as `<List>Facets`.
* **AOT.** No reflection: the generated list creates `ListFacet.Enum<T>` / `Boolean` / `Id` descriptors; the enum names
  come from `Enum.GetValues<T>()` once. A number no member has (a member removed since) is written as the number.

What is not here: a sum or average per value; a facet over a text filter; a count per value of a column that is no filter
(add the filter member).

### 28.2 Public API and behaviour changes

* `Tarol.Queries`: `ListQuery.Facets`, `ListQuery.MaxFacets` (8), `ListQuery.MaxFacetValues` (500); `Facet`, `FacetCount`;
  `Page<T>.Facets`; `ListQueryPlan<TRow>.Facets`, `CountFacets`, `IsFacet`, `ToPage(…, facets)`; `Cursor.ETag(rows, next,
  total, facets)`. Additive; a query without facets plans, pages and tags as before.
* `Tarol.Queries.Npgsql`: `Search` answers `Facets` (one more batch command per facet). No schema change.
* `Tarol.Caching`: `PageKey` has a `g` part per facet (and the range fix, caching.md §20).
* `Tarol.Changes.AspNetCore`: `ListFacet`, `ChangeEndpoints.FacetsKey`, `ChangeEndpoints.Facets(…)`,
  `ChangeEndpoints.List<TRow>(http, query, facets)`. **Behaviour:** every generated list with an enum, `bool?` or `Guid?`
  query filter accepts `facets` and documents it (the OpenAPI document of such lists gains the parameter and the two page
  properties; two endpoint tests that listed the parameters exactly were updated).

### 28.3 Tests

| Project | Tests | What |
|---|---:|---|
| `Tarol.Queries.Tests` | +8 (`FacetTests`) | per value of an enum, a boolean and a nullable reference (null a value); per element with a row once; filters, scope (`In`, `None`) and tenant apply; cursor and offset don't; no facets: no `Facets`, the tag of before; a count changed on another page changes the tag; refused types and names, too many, a column once; order and cap |
| `Tarol.Caching.Tests` | +2 (`PageKeyTests`) | a facet is part of the key, in its order; ranges are part of the key (the fix) |
| `Tarol.Queries.Npgsql.IntegrationTests` | +3 (`FacetTests`) | every facet (enum, bool, uuid, uuid[], text[], int2) under seven filters and scopes equals the in-memory store, ETag included; the stored types; 501 values cap a scalar and an array facet |
| `Tarol.Changes.AspNetCore.Tests` | +10 (`FacetEndpointTests`) | counts per enum name, boolean, id and id array over HTTP; filters apply, none asked none answered; a scoped list counts the caller's rows only; unknown, text and `sort` names 400; a list without facets refuses the key; a name twice or in another case once; the ETag follows a count; the document types the parameter and the counts |
| `Tarol.Changes.AspNetCore.Generators.Tests` | snapshots | the `lists` snapshot gains the facets parameter, the descriptors and the `List` call; the OpenAPI transformer's page schema |
| AOT smoke | +1 each | `Tarol.Queries.AotSmoke`, `Tarol.Queries.Npgsql.AotSmoke`, `Tarol.Changes.AspNetCore.AotSmoke` (counts per enum name, none past an empty scope, an unknown facet 400) |

Red on purpose **[verified]**, each switched off on its own:

| Switched off | Failing |
|---|---|
| in memory: a row counted once per array value | `An_array_facet_counts_each_row_once_per_element`, `The_filters_and_the_scope_apply_to_the_counts` |
| in memory: the null bucket | `A_facet_counts_every_row_of_the_filters_not_the_page` |
| in memory: counting all rows instead of the filtered | 4 `FacetTests` |
| the ETag without the counts | `No_facet_asked_…`, `A_change_of_a_count_on_another_page_changes_the_tag` |
| the order ascending | 5 `FacetTests` |
| the column type check | `A_facet_is_an_id_a_text_a_boolean_or_an_integer_column` |
| the page key without facets | `A_page_with_facets_never_shares_a_key_with_the_page_without_them` |
| SQL: `DISTINCT` over (row, element) | Npgsql `Each_facet_is_counted_…`, `Facets_answer_like_the_in_memory_store` |
| SQL: the page's `WHERE` on the array count | Npgsql `Facets_answer_like_the_in_memory_store` |
| SQL: `LIMIT 501` (scalar, then array) | Npgsql `More_values_than_the_cap_…` (the scalar case only after the test gained an owner per plant) |
| SQL: count descending | Npgsql `More_values_than_the_cap_…` |
| HTTP: enum names, booleans as JSON booleans, unknown names refused, a name once, case-insensitive | the matching `FacetEndpointTests` |
| HTTP: the list scope dropped from the counts | `A_scoped_list_counts_only_the_rows_the_caller_may_read` |
| OpenAPI: `null` among an enum facet's values | `The_document_types_the_facets_parameter_and_the_counts` |

### 28.4 Skill evaluation checklist (`tarol-list-endpoints`, `tarol-queries`)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| a start page shows open sites per category | `GET /sites?state=Open&facets=categories&limit=1` (the list has `Guid[]? Categories`) | reading pages of rows and counting in the browser; a new endpoint |
| count by a column that is not a filter | add the filter member to the query record | `?facets=owner_name` (400 `facets: Unknown`) |
| a reading change counts per state | `ListQuery { Facets = ["state"], Limit = 1 }` through the store | `Count` once per state value |
| show "and more" | `facetsCapped` / `Facet.Capped` | assuming the counts are complete past 500 values |

### 28.5 Suppressions and analyzer configuration

None.

### 28.6 Verification (SDK 11.0.101, 2026-12-15) **[verified]**

* `dotnet build Tarol.slnx`: 0 warnings, 0 errors. `dotnet format Tarol.slnx --verify-no-changes`: clean.
* `dotnet test --solution Tarol.slnx` with Docker: **2,793 tests, 0 failed**. In the first run 91 tests of the OpenSearch,
  Typesense, NATS and RabbitMQ integration projects could not start their containers (Docker Hub answered 429 Too Many
  Requests); with the same images pulled from `mirror.gcr.io` and tagged, those four projects ran 91/91.
* `dotnet pack Tarol.slnx -c Release` and `eng/verify-packages.sh`: OK.
* `eng/aot-smoke.sh` with `TAROL_PG` (PostgreSQL 17 in Docker): 30 apps, 0 IL warnings each, all checks passed (the three
  facet checks included).
* Every new check was broken once on purpose and failed as §28.3 lists.

## 29. A rollup matched by the row's columns, and a rollup over a rollup (Tarol Atlas suggestion 55, 2026-12-15)

The two paths §27.7 assessed and left out. Tarol Atlas computes them in the browser (`ui/src/lib/protection.ts`): a space earns
the needs of its **type** by an active process whose sites include the space's site, and a host earns what the technical
systems of the applications and data stores on it earn, and what the hosts running on it earn.

### 29.1 Design

**(a) Matched by the row's own columns.** `On`, `AndReference` and `AndOn` on `[Count]`, `[Collect]`, `[Max]` and `[Min]`:

```csharp
[Projection("spaces", Version = 5)]
public sealed partial record SpaceRow(Guid Id, string Name, Guid Type, Guid Site, Guid? Parent, bool IsActive)
{
    [Max<SpaceTypeNeedRow>(nameof(SpaceTypeNeedRow.SpaceType), nameof(SpaceTypeNeedRow.Protection), Where = nameof(SpaceTypeNeedRow.IsActive),
        On = nameof(Type), AndReference = nameof(SpaceTypeNeedRow.Sites), AndOn = nameof(Site), Within = nameof(Parent), WithinWhere = nameof(IsActive))]
    public ProtectionLevel? TypeProtection { get; init; }
}
```

* **The value.** A referencing row `c` counts for a row `x` (same tenant, `Where` true) when `c.Reference` holds `x.On` (or
  `x`'s id without `On`) and, with `AndReference`, `c.AndReference` holds `x.AndOn`; "holds" is equal, or contains for a list,
  and a null or empty id is never held. With `Within`, every row reached below a row is matched by **its own** `On`/`AndOn`.
* **`Reference = "Id"`** (the referencing row's own key) with `On`: a row collects from the row its `On` names, a copy through a
  rollup. Atlas's type need collects its process's sites while the process is active:
  `[Collect<ProcessRow>("Id", nameof(ProcessRow.Sites), Where = nameof(ProcessRow.IsActive), On = nameof(Process))] Guid[] Sites`.
  Tarol-Net refuses an array `[From]` copy (TQRY007), and this keeps the list in step without one. A row has no generic key
  reader, so the generator writes one: `ReferenceKey = static c => c.Id` (TQRY008 requires a non-nullable `Guid Id` and `On`).
* **Touching by value.** A referencing row's write touches the **values** its reference held before and after, not rows. The
  dependent says so (`RollupDependent<TFrom>.MatchedBy`, the member `On`), and the store resolves the values to its rows: in
  memory a scan, in PostgreSQL `SELECT tenant, id FROM <own> WHERE (tenant, <on>) IN (unnest …)` over an index
  `rm_<name>_v<n>_on_<column>` created with the table. `AndOn` is not used to narrow the touched rows: a superset is correct. A
  change of `AndReference` alone (a process's sites re-collected) touches like a change of the reference.
* **A row's own write.** Its rollups are computed **before** it is stored (both stores), so its own `On`/`AndOn` must be the
  values it is written with: the in-memory computation takes the written rows, the SQL takes them as parameters (`$3`, `$4`) and
  walks only the rows below from the table (the written row itself is not entered again, so a loop does not bring back its
  stored values). With `Within`, a change of a row's `On` or `AndOn` touches its parent like a move (`RollupHierarchy`), so its
  ancestors are recomputed.

**(b) A rollup over a rollup.** `Reference`, `Of` and `AndReference` may be a rollup of `TFrom` (`Where` stays a `bool`
column, which a rollup never is). Atlas's host:

```csharp
public sealed partial record TechnicalSystemRow(…)
{
    [Collect<ApplicationRow>(nameof(ApplicationRow.System), nameof(ApplicationRow.Hosts), Where = nameof(ApplicationRow.InUse))]
    public Guid[] Hosts { get; init; } = [];                                                  // and from the data stores
    // Confidentiality: [Max<SystemNeedRow>(…, Within = nameof(Parent), WithinWhere = nameof(InUse))]
}

public sealed partial record HostRow(Guid Id, string Name, Guid? RunsOn, bool InUse)
{
    [Max<TechnicalSystemRow>(nameof(TechnicalSystemRow.Hosts), nameof(TechnicalSystemRow.Confidentiality), Where = nameof(TechnicalSystemRow.InUse),
        Within = nameof(RunsOn), WithinWhere = nameof(InUse))]
    public ProtectionLevel? Confidentiality { get; init; }
}
```

The two reasons §27.7 gave against it are met:

* **A recompute touches in turn.** When a recompute changes rows of a projection, it touches that projection's own dependents
  with (before, after), recursively: in memory under the rollup gate, in PostgreSQL in the writing transaction
  (`INpgsqlRollups.RecomputeIn` ends with `Touch`). Rule 3 (a projection that becomes current recomputes every dependent)
  cascades through it. A dependent touches only where a column it reads changed, so a chain ends where nothing reads a rollup.
* **The lock covers the chain.** `LockRollups` takes the advisory lock of every table down the chain of dependents, collected up
  front and taken in name order, so two writers still meet in one order.
* **Checkpoints and waits follow the chain.** `ProjectionRollups<TRow>.Sources`, `Checkpoint` (503 while building) and
  `WaitForSources` (read-your-writes) take the projections the rollups read and, where a rollup reads a rollup, the projections
  that one reads, to any depth (all waited for at one level: two projections may still roll up over each other's own columns).
  `ProjectionTest` hosts them too.
* **A cycle is refused.** A rollup over a rollup whose chain of rollups-over-rollups leads back to its own projection is an
  `InvalidOperationException` when registered, naming the chain (`loop-a → loop-b → loop-a`). Two projections rolling up over
  each other's own columns stay allowed, as before.

**A computed column over rollups** (§27.7 left it unverified): a member such as
`public ProtectionLevel? Highest => Earned is null || TypeProtection > Earned ? TypeProtection : Earned;` is written from the row
after its rollups are applied, in memory and in PostgreSQL, and filters in SQL **[verified]** (`MatchTests`). Atlas's one
"earned" column is such a member.

**Not built.** Atlas's "a part nothing needs is covered by its whole" (`covering` in `protection.ts`): the first ancestor with a
value, a nearest-ancestor rule, not a maximum. Atlas keeps it, or it becomes a rollup kind of its own.

### 29.2 Public API (generated: `PublicAPI.Unshipped.txt`)

| Package | API | Role |
|---|---|---|
| `Tarol.Queries` | `CountAttribute<TFrom>`, `CollectAttribute<TFrom>`, `MaxAttribute<TFrom>`, `MinAttribute<TFrom>`: `On`, `AndReference`, `AndOn` | declare the match |
| | `ProjectionRollup<TRow>.On`, `.AndReference`, `.AndOn` (`init`), `.OnColumn`, `.AndOnColumn`, `.Matched`; abstract `.AndReferenceColumn`, `.AndReferenceIsArray`, `.ReadsRollup` | the descriptor (generated: `new ProjectionMax<…>(…) { Within = "Parent", WithinWhere = "IsActive", On = "Type", AndReference = "Sites", AndOn = "Site" }`) |
| | `ProjectionRollup<TRow, TFrom>.ReferenceKey` (`Func<TFrom, Guid>?`, `init`) | `Reference = "Id"`: generated `ReferenceKey = static c => c.Id` |
| | `RollupDependent<TFrom>.MatchedBy` (virtual) | a store resolves touched values of that member to its rows |
| generator | TQRY008 covers `On`, `AndReference`, `AndOn`, `Reference = "Id"`; it no longer refuses a rollup of `TFrom` as reference or member | |

### 29.3 Behaviour changes

* A rollup may read a rollup of the referencing row: TQRY008 no longer reports "is itself a rollup" for a reference, a collected
  or maximised member. `Reference = "Id"` without `On` now reports "is the referencing row's own id" (before: "is no reference
  column").
* `ProjectionRollups<TRow>.Sources` lists the chain of a rollup over a rollup, not only the projections read directly.
* A recompute that changes rows recomputes the rollups over them (a no-op where nothing reads a rollup).
* The rollup lock takes the tables down the chain of dependents (the same tables as before where nothing reads a rollup).
* An Npgsql table with a matched rollup gets the index `rm_<name>_v<n>_on_<column>` when it is prepared.
* Unchanged: every rollup without `On`, `AndReference` or a rollup read, its SQL and its writes.

### 29.4 Tests **[verified]**

| Project | Tests | Covers |
|---|---:|---|
| `Tarol.Queries.Tests` | +11 (`MatchTests`, domain `MatchDomain.cs`) | the descriptors and `Sources`; a cell earns its kind's need by an active errand at its site, and the cells around it; a need re-rated, retyped and dropped; a cell retyped, relocated, moved and retired (its new values, its old and new ancestors); an errand placed elsewhere and stopped reaching the cells through the needs' collected sites (`Reference = "Id"`, then a rollup over that rollup); a machine earning through two rollups (a need re-rated, an applet moved, a unit re-parented, a machine within another and retired); the cycle refused; a computed column over two rollups, filtered; rebuilds of either side alone in batches of 1 and 1000 |
| `Tarol.Queries.Generators.Tests` | +8 (+10, two former TQRY008 cases now allowed) | the `rollups` snapshot gains a max matched by `On` with a second reference within a hierarchy, a max over a rollup and a collection through `Reference = "Id"` (`TeamRow`); no diagnostics for those; TQRY008: `On` a `string`, a list, missing, a copy; `AndReference` without `AndOn` and the reverse; `AndReference` a `string`; `AndOn` a rollup; `Reference = "Id"` without `On` |
| `Tarol.Queries.Npgsql.IntegrationTests` | +9 (`MatchTests`, the same domain linked) | PostgreSQL 17: the in-memory cases, column and `doc` agree, the `on` indexes exist, the computed column filtered in SQL, rebuilds into another schema in batches of 1 and 1000 |
| AOT smoke | +1 each | `Tarol.Queries.AotSmoke` (in memory) and `Tarol.Queries.Npgsql.AotSmoke` (PostgreSQL): a house counts the listings of the house it lies inside (`On`) and keeps the largest size of the houses inside it (a max over their rollup); 0 IL warnings |

Red when broken **[verified]**, each switched off on its own:

| Switched off | Failing |
|---|---|
| touch by value in memory (the values taken as row keys) | 2 of 11 in-memory `MatchTests` (a need retyped, an errand placed elsewhere) |
| the cascade of a recompute to its dependents (in memory) | 2 (the errand's sites through the needs, the machine through two rollups) |
| the ancestors of a re-matched row (`RollupHierarchy` ignoring `On`/`AndOn`) | 5 (a cell retyped and relocated, the four rebuilds) |
| the second reference ignored (in memory) | 3 |
| a written row matched by its stored values (in memory) | 5 (a cell relocated, the four rebuilds) |
| a change of the second reference alone not touching | 1 (the errand's sites) |
| the cycle check | `A_cycle_of_rollups_over_rollups_is_refused_when_registered` |
| touch by value in SQL | 2 of 9 Npgsql `MatchTests` |
| the cascade in SQL | 2 |
| the second reference ignored in SQL | 3 |
| the written `On` replaced by the id in SQL | 6 |

Not switched off: the transitive rollup lock (a race of two writers down a chain, which no test provokes deterministically; it
takes a superset of the tables it took before) and `t.id <> w.root` in the matched walk (it matters only in a loop through a
row written with a new `On`).

### 29.5 Skill evaluation checklist (`tarol-queries-rollups`)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| a space earns its type's needs by an active process at its site | `[Max<TypeNeedRow>(…, On = nameof(Type), AndReference = nameof(TypeNeedRow.Sites), AndOn = nameof(Site), Within = nameof(Parent))]` | computing it in the client; a copy of the space's id into each need |
| a need carries its process's sites | `[Collect<ProcessRow>("Id", nameof(ProcessRow.Sites), On = nameof(Process))] Guid[] Sites` | an array `[From]` copy (TQRY007) |
| a host earns from the systems on it | a `[Collect]` of the hosts on the system, then `[Max<SystemRow>(nameof(SystemRow.Hosts), nameof(SystemRow.Confidentiality), Within = nameof(RunsOn))]` | a copy of a rollup (TQRY007); a cycle of rollups over rollups |
| one filterable column of two rollups | a computed member over both | a third rollup |

The skill grows to 11 KB (the guide is ≈ 8 KB): two rules, one example, three mistake rows, two lines on how it stays right.

### 29.6 Suppressions and analyzer configuration

None.

### 29.7 Verification (SDK 11.0.101, 2026-12-15) **[verified]**

* `dotnet build Tarol.slnx`: 0 warnings, 0 errors. `dotnet format Tarol.slnx --verify-no-changes`: clean.
* `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration"`: 2,304 tests, 0 failed (`Tarol.Queries.Tests`
  169, `Tarol.Queries.Generators.Tests` 116). The `rollups` generator snapshot changed by the new members only (`HighestInRegion`,
  `Region`, the new `TeamRow`) and was accepted after review.
* `Tarol.Queries.Npgsql.IntegrationTests` 103/103 (PostgreSQL 17 in Testcontainers).
* The two queries AOT smoke apps published with Native AOT, 0 IL warnings, all checks passed (the Npgsql one with `TAROL_PG`
  against a PostgreSQL 17 container).
* `dotnet pack Tarol.slnx -c Release` and `eng/verify-packages.sh`: OK.
* Not run: the other integration suites (they read no rollup code beyond the queries packages, whose suite ran).
* Every new mechanism was switched off once and failed as §29.4 lists.

## 30. A limit on projection batches running at once (Tarol Atlas, 2026-12-17)

Tarol Atlas (0.1.0-preview.29, 96 projection runners) held about 97 of PostgreSQL's 100 connections at rest and 99–100
while starting (measured by Atlas). Every projection added one more.

### 30.1 Why the count scaled with the projections **[verified by reading]**

* `ProjectionHost` holds **no** connection between batches: `RunOnce` borrows a pooled one for the feed read
  (`NpgsqlAggregateStore.ReadAll`) and another, after the first is returned, for the write (`NpgsqlReadModelStore` /
  `NpgsqlReadModels`, one transaction). The gate (`NpgsqlProjectionGate`, one session for all advisory locks, round 3) and
  the feed signal (`NpgsqlFeedSignal`, one `LISTEN` connection) are per process already.
* But all hosts start together, and `NpgsqlFeedSignal` completes **one** `TaskCompletionSource` per `NOTIFY`, which wakes
  every idle host at the same moment; their 1 s polls then stay in step. So N projections borrow N connections at once, the
  pool opens N physical connections, and Npgsql keeps idle ones open (`Connection Idle Lifetime` 300 s, pruned only while
  idle): the count at rest is the peak, about one per projection.
* The reaction worker (`ReactionOptions.Workers`, 4 loops) and jobs (`JobHostOptions.Workers`, 2 loops) are bounded and
  borrow per claim; they are not the cause.

### 30.2 Options weighed

| Option | For | Against |
|---|---|---|
| (a) a configurable cap on batches running at once | small, local to the host loop; bounds connections to K whatever N; no change to locks or leases | a queued batch waits a few ms; catch-up of many projections in parallel is bounded by K |
| (b) one listener fanning out, runners borrowing only while they work | — | already the design: one `LISTEN` per process, borrowed connections per batch; the burst is what remains |
| (b') a dedicated bounded `NpgsqlDataSource` for projections | hard cap by Npgsql | a second pool (more connections in total), batches would time out instead of queueing, wiring in every store |
| (c) both | — | (b) is in place, so (c) = (a) |

Chosen: **(a)**, a FIFO limiter shared by the process's hosts, held only around the running loop's batch.

* **Latency**: a host waits only while K others run a batch (milliseconds each); a `NOTIFY` burst of 96 drains in 12 rounds.
* **Fairness**: slots go in arrival order; a host catching up in full batches queues again after each one, so one
  projection rebuilding from the start cannot starve the others.
* **Locks and leases**: unchanged. The gate is asked before the slot (on its one shared session), so a host waiting for a
  slot holds no extra connection; the checkpoint guard is inside the batch's transaction as before.
* **Several instances**: the limit is per process; the connections at most processes × K for projections. With
  `SingleRunner` only the instance holding a version's lock runs its batches.
* **Native AOT**: no reflection; a lock, a linked list and `TaskCompletionSource`s.
* **Small apps**: with 8 projections or fewer nothing changes.

### 30.3 Public API and behaviour changes

* New `ProjectionConcurrency` (`Max`, `Running`, `Waiting`, `DefaultMax` = 8), `ProjectionHost.Concurrency` (init),
  `ProjectionsBuilder.MaxConcurrentBatches(int)` (the last call wins).
* **Behaviour change**: `AddProjections` registers one `ProjectionConcurrency` (8) and gives it to every host it adds, and
  `AddSearch` to the search host when one is registered. At most 8 batches of a process run at once; before, all of them.
  A host created with `new` (tests, `ProjectionTest`) has none and runs as before. `RunOnce` and `CatchUp` called directly
  are never limited.

### 30.4 Tests **[verified]**

* `ProjectionConcurrencyTests` (unit): 24 hosts woken at once by one signal (three times) with a limit of 4 never hold more
  than 4 feed reads at once and all turn current; **without the limit** the same hosts hold more than 4 at once (the
  regression, it fails if the limit is not applied); `AddProjections` gives every host the default 8 and
  `MaxConcurrentBatches` changes it; the limiter serves waiters in arrival order and a cancelled waiter gives up its place.
* `ConnectionCapTests` (integration, PostgreSQL 17): 24 projections writing on a data source of their own keep **at most 4**
  connections in `pg_stat_activity` with a limit of 4, and more than 12 without it.

### 30.5 Skill evaluation checklist (`tarol-queries`, `tarol-queries-npgsql`)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| an app with 100 projections runs out of connections | `AddProjections(p => p.MaxConcurrentBatches(8)…)` (the default) and `Maximum Pool Size` on the store's connection string | one data source per projection; raising `max_connections` only |
| faster parallel rebuild on a large database | `p.MaxConcurrentBatches(16)` with a pool of at least 16 plus the requests' share | a value above the pool (batches then wait for connections) |

### 30.6 Suppressions and analyzer configuration

None.

### 30.7 Verification (2026-12-17) **[verified]**

* `dotnet build Tarol.slnx`: 0 warnings, 0 errors. `dotnet format Tarol.slnx --verify-no-changes`: clean.
  `eng/public-api.py update`: no further change.
* `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration"`: 2,329 tests, 0 failed.
* `Tarol.Queries.Npgsql.IntegrationTests` 105/105 (PostgreSQL 17 in Testcontainers), with `ConnectionCapTests`.
* `Tarol.Queries.AotSmoke` and `Tarol.Search.AotSmoke` published with Native AOT, 0 IL warnings, checks passed.
* Not run: the other integration suites, `dotnet pack` and `eng/verify-packages.sh` (no project or package layout changed),
  and a measurement in Tarol Atlas itself (its count with the limit is [unverified] until Atlas upgrades).

## 31. One stream whose data cannot be applied no longer stops the projection (2026-12-24)

One event whose row PostgreSQL refuses for good (a `[Sort]` text above 2,704 bytes in the index, a NUL character, a missing
value), or whose stored data cannot be decoded, made its batch fail on every attempt. The loop retried it for ever, so one
tenant's event stopped the shared projection for every tenant; search (search.md §24) had the same loop.

### 31.1 What happens now

`ProjectionHost.Quarantine` (`IProjectionQuarantine`, set by `AddProjections` and `AddSearch`):

1. A batch that fails with a **data error** is split in halves. What can be written is written together with its checkpoint,
   so every event is still applied exactly once, until one event fails alone.
2. Its **stream** (tenant, type, id) is recorded: projection, version, first event not applied, attempts, error. The record is
   written before the checkpoint passes the event; a crash in between loses nothing. A runner whose checkpoint moved
   meanwhile records nothing.
3. The projection goes on. Later events of the stream are passed over: its row stays as it was before the event, never a later
   state on a wrong base.
4. The stream is **reported**: log 12005 (Error) with stream, tenant and event id; the counter
   `tarol.projections.quarantines`; the gauge `tarol.projections.quarantined`; `tarol-dead-letters` Degraded; the dead letters
   of kind `projections`.
5. It **comes back**: a re-drive, an erasure or a retention requests a retry, and the runner tries by itself once per batch in
   which the stream got new events, up to 10 attempts. A process also tries every stream that **another process** set aside
   once (100 per batch), so a deployment with the fix heals what the old version set aside, without a re-drive. Such a try
   changes nothing in the record when it fails and does not count as an attempt. It includes discarded streams. A retry applies all missed events in order and deletes the record
   (12006); a failed one leaves it (12007) and never stops the projection. A new projection `Version` starts without
   quarantined streams and reads the whole feed. Projections that copy (`[From]`) from the row read their copies again.

| Error | What the host does |
|---|---|
| SQLSTATE classes 22 and 54, 23502, 23514; `JsonException`, `CryptographicException`, `EncoderFallbackException`, `DecoderFallbackException`; `ProjectionDataException` (a store of your own, OpenSearch and Typesense documents refused with 400) | isolates the stream |
| `MasterKeyException`: a tenant key cannot be opened with the master keys of this process (a rotation that has not reached it, a wrong key) | retries the batch with backoff, as before: the data is fine |
| everything else: a lost connection, 08, 40, 53, 55, 57, 58, timeouts, I/O and HTTP errors, 42 (a missing table or column), 23505, an unknown event type, any other exception of the code | retries the batch with backoff, as before |

### 31.2 The limit: an error that hits every stream stops the projection

A wrong column definition (23502 for every row) looks like a data error for each stream. So a stream is set
aside only while **other streams can be applied**:

* after a write that changed rows of another stream, at most **10** streams in a row are set aside; the next success starts the
  count again;
* above that, and always after a start, the host first tries streams further on in the feed (at most 100 per attempt, the next
  attempt goes on behind them). One that can be applied proves that the error is about the data, and every failing stream
  before it is set aside, however many there are;
* when none can be applied, the batch's error is thrown, the loop retries with backoff and `LastFailure`, 12001 and the lag
  report it, as before.

So a tenant with thousands of refused streams does not stop the others, and a deployment that is wrong for **every** stream sets at
most 10 aside. One that is wrong for **some** (an old worker that cannot decode what new web code writes) has no such limit: the
streams that work prove that the others are the data's fault. The next process that can apply them does (31.1, 5). A single refused event at the head of a quiet feed waits until another stream's event arrives; that event can wait once for the rest of the backoff (at most 30 s). An error
that hits every stream with **one kind of event** sets all of those aside while others pass: they are reported, and the
deployment of the fix brings them back.

A missing master key is never the data's fault, however few tenants it hits: during the documented rotation the old worker lacks
the key that new web processes wrap new tenants' keys with. It waits, and the new worker builds every row. The price is the
behaviour from before: a tenant key that no process can open (its earlier master key is lost) stops the projection for everyone
until the key is configured again or the tenant is erased.

An `ISqlProjection` is not idempotent: it is tried in a transaction that rolls back, and a retry deletes the record in the
transaction that applies the events, so two runners never apply them twice.

### 31.3 Public API and behaviour changes

* New in `Tarol.Queries`: `ProjectionHost.Quarantine` (init), `QuarantinedStreams`, `Reads(streamType)` (protected virtual),
  `IProjectionQuarantine`, `QuarantineEntry`, `InMemoryProjectionQuarantine`, `ProjectionQuarantineExtensions.RequestRetry`,
  `ProjectionDataException`, `UseProjectionQuarantine`. In `Tarol.Queries.Npgsql`: `NpgsqlProjectionQuarantine`,
  `UseNpgsqlProjectionQuarantine`. In `Tarol.Persistence`: persistence.md §36.
* **Behaviour change**: projections registered with `UseNpgsqlReadModels` or `UseInMemoryReadModels` set streams aside instead of
  stopping. `WaitFor` and `Tarol-Read-After` answer for a passed event whose row is missing or outdated. A host created with
  `new` has no quarantine and behaves as before, and so does `AuditHost` (31.6).
* **Behaviour change**: a tenant key that does not open is a `MasterKeyException` (persistence.md §36), which a projection waits for.
* `IProjectionQuarantine.Count` in PostgreSQL also counts a projection without a checkpoint in the schema (search with a schema or
  an engine of its own). Records of an older search version there count until the new version has a record, or they are discarded.
* **Behaviour change**: the hosts create the additive table `<schema>.projection_quarantine` next to `projections`
  (`NpgsqlReadModelSchema.ProjectionsTable` contains it). No store schema version changes; with `SchemaMode.VerifyOnly` the read
  tables are created by the hosts as before. A role that may not create tables in the schema needs the script run first.
* `DropVersion` deletes the version's records in its transaction.
* An erasure (`ProjectionEraser`) of a quarantined stream removes its rows, which would hold the erased values, and requests a
  retry; before, the re-fold failed and with it the erasure step. A retention releases the stream.
* The stored error is the exception's type and SQL state, plus the message for errors that quote no value (not class 22, not
  JSON). The log has the exception.
* `Discard` accepts the gap: the stream is no longer reported and stays aside until a re-drive or a new process can apply it. The records are
  never purged (`DeadRetention` does not apply).

### 31.4 Tests **[verified]**

* `Tarol.Queries.Tests/QuarantineTests`: each data error sets exactly its stream aside; no transient or code error does; an error
  of every stream stops the host with nothing (after a start) or 10 streams (while running) set aside; 150 refused streams do not
  stop 10 good ones; later events wait and a re-drive applies all in order; discard; a crash between record and checkpoint; a
  runner that lost its place; a new version. After the review (each failed before): a new process applies 120 streams of an
  older one without a re-drive, or tries once and leaves the record; the search for proof does not apply a released stream out of
  order (versions 1, 2, 4, 3 before). A runner behind the one that recorded a stream does not release it (failed with the guard
  taken out).
* `Tarol.Queries.Npgsql.IntegrationTests/QuarantineTests` (PostgreSQL 17): 54000 and an undecodable payload in one tenant, the
  other tenant's list goes on (both failed before the change: "the projection stopped at another tenant's event"); copies, audit
  row, signal; erasure and retention; 42703 and 23502 for every row stop the projection; a SQL projection counts every event
  once through probe, split and replay with two runners; `DropVersion`; the table created on demand. After the review (each failed
  before): the master key rotation with an old worker that lacks the new key or has a wrong one (5 streams were set aside); a new
  process heals an undecodable event once it decodes; a search record without a checkpoint in the schema counts.

* **Fix (2026-12-25): two runners.** While one runner searched for another stream that works, the other could move the checkpoint. The
  search is then refused because the place is lost, which was read as "no other stream works": the data error was thrown, logged as
  a failure of the projection, and the runner waited for its backoff. Nothing was applied twice or lost. The runner now compares the
  checkpoint first and reads again. The PostgreSQL test with two runners failed about once in a few full runs for this reason;
  `A_search_for_a_stream_that_works_reads_again_when_another_runner_moved_the_checkpoint` forces it (failed before).

### 31.5 Skill evaluation checklist (`tarol-queries`, `tarol-queries-npgsql`)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| a list misses one row, log 12005 | read the dead letters of kind `projections`, fix (a new `Version`, or the data), re-drive | deleting the checkpoint; deleting the record by hand (the row then stays wrong) |
| a store of your own refuses a value for good | throw `ProjectionDataException` | throwing it for a timeout or an unreachable server |
| a long free text in a `[Sort]` member | limit its length in the aggregate's validation | relying on the quarantine |

### 31.6 Open for the owner

* `AuditHost` still stops at such an event: an audit trail with a gap may be worse than a late one.
* The last good row of a quarantined stream stays in the lists (outdated) instead of being hidden.
* A tenant key that no configured master key opens stops the projections for every tenant, as before the quarantine.
* A new process tries discarded streams too, once.
* 10 streams in a row, 10 automatic attempts, 100 streams per search are constants.
* No limit on the length of a `[Sort]` text and no analyzer for it.
* The projections of another process that copy from a released row see it with that row's next event, not at once.

### 31.7 Suppressions and analyzer configuration

None.

### 31.8 Verification (2026-12-24) **[verified]**

* `dotnet build Tarol.slnx`: 0 warnings, 0 errors. `dotnet format Tarol.slnx --verify-no-changes`: clean. Tests without
  integration: 2,546, 0 failed.
* Integration: Queries 113, Search on PostgreSQL 28, OpenSearch 22, Typesense 24, Persistence 279, Operations 3, Caching 3, Audit 6,
  DataProtection 5, Changes.AspNetCore 3; 0 failed.
* The Queries, Queries.Npgsql, Search.Npgsql and Operations smoke apps published with Native AOT, 0 IL warnings (the Npgsql ones
  without their database checks).
* Failed once on purpose: with the probe of a SQL projection committed instead of rolled back, the totals are 37 instead of 35.
* After the review's corrections the solution was built and formatted again, and the affected suites ran: Persistence 223, Queries 209,
  Search 55, DataProtection 11, Files 37, Operations 23; integration: Persistence 279, Queries 117, Files 34, Search on PostgreSQL 28,
  DataProtection 5, Operations 3; 0 failed. The other suites and the smoke apps above ran before them only.
* Not run: `dotnet pack`, `eng/verify-packages.sh`, the messaging, sagas, files and security integration suites.

## 32. A hierarchy rollup costs its tree once, and its depth is limited (2026-12-25)

`Within` (§27) walked down from every row above a change, one walk each. In a chain of N rows an event at the end cost about N²/2
rows in the recursive query (N² on a loop). The projection, its checkpoint and its retries are shared by all tenants, so one user
who nests folders could hold up every tenant.

### 32.1 Design

* A row has one parent, so every row below is given to the **nearest** wanted row above it: the walk starts at the wanted rows and
  ends at the next wanted row. Each row is read once, by one index lookup. `UNION ALL` is safe now: the only way back to a row is a
  loop, and a loop that is reached contains the wanted row it started from.
* `RollupValues.Lift` then carries the best value from the innermost wanted row to the outermost, each once. What is left are loops:
  their rows lie inside each other and all get the loop's best value, as before.
* The in-memory store does the same. Its order of text is now that of PostgreSQL's `COLLATE "C"`.
* A batch of the feed whose change lies more than 10,000 levels deep (`ProjectionRollups<TRow>.MaxDepth`) is refused with a
  `ProjectionDataException`: its stream is quarantined (§31), the projection goes on. An erasure, a removal and the first
  recompute after a rebuild are not limited. The in-memory store (tests) has no limit.

### 32.2 Public API and behaviour changes

* New: `RollupValues.Lift`, `ProjectionRollups<TRow>.MaxDepth` and `CheckDepth`, for authors of a store.
* The values of every hierarchy are the same. The refusal above 10,000 levels is new.
* `ColumnValues.Compare` orders text by code point: a character above U+FFFF comes after U+E000 to U+FFFF, as in PostgreSQL. It
  changes the order of such texts in the in-memory store.
* No new version of a projection and no schema change.

### 32.3 Tests

* `WithinTests.Random_forests_give_the_values_of_a_walk_per_row` (both stores): random forests with loops, moves, filters and
  removals, compared with a walk per row; it passes on the code before this change too, so the results are the same.
* `WithinTests.A_long_chain_costs_its_length_not_its_square` (PostgreSQL): one post below 2,500
  nested decks took 65 s before. Now a chain of 1,250, 2,500 and 5,000 takes 4.9, 5.7 and 6.0 s, of which about 4.5 s are the
  test's own waiting (Debug build, busy machine).

### 32.4 Limits

A write high in a tree still reads the whole tree below it once, so a tenant with a very large tree makes that write as expensive
as its size. An application that lets users build a hierarchy should limit its depth and size where a row gets its parent.

### 32.5 Suppressions and analyzer configuration

None.

### 32.6 Skill evaluation checklist (`tarol-queries-rollups`)

* Task: "users nest folders; show the highest rating within each folder". Expected: `Within`, and a rule in the aggregate that limits
  the depth. Mistake to avoid: relying on the 10,000 levels of the framework, which quarantine the stream.

## 33. The checkpoint table under one lock, and text with U+0000 (Tarol Meridian, 2026-12-29)

* **Finding**: `NpgsqlReadModelSchema.ProjectionsTable` creates the tables `projections` and `projection_quarantine`. The read tables ran it under
  an advisory lock; the quarantine, the change log (Tarol.Audit.Npgsql) and the search checkpoints ran it without. `CREATE TABLE IF NOT EXISTS` does not
  see another session's uncommitted table, so on a new database the later one failed with `23505` on `pg_type_typname_nsp_index`; the hosts tried again.
* **Change**: the script takes the lock itself (`SELECT pg_advisory_xact_lock(…) WHERE …` first), so every caller has it, also an erasure that finds a schema of before
  the quarantine. Npgsql runs the script as one transaction. In a migration tool the line does no harm.
* **Only when something is missing**: `WHERE` asks for the tables and indexes the script creates, and for the columns of a read table. A preparation that
  adds a column holds the lock while it fills it from every row, which can take minutes. The change log, the search index and every other
  list start meanwhile when their own tables are complete; before, they waited and ran into the command timeout. The `IF NOT EXISTS` statements after the
  lock look again. The change log creates its own tables under a lock of its own (`tarol.audit:<schema>`), the search index as before under its two.
* **A schema that does not exist yet**: once a session has looked a schema up in vain, it remembers so until it takes in other sessions' changes, and waiting for an
  advisory lock does not do that. `CREATE SCHEMA IF NOT EXISTS` after the wait then failed with `23505` on `pg_namespace_nspname_index`. `to_regclass` is such a look-up, so the
  condition asks `pg_class` and `pg_attribute` by query. Two others stay: a statement that failed because the schema is missing (the quarantine's first `INSERT`), and `"$user"` in the
  search path of a database role named like the schema, which failed before the condition existed too. So the script also reads `pg_namespace` between the lock and `CREATE SCHEMA`: a
  statement that names a table takes in the changes first.
* **Still under the lock every time**: an `ISqlProjection`, because the framework does not know what its `Prepare` creates.
* **Text with U+0000**: PostgreSQL has no such character and refuses the parameter (`22021`), which was a 500. Now 400:
  * in a filter, a set or a range of a list: the plan (`ListQueryPlan<TRow>.Create`) refuses it for every store and every caller, code `Format` on the member. A range has a
    name of its own in the query string (`?from=`), which the plan does not know, so the generated endpoint refuses that one itself;
  * in a search text: `SearchText.Validate`, `q`/`Search.Text`, for every index;
  * in a cursor made up for a list sorted by a text: `ColumnValues.TryParse`, `after`/`Query.Cursor`, as any other cursor that is not valid.
* **Public API**: none. **Suppressions**: none.
* **Tests** **[verified]** (each fails without its change): `QuarantineTests.Quarantines_and_read_tables_that_create_the_checkpoint_table_at_the_same_time_all_succeed`
  (PostgreSQL), `QuarantineTests.An_erasure_that_creates_the_quarantine_while_a_read_table_is_prepared_succeeds` (PostgreSQL),
  `NewSchemaTests` (PostgreSQL: a read table, rollups, an `ISqlProjection` and the quarantine, each in a schema another session creates during the wait, also with a role of the
  schema's name; the `ISqlProjection` fails without the change only with that role),
  `NpgsqlReadModelTests.A_prepared_table_does_not_wait_for_the_upgrade_of_another_one` and the same for the change log and the search index (PostgreSQL),
  `NulTextTests` (filter, set, range and search over HTTP on PostgreSQL), `QueryTests.Filter_text_with_U0000_is_refused_on_its_member`,
  `ColumnTests.A_text_with_U0000_is_no_stored_value`, `NpgsqlReadModelTests.A_cursor_made_up_with_U0000_is_refused` (PostgreSQL).
* **An older test that could fail**: `A_missing_column_and_a_column_every_row_violates_…` caught up once and expected an error, but another test's open
  transaction can hide the commits for a moment. It now waits for the last commit (`Setup.CatchUp`), as the others do.

## 34. The word of a commit during a read is not lost (Tarol Meridian, 2026-12-30)

* **Finding**: `ProjectionHost` read the feed, found nothing and only then waited for the signal. `NpgsqlFeedSignal.Wait` waits for the next word after the call, so the
  `NOTIFY` of a commit between the end of the read's snapshot and the call was lost, and the row came with the poll, up to 1 s late.
* **Change**: the host asks the signal before the read and keeps that wait until it ends. A word during the read, or during a write, ends it, and the host reads once more.
* **Public API**: none. `IFeedSignal.Wait` is now called before the read; its documentation says so. A signal of your own must count from the call.
* **Behaviour**: at most one more empty read when a word comes while the host works.
* **Suppressions**: none.
* **Test** **[verified]** (red without the change: 1 read instead of 4): `ProjectionConcurrencyTests.A_word_that_comes_while_the_host_reads_is_not_lost`.

## 35. Events held back by an open transaction (Tarol Meridian, 2026-12-30)

`ReadAll` leaves a commit out while an older transaction of the server is open (persistence.md §9). The host took an empty or partial read for the end of the feed.

* **Finding 1**: a new list became `Current` without rows that were committed before it started, and served them as missing instead of answering 503.
* **Finding 2**: the word of the commit led to an empty read, and the end of the older transaction sends no word, so the row came with the poll, up to 1 s late. The
  short write transactions of an application's other lists are enough for that.

### 35.1 Design

* `IEventFeed.Head` says the newest committed event, whether `ReadAll` shows it yet or not (PostgreSQL: one look at the end of the index `events_feed`).
* **State**: a building projection that comes to the end of the feed asks `Head`; the first answer is its goal, and it is current once it has handled it. A newer answer
  does not move the goal, or a writer that never stops would keep the list building. An older one does: the streams behind it were deleted. A row with `[From]` copies
  asks the same way when it may read no further than the current projection it copies from, which can lag visible events itself. A current projection does not ask.
* **Current stays current**: the guard of a write (`tx = $from AND pos = $from`) also refuses to take a stored `current` back to `building`. Two runners of a version
  (`SingleRunner = false`, or the seconds of a hand-over) can wait for different goals; the one that still builds is refused, reads the checkpoint and goes on as current.
* **Catching up**: when an empty read follows a word (or other events) and `Head` is past the position, the running host reads again after 10, 20, 40 ms … up to the poll.
  So a row is late by at most about as long as the transaction was open, never by more than the poll. Only a read with events starts the delays anew: a long transaction
  costs a list seven reads with the poll of 1 s, then only the poll.
* A signal says with `IFeedSignal.Notifies` whether it ends a wait at a commit. The one of a store without `NotifyFeed` does not: the host waits after the read, as before
  §34, reads every 100 ms and does not look for events held back.
* **Cost**: more short reads. 178 lists, 100 commits beside two sessions with short write transactions: 944 transactions per commit, 728 before **[verified]** (PostgreSQL 16,
  one run). An idle list asks `Head`, one index entry, after about every fourth poll of 1 s: the timer ends a little before the clock says so, and the poll is taken for a word.
  It stays so: with a margin, a word at the end of a poll counts as the poll, and if its commit is held back, its row comes up to 1 s late.

### 35.2 Public API and behaviour changes

* New: `IEventFeed.Head(CancellationToken)` (default: `GlobalPosition.Start`, "nothing is left out"; a feed of your own that leaves events out should implement it),
  `IFeedSignal.Notifies` (default `true`), both with a default, so implementations compile unchanged.
* **A new list, change log or search index stays `Building` (503) while a transaction that is older than the newest commit is open**, in whatever database of the server.
  `WaitUntilCurrent`, `ReadyWhenCurrent` and an erasure (`ErasureWait`, 1 min) wait for it too.
* `CatchUp` can return while the projection is still building: when the feed holds events back. A test on a shared database catches up until it passed the position `Append` returned.
* `CatchUp` and `RunOnce` may count 1 for an empty read once per build, when an event was committed between the read and the question.
* **A write that would take a current checkpoint back to building is refused** (returns `false`, the host reads again), in every store of the repository: read tables, SQL
  projections, change log, search index and an engine's checkpoints, in PostgreSQL and in memory. An `IReadModelStore`, `ISqlProjectionStore`, `IAuditStore`, `ISearchIndex`
  or `ISearchCheckpoints` of your own should do the same; without it a second runner can turn a list that answers into 503 for a moment. A rebuild by hand (`UPDATE … SET
  state = 'building'`) works as before.
* No schema change, no new version of a projection.

### 35.3 Tests and measurements

* `HeldBackTests` (PostgreSQL): a transaction open during a commit keeps the list building, then it is current with the row (red before: `Current` without it); a list becomes
  current although the newest commit is always held back; a current list has the row soon after the transaction ended, with a poll of five minutes (red before); a list that is
  rebuilt in the same process waits anew.
* `HeldBackTests` (in memory): the goal, deleted streams, copies (also while the row copied from lags), a commit between the read and the question, the delays, a gate that was
  lost, a signal that only paces. Each was seen red with its part of the change taken out.
* Current stays current: `HeldBackTests` (two runners; both PostgreSQL stores), `SearchContract` (every index), and one test per remaining store (red before).
* `StoreContract.The_head_of_the_feed_is_the_newest_commit_at_once` (both stores), and for PostgreSQL the order by the transaction's number (`999` before `1000`), not by its
  text or by the position alone.
* **[verified]** 150 commits one after the other, two other sessions with write transactions of 1 to 20 ms, `NotifyFeed`, PostgreSQL 16, three runs, commit → projected. The
  measurement of Tarol Meridian itself (6 slow changes of 150) was not repeated **[unverified]**.

| | p50 | p95 | max | over 200 ms |
|---|---|---|---|---|
| before | 8 ms | 1,008 ms | 1,016 ms | 17, 24, 31 of 150 |
| after | 10 to 11 ms | 29 to 32 ms | 186 to 387 ms | 1, 1, 0 of 150 |

### 35.4 Suppressions and analyzer configuration

None.

### 35.5 Skill evaluation checklist (`tarol-queries-npgsql`)

* Task: "the new list answers 503 for minutes after the deployment, nothing fails". Expected: look for the oldest open transaction of the server (`pg_stat_activity`,
  `backend_xid IS NOT NULL`). Mistake to avoid: serving the list while it builds.
* Task: "test a projection on a shared PostgreSQL". Expected: catch up until the position of the commit. Mistake to avoid: one `CatchUp()` and `State.ShouldBe(Current)`.

## 36. A list is searched by part of a text (Tarol-Svelte BC-30, Tarol Atlas, 2026-12-31)

A list could be filtered by a value and a range only. A box above a list, or a field that picks one of a thousand rows, had to load the rows and look through them in the
browser, or needed `Tarol.Search` with its own index, checkpoint and access rule.

### 36.1 Design

```csharp
[Endpoint("GET /components")]
public sealed record Components([Contains(nameof(ComponentRow.Name), nameof(ComponentRow.Key))] string? Q, ComponentState? State) : IQuery<ComponentRow>;
```

* `?q=übung` lists the rows where the name **or** the key contains the text, together with every other filter, the caller's scope, the sort, the pages, `count` and `facets`.
* **Upper and lower case are equal, nothing else is**: `É` is `é` but not `e`, `ß` is `ẞ` but not `ss`, and a letter with its accent as a character of its own is not the
  composed one. `%`, `_` and `\` are ordinary characters. A column that is null never matches.
* **Not `ILIKE`**, which was the plan: the text columns of a read table are `COLLATE "C"`, where `ILIKE` and `lower()` know the letters A to Z only, so `übung` did not find
  `Übung` **[verified]**. The statement folds both sides with the ICU collation `und-x-icu`, which doesn't depend on the locale of the database, and compares them with
  `strpos`, which has no wildcards to escape: `strpos(translate(lower("name" COLLATE "und-x-icu"), 'ς', 'σ'), …) > 0`. ICU writes a `Σ` at the end of a word as `ς`, and the
  part of a word must not depend on that, hence the `translate`.
* `TextFilter.Holds` is the same comparison in memory. Compared code point by code point, PostgreSQL 16 and .NET 11 agree on every character but `İ` (U+0130), which .NET
  leaves as it is; `Holds` writes it as PostgreSQL does. With `InvariantGlobalization`, .NET lacks a few letters that Unicode added lately **[verified]**.
* A text of more than 100 characters is 400 `Length`, one with U+0000 400 `Format`, both under the request's own name. An empty text searches nothing, so a cleared box
  lists everything. The cursor belongs to its text and its columns.
* **No index.** The database reads the tenant's rows, or those the other filters leave. 100,000 rows of one tenant with two searched columns, nothing found: 0.18 to 0.20 s, on
  one core beside other work; `ILIKE`, for comparison, 0.04 s **[verified]** (PostgreSQL 16, a table with these two columns and an id only). Enough for some ten thousand rows. Beyond that, or for ranked
  results and typing mistakes: `Tarol.Search`.
* **Not cached** ([caching.md §21](caching.md)).

### 36.2 Public API and behaviour changes

* New in `Tarol.Queries`: `ContainsAttribute(params string[] members)`, `TextFilter(Text, Columns)` with `MaxLength`, `Member` and `Holds`, `ListQuery.Texts`,
  `ListQueryPlan<TRow>.Texts`. A `FindingRule` may select with `Texts` too.
* New in `Tarol.Changes.AspNetCore`: `QueryParameter.MaxLength`; the OpenAPI parameter has `maxLength: 100`, and its description names the columns.
* New TQRY005 messages: a `[Contains]` member that is no nullable `string`, that is also a claim, a route value or a bound, or that names no text of the row.
* An `IReadModelStore<TRow>` of your own must apply `ListQueryPlan<TRow>.Texts`; one that uses `ListQueryPlan<TRow>.Matches` does already.
* **PostgreSQL must be built with ICU**, but only for a list that is searched: the official images and the packages of the distributions are. Without it the search fails with
  `collation "und-x-icu" … does not exist` (42704). A database whose encoding ICU can't use, such as `SQL_ASCII`, says the same; `UTF8` works.
* The text is part of the address, so access logs and proxies see it, as with every filter. Behind `[Contains]` on a personal column, people type names.
* No schema change, no new version of a projection. Existing lists, cursors and cache keys stay as they are.

### 36.3 Tests **[verified]**

* `TextCases`: 24 titles and 23 texts with what each finds. `TextTests` runs them in memory and in PostgreSQL, compares pages, totals, facets and ETags, and finds every
  letter below U+2C00 by its other case. Red with `ILIKE` before.
* `DateFilterEndpointTests` (the endpoint, its refusals and the document), `NulTextTests` (PostgreSQL), eight TQRY005 cases, the `lists` snapshot,
  `FindingTests.A_rule_may_select_by_part_of_a_text`, and one check in each AOT smoke app.

### 36.4 Suppressions and analyzer configuration

None.

### 36.5 Skill evaluation checklist (`tarol-list-endpoints`)

* Task: "a search box above the components, by name or key". Expected: `[Contains(nameof(Row.Name), nameof(Row.Key))] string? Q`. Mistakes to avoid: an endpoint of one's own
  with `ILIKE`, loading all pages and looking through them in the browser, `Tarol.Search` for a list of a few thousand rows.
* Task: "the search is slow, there are two million rows". Expected: `Tarol.Search`, or another filter that leaves few rows. Mistake to avoid: an index added to the read table by hand.

## Tatalu round 3

Public API and behaviour changes of this family in round 3 are listed item by item in [tatalu-round-3.md](tatalu-round-3.md).
