# Operations: evaluation (step 15 design)

This note evaluates [operations.md](../architecture/operations.md). It covers:
* the inventory of the old code and of what Tarol-Net already has;
* metrics: meters, names, the cost of instruments, and gauges over the database;
* health checks: the base framework, groups and thresholds, the AOT size;
* the admin entry for dead letters and dead jobs: paging, re-drive, discard, audit;
* schema upgrades beyond version 1, probed on a populated database with writers committing;
* retention of the dead tables and the drop of old read-model versions;
* OpenTelemetry: sources, meters and the Npgsql spans of an idle worker;
* several runners of one projection;
* the owner's answers, and what PRs 15-0 and 15A–15D must do.

**Design only**: this PR changes no package code. Probe and output: [`probes/operations/`](probes/operations/),
[`output.txt`](probes/operations/output.txt), the inventory [`inventory.md`](probes/operations/inventory.md). Labels as in the
[conventions](../architecture/conventions.md). Source of the old code: `CLorat/Tarol@6a62f81`.

## 0. Summary

* **The old code has nothing to migrate** **[verified by reading]**:
  * `src/Diagnostics/Diagnostics.HealthChecks` and `Diagnostics.OpenTelemetry` are empty project files (4 lines, no source);
  * one connection-flag `IHealthCheck` of the old backplane, already replaced in step 11;
  * the `Tarol.Sagas` activity source, already carried over in step 9;
  * no meter, no source-generated log, no schema version, no retention; the template's `Tarol.Migrations` does not exist.
* **Decided** (O-1 … O-8):
  * **Metrics** (O-1): one meter per package named like its `ActivitySource`, `tarol.<area>.<what>` with UCUM units, durations
    as histograms in seconds, tags without the tenant, `IMeterFactory`. Database numbers are observable gauges over a **snapshot
    polled every 15 s**, never a query per scrape.
  * **Health** (O-2): Microsoft's `IHealthCheck` in three groups. `live` is the process, `ready` its dependencies, `tarol` the
    backlogs; a backlog never fails readiness.
  * **Admin** (O-3): keyset paging, filters and `Discard` on the ports, `IDeadLetterAdmin`, an audit row in the same statement,
    `MapTarolAdmin(prefix, policy)` with a required policy.
  * **Schema** (O-4): versioned steps run by `EnsureSchema` under a polled session advisory lock, with `lock_timeout` and retries;
    `schema_version.compatible_from` lets old and new code share a schema; `UpgradeScript(from)` and `VerifyOnly` for migration
    tools.
  * **Retention** (O-5): dead letters are kept until a human acts, with an optional `tarol.purge-dead`; `DropVersion` stays
    explicit, with a `lock_timeout`.
  * **Tracing** (O-6): guidance only, `Tarol.*` wildcards. Tarol's own data sources skip root Npgsql commands by default, and a
    new `Tarol.Changes` source makes one span per pipeline run.
  * **Packages** (O-7): a new **`Tarol.Operations`** with contracts in `Tarol.Persistence`. Five PRs: 15-0 (the SignalR test
    fix), 15A–15D.
  * **Projections** (O-8): one runner per projection version behind a session advisory lock, on by default.
* **Measured** (4 cores, PostgreSQL 17 in Docker on the same host, SDK 11.0.100, JIT Release and Native AOT):
  * **Instruments:** `Counter.Add` 1.9 ns, 10.8 ns with a listener; `Histogram.Record` 3.2 / 7.5 ns; a disabled
    `[LoggerMessage]` 7.5 ns. About 10 ppm of a 1.8 ms commit.
  * **Gauges:** today's `Pending` (`count(*)`) takes 32 ms at 1,000,000 outbox rows, and run in a gauge callback it blocks the
    exporter 32 ms per scrape. One snapshot round (7 numbers) costs 1.2–1.7 ms at any size; a scrape of the cached gauges 1 µs.
  * **Health:** a report over the snapshot costs 9 µs natively. Native AOT, all with 0 IL warnings: 10.75 MB; +177 KB with the
    health-check package; +6.6 MB with ASP.NET Core, Kestrel and `MapHealthChecks`.
  * **Schema:**
    * 6 concurrent `EnsureSchema` on an empty database fail 99–100 of 120 times (`23505`);
    * a blocking advisory lock plus `CREATE INDEX CONCURRENTLY` deadlocks 100 of 120 times (`40P01`); a polled lock gives 0;
    * old code refuses a version 2 schema;
    * on 1,000,000 events with 4 writers: `ADD COLUMN` 5–12 ms (worst commit 8 ms), a volatile default 5.6 s (commits blocked 5.3 s),
      `CREATE INDEX` 370 ms (commits blocked 370 ms), `CONCURRENTLY` 0.44 s (worst commit 11 ms);
    * behind a 3 s reader, commits wait 2.9 s, or 206 ms with `lock_timeout` 200 ms and retries.
  * **Dead letters:** the three ports return their first page only; keyset paging reaches all 250; a discard plus its audit is one
    statement.
  * **Retention:** an hourly purge that finds nothing scans 21–37 ms without a `dead_at` index and 0.6–0.8 ms with one.
  * **DropVersion:** behind a 3 s reader the drop waits 2.8 s, and a reader arriving meanwhile waits 2.6 s, then `42P01`; with
    `lock_timeout` 200 ms the drop gives up after 203 ms and readers do not wait.
  * **Tracing:** an idle worker makes 51 root Npgsql spans/s (4.4 million a day); with the filter, 0.
  * **Runners:** 4 runners of one projection waste 591 of 791 batches (75 %) and take 2.55 s; gated, 0 wasted, 1.62 s.
* **Found** (§5):
  * the store's `EnsureSchema` has no lock and refuses newer schemas;
  * a blocking advisory lock deadlocks `CONCURRENTLY`;
  * an interrupted `CONCURRENTLY` build leaves an invalid index that `IF NOT EXISTS` keeps;
  * `Pending` is a full count;
  * dead-letter ports cannot page or discard;
  * the dead tables have no `dead_at` index;
  * `DropVersion` has no `lock_timeout`;
  * the sample leaves `Tarol.Sagas` out of its traces;
  * `Tarol.Security`'s counter has no unit and no `IMeterFactory`;
  * the pipeline has no span;
  * `UseNpgsqlReadModels` needs an `NpgsqlDataSource` in DI that `UseNpgsqlStore(Func<…>)` does not register;
  * the SignalR reconnect test waits a fixed 300 ms.

## 1. Inventory **[verified by reading]**

Condensed; every file:line is in [`inventory.md`](probes/operations/inventory.md).

| Where | What | Verdict |
|---|---|---|
| `CLorat/Tarol` `src/Diagnostics/Diagnostics.{HealthChecks,OpenTelemetry}/*.csproj` | empty project files | nothing to migrate (plan line 54) |
| `CLorat/Tarol` `Messaging.Backplane/MessagingBackplaneHealthCheck.cs:5-15` | `IHealthCheck` on a connection flag; the abstractions as a NuGet reference (`Directory.Packages.props:46`) | the shape survives as the `IsListening` input of `ready` |
| `CLorat/Tarol` `Sagas/Internals/SagaInternals.cs:44-53` | `ActivitySource "Tarol.Sagas"` | carried over in step 9 |
| `CLorat/Tarol` `templates/TarolSolution/…/Program.cs` | `AddNpgSql` (third-party), EF Core `AddDbContextCheck`, `Tarol.Migrations` (missing) | not migrated (D-14, plan) |
| Tarol-Net meters | `Tarol.Caching` (`IMeterFactory`, `{page}`, `By`), `Tarol.Security` (static `new Meter`, no unit) | the naming pattern; Security aligned in 15B |
| Tarol-Net sources | `Tarol.Sagas`, `Tarol.Jobs`, `Tarol.Queries`, `Tarol.Messaging` (+ transports) | no `Tarol.Changes` |
| Tarol-Net logs | 1001–1002, 9001–9011, 11001–11415, 12001–12103, 14001–14010 | none in the pipeline or the store |
| `NpgsqlSchema.cs:12` `Version = 1`; `NpgsqlAggregateStore.cs:103-110` | one script, re-run at every start, **no lock**, refuses a newer version | §3.1 |
| `NpgsqlBus.cs:92-125`, `NpgsqlMessageDeadLetters.cs:44-60` | bus version 1 under an xact lock; `messages_dead` without a version | §3.1 |
| `IOutbox.DeadLetters(max)`, `IJobRows.DeadJobs(max)`, `IMessageDeadLetters.List(max)` | the first page; `Redrive(id)` / `Take(id)`; no discard | §3.2 |
| `IOutbox.Pending` (`count(*)`), `IJobRows.Overdue`, `NpgsqlBus.Pending(subscription)`, `NpgsqlProjectionPositions.IsListening`, `ProjectionHost.Conflicts` | the numbers that exist | inputs of the snapshot |
| `NpgsqlReadModels.DropVersion` | in-process "in use" check, no `lock_timeout` | §4.6 |
| `MaintenanceTask`, `IMaintenanceHost` (14C) | a contract in `Tarol.Persistence` run by `Tarol.Jobs` | the pattern for the contracts of O-7 |
| `samples/Sagas` | `/health` returns "ok"; traces without `Npgsql` and without `Tarol.Sagas` | 15D |

**Base framework [verified]** (`~/.dotnet/shared/*/11.0.0`): `Microsoft.NETCore.App` has `Microsoft.Extensions.Diagnostics.Abstractions`
(`IMeterFactory`) and `System.Diagnostics.DiagnosticSource`. Only `Microsoft.AspNetCore.App` has `…Diagnostics.HealthChecks(.Abstractions)`
and `Microsoft.AspNetCore.Diagnostics.HealthChecks`.

## 2. Candidates

### 2.1 Metrics (question 1; O-1)

| | **per package + snapshot** (O-1) | one `Tarol` meter | per package, gauges query live |
|---|---|---|---|
| meters | `Tarol.Changes`, `.Sagas`, `.Jobs`, `.Queries`, `.Messaging`, `.Caching`, `.Security`, `.Operations` (= the source names) | `Tarol` | per package |
| configuration | `AddMeter("Tarol.*")` | `AddMeter("Tarol")` | `AddMeter("Tarol.*")` |
| existing meters | unchanged | `Tarol.Caching`, `Tarol.Security` renamed (a behaviour change) | unchanged |
| DB numbers per scrape | 1 µs (cached) | 1 µs | 32 ms at 1M rows (`count(*)`), 0.4 ms (`min(due_at)`), per process, synchronously |
| freshness | ≤ 15 s (configurable) | ≤ 15 s | the scrape |

Names follow the OpenTelemetry conventions: lowercase dotted names, UCUM units (`s`, `By`, `{row}`), histograms for durations in
seconds, no `_total`. Semantic-convention names (`messaging.process.duration`, `db.client.operation.duration`) belong to the
transports' and Npgsql's own instrumentation. Tarol's names are Tarol's.

### 2.2 Health checks (question 2; O-2)

| | **`IHealthCheck` in `Tarol.Operations` (shared framework)** (O-2) | `IHealthCheck` via NuGet in worker packages | own interface |
|---|---|---|---|
| dependency | `FrameworkReference Microsoft.AspNetCore.App` (allowed: not a NuGet package) | `Microsoft.Extensions.Diagnostics.HealthChecks.Abstractions` 11.0.0 in Sagas, Jobs, Queries | none |
| Native AOT **[verified]** | 17.36 MB with Kestrel + `MapHealthChecks` (+6.6 MB), 0 IL warnings | 10.93 MB (+177 KB), 0 IL warnings | 10.75 MB |
| Kubernetes / Aspire | `MapHealthChecks` endpoints, `WithHttpHealthCheck` | the app maps them | the app adapts |

Readiness vs backlogs **[verified]** (`selftest health`). A stuck reaction (10 min), 3 dead letters, a job 2 min overdue and a
projection 45 s behind give `tarol`: Unhealthy / Degraded / Degraded / Degraded, while `live` stays Healthy. If those checks were
readiness, the API pods would leave the load balancer while only the worker can drain the backlog.

### 2.3 Admin entry (question 3; O-3)

| | **library API + endpoints** (O-3) | library API only | endpoints, audit as an event |
|---|---|---|---|
| paging | keyset (`id > after`), `Limit ≤ 200`, `Tenant`, `Name` | the same | the same |
| re-drive | by id; by filter ≤ 1,000 | the same | the same |
| discard | `Discard(id)` (new) | the same | the same |
| audit | `operations_audit` row in the same statement + log | the same | event on a system stream `tarol.operations`: needs a stream type and codec registration in every app |
| HTTP | `MapTarolAdmin(prefix, policy)`, policy required | each app writes its own | as recommended |

rest.md §8 named "an `[Endpoint]` with a role". Dead letters are not aggregates and a re-drive is not a change, so the generated
change entries do not fit. The admin endpoints are plain minimal-API endpoints with an authorization policy (fail closed: no
policy, no mapping).

### 2.4 Schema upgrades (question 4; O-4)

| | **steps in `EnsureSchema`** (O-4) | migration tool only | today's script |
|---|---|---|---|
| concurrent first start | 0 failures (polled lock) **[verified]** | the tool's | 99–100 of 120 fail **[verified]** |
| rolling deploy | `compatible_from` **[verified]** | the tool's discipline | old code refuses **[verified]** |
| `CONCURRENTLY` | outside a transaction, invalid leftovers dropped **[verified]** | the tool's | impossible (one implicit transaction) |
| locks | `lock_timeout` 2 s + retries | the tool's | none: a DDL behind a reader blocks every commit |
| tool users | `UpgradeScript(from)`, `VerifyOnly` | yes | `Script()` |

### 2.5 Retention and drops (question 5; O-5)

| | **keep dead letters; drops explicit** (O-5) | retention 30 days by default | also schedule drops |
|---|---|---|---|
| dead letters | kept; optional `DeadRetention` → `tarol.purge-dead` | deleted after 30 days, logged | kept |
| `DropVersion` | explicit (QR-3), `lock_timeout` + retries, listed in the admin | explicit | a system job N days after the successor is current |
| risk | a table grows until a human acts (Degraded in `tarol`) | an unhandled failure disappears silently | a still-running old process loses its table (`42P01`, §4.6) |

### 2.6 OpenTelemetry (question 6; O-6)

| | **guidance + root filter** (O-6) | `Tarol.OpenTelemetry` | guidance only |
|---|---|---|---|
| dependency | none | OpenTelemetry in a Tarol package | none |
| idle Npgsql spans **[verified]** | 0 (filter on Tarol-built data sources) | 0 if it configures the filter | 51/s unless the app filters |
| configuration | `AddSource("Tarol.*", "Npgsql")`, `AddMeter("Tarol.*", "Npgsql")` | `AddTarolInstrumentation()` | as recommended |

### 2.7 Packages (question 7; O-7)

| | **`Tarol.Operations` + contracts** (O-7) | `Tarol.Diagnostics` | no new package |
|---|---|---|---|
| graph | `Tarol.Operations` → `Tarol.Persistence` (+ shared framework); packages register `OperationsSignal`, `IDeadLetterSource` | the same | `Tarol.Changes.AspNetCore` → Sagas, Jobs, Messaging contracts (upward) |
| workers without HTTP | snapshot and gauges still work; checks need the shared framework | the same | — |

### 2.8 Projection runners (question 8; O-8)

| | **gate on by default** (O-8) | guard only | gate opt-in |
|---|---|---|---|
| 4 runners, 200,000 events **[verified]** | 1.62 s, 0 wasted | 2.55 s, 591 of 791 batches wasted | as either |
| take-over after a crash | when the session ends (the lock dies with it) | immediate (no lock) | — |

## 3. The scenarios as probed **[verified]** ([`output.txt`](probes/operations/output.txt) §1, §3: JIT and Native AOT)

### 3.1 Schema (`selftest schema`, 11 of 11 on both)

| Check | Result |
|---|---|
| today's `EnsureSchema`, 6 at once on an empty schema, 20 rounds | 99 (JIT) / 100 (AOT) of 120 fail, `23505 pg_namespace_nspname_index` |
| the upgrader with a **blocking** `pg_advisory_lock` | 100 of 120 fail, `40P01`: the waiters are transactions `CREATE INDEX CONCURRENTLY` waits for |
| the upgrader **polling** `pg_try_advisory_lock` every 100 ms | 0 failures; the 3 steps ran once |
| old code (knows 1) on a version 2 schema | today: `InvalidOperationException` ("has version 2; … knows version 1") |
| `compatible_from` 1, schema 4, code knows 1 | starts, runs no step |
| `compatible_from` 3, code knows 2 | refuses, with both numbers |
| today's `EnsureSchema` re-run 95 times in 10 s while 4 writers commit | no failure; commits p50 3.0 ms, p99 6.7 ms, max 22 ms |
| populated store, two upgraders at once, a writer committing | steps ran once (3 + 0), both at version 4, indexes valid |
| `CREATE INDEX CONCURRENTLY` in a transaction | `25001` |
| an interrupted `CONCURRENTLY` build (statement timeout) | an **INVALID** index remains; the upgrader drops it and builds it again |

### 3.2 Dead letters (`selftest dead`, 9 of 9 on both)

| Check | Result |
|---|---|
| `IOutbox.DeadLetters(100)` of 250 | ids 1…100; no cursor: 101–250 unreachable |
| `IJobRows.DeadJobs(max)`, `IMessageDeadLetters.List(max)` (120 rows) | the same shape, 100 of 120 |
| keyset paging with tenant and reaction filters | 100 + 100 + 50 |
| `IOutbox.Redrive(id)` | the row is back, due now; an audit row is a second statement today |
| discard + audit in one statement (`DELETE … RETURNING` → `INSERT`) | 1 audit row with actor, action, target, reaction and tenant |
| `dead_at` indexes on `outbox_dead`, `jobs_dead`, `messages_dead` | none |

### 3.3 Health (`selftest health`, 3 of 3; 4 of 4 with `WithWeb`)

| Check | Result |
|---|---|
| snapshot after a catch-up | database up, lag 0 s, no dead letters |
| stuck reaction 10 min, 3 dead, job 2 min overdue, projection 45 s behind | oldest 601 s, dead 3, overdue 122 s, lag 46 s |
| `HealthCheckService` over the snapshot | backlog checks Unhealthy/Degraded, `live` Healthy; 30 µs (JIT) / 9 µs (AOT) per report |
| Kestrel `MapHealthChecks` | `/health/live` 200, `/health/ready` 503 (the probe still tagged the backlog checks `ready`; O-2 moves them to `tarol`) |

### 3.4 Spans (`selftest spans`, 2 of 2 on both)

| Npgsql tracing | idle worker, 10 s | 20 creations + 20 changes with reactions, 3 s |
|---|---|---|
| default | 514–515 root Npgsql spans (51/s) | 92–122 child, 232–251 root Npgsql; 20 `Tarol.Sagas` roots |
| `ConfigureCommandFilter`/`ConfigureBatchFilter(_ => Activity.Current is not null)` | **0** | 104–128 child Npgsql; the pipeline's own commands (no span: no `Tarol.Changes` source) are gone |

## 4. Measurements **[verified]** ([`output.txt`](probes/operations/output.txt); 4 cores, 15 GB, SDK 11.0.100, PostgreSQL 17 with default settings in Docker on the same host, Npgsql 10.0.3; JIT runs in Release)

### 4.1 Instruments on the hot path (§2 JIT, §9 Native AOT)

| operation | JIT, no listener / listener | Native AOT, no listener / listener |
|---|---|---|
| `Counter<long>.Add(1, 2 tags)` | 1.90 / 10.8 ns | 7.67 / 13.7 ns |
| `Histogram<double>.Record(v, 2 tags)` | 3.15 / 7.47 ns | 5.15 / 6.39 ns |
| `[LoggerMessage]` Debug, disabled | 7.52 ns | 3.87 ns |
| one commit (1 event) | p50 1.77 ms, p99 5.29 ms | p50 1.78 ms, p99 3.22 ms |

A counter and a histogram per commit with a listener: 10–11 ppm of the p50 commit.

### 4.2 Gauges (§4): 1,000,000 events, 10,000 job rows

| outbox rows | `count(*)` (`Pending`) | `count(*) WHERE head` | oldest due head | `reltuples` | `count(*)` dead (rows/100) | snapshot (7 numbers) |
|---|---|---|---|---|---|---|
| 0 | 0.45 ms | 0.37 ms | 0.50 ms | 0.45 ms | 0.25 ms | 1.43 ms |
| 10,000 | 0.90 ms | 0.61 ms | 0.54 ms | 0.34 ms | 0.32 ms | 1.15 ms |
| 100,000 | 6.93 ms | 2.84 ms | 0.41 ms | 0.30 ms | 0.37 ms | 1.20 ms |
| 1,000,000 | 32.4 ms | 76.1 ms | 0.36 ms | 0.22 ms | 0.94 ms | 1.68 ms |

* Lag as an event count (500,000 behind): 60 ms; lag in seconds (two index lookups): inside the snapshot.
* `IJobRows.Overdue` at 10,000 rows: 0.46 ms.
* A scrape of 6 cached gauges: 987 ns. A gauge that runs `Pending` at 1,000,000 rows: 31.8 ms per scrape, on the exporter's thread.
* `reltuples` is −1 (shown 0) before the first `ANALYZE`: the estimate is a size, not an alert signal. The alert signal is the age
  of the oldest due head.

### 4.3 Schema changes on 1,000,000 events (363 MB) with 4 writers (§5)

| step | DDL time | commit p50 | p99 | max |
|---|---|---|---|---|
| baseline, no DDL | — | 3.57 ms | 7.48 ms | 9.45 ms |
| `ADD COLUMN x text NULL` | 11.5 ms | 3.00 | 6.00 | 7.90 |
| `ADD COLUMN y integer NOT NULL DEFAULT 0` | 4.91 ms | 3.12 | 6.29 | 6.90 |
| `ADD COLUMN z uuid … DEFAULT gen_random_uuid()` (rewrite) | 5,595 ms | 2.91 | 52.8 | **5,347** |
| `CREATE INDEX` | 370 ms | 3.18 | 370 | **372** |
| `CREATE INDEX CONCURRENTLY` | 439 ms | 3.26 | 8.58 | 10.8 |
| `CREATE INDEX CONCURRENTLY` on `outbox_dead`, 100,000 rows | 63.4 ms | 3.08 | 5.97 | 8.05 |
| `ADD COLUMN` behind a 3 s reader | 2,910 ms | 3.20 | 2,897 | **2,898** |
| the same, `lock_timeout = 200ms`, retried | 3,028 ms | 3.03 | 24.8 | 206 |

### 4.4 Retention of the dead tables, 200,000 rows each (§6)

| table | `dead_at` index | purge of 100,000 (batches of 1,000) | per batch | next run, nothing to purge |
|---|---|---|---|---|
| `outbox_dead` | no / yes | 708 / 781 ms | 7.0 / 7.7 ms | 33.3 / **0.78** ms |
| `jobs_dead` | no / yes | 730 / 819 ms | 7.2 / 8.1 ms | 37.1 / **0.68** ms |
| `messages_dead` | no / yes | 3,405 / 3,808 ms | 34 / 38 ms | 21.3 / **0.59** ms |

### 4.5 Several runners of one projection, 200,000 events, batch 1,000 (§8 JIT, §9 Native AOT)

| runners | gate | JIT | AOT | batches run | refused (wasted) |
|---|---|---|---|---|---|
| 1 | none | 2.17 s | 1.86 s | 200 | 0 |
| 2 | none | 1.87 s | 2.10 s | 396 / 399 | 196 / 199 |
| 4 | none | 2.55 s | 2.67 s | 791 / 780 | 591 / 580 |
| 2 | advisory lock | 1.61 s | 1.82 s | 200 | 0 |
| 4 | advisory lock | 1.62 s | 1.71 s | 200 | 0 |

O-8 was asked with an earlier JIT run of the same bench (1.98 / 1.71 / 2.26 s, 198 and 592 wasted, gated 1.51 s); `output.txt`
is the run of record. The gated runs are faster than one runner because they run after it, on a warm table and cache.

### 4.6 `DropVersion` while another session reads the old table for 3 s (§7)

| drop | result | a reader arriving meanwhile |
|---|---|---|
| today's `DropVersion` | 2,809 ms, dropped | waited 2,612 ms, then `42P01` |
| `DROP TABLE` with `lock_timeout = 200ms` | 203 ms, `55P03` | waited 1.9 ms, read |

### 4.7 Native AOT builds (§3)

| build | IL warnings | binary |
|---|---|---|
| no health checks | 0 | 10,751,592 bytes |
| + `Microsoft.Extensions.Diagnostics.HealthChecks` 11.0.0 | 0 | 10,928,344 bytes |
| + ASP.NET Core shared framework, Kestrel, `MapHealthChecks` | 0 | 17,359,320 bytes |

## 5. Found while probing

1. **Concurrent first starts fail.** The store's `EnsureSchema` takes no lock. Six processes on an empty database (an Aspire
   AppHost starting API and worker together) fail 99–100 of 120 starts with `23505` on `CREATE SCHEMA IF NOT EXISTS`. The bus and
   the read models already take a transaction-level advisory lock.
2. **A blocking advisory lock deadlocks `CREATE INDEX CONCURRENTLY`.** `CONCURRENTLY` waits for every older transaction, and a
   session blocked in `pg_advisory_lock` is one. Waiters must poll `pg_try_advisory_lock`.
3. **An interrupted `CONCURRENTLY` build leaves an INVALID index** that `CREATE INDEX … IF NOT EXISTS` then keeps for ever. A
   step must drop an invalid index of its name first.
4. **Old code refuses a newer schema**: the rolling-deploy blocker that `compatible_from` removes.
5. **`Pending` is a full count**: 32 ms at 1,000,000 rows and no notion of age. The oldest due head is an index lookup (0.4 ms)
   and the signal an alert needs.
6. **Observable-gauge callbacks are synchronous**: a database query in one is sync over async on the exporter's thread.
7. **Dead-letter ports return only their first page and cannot discard.**
8. **The dead tables have no `dead_at` index**: retention scans them every run.
9. **`DropVersion` has no `lock_timeout`**: it waits behind readers and makes new readers wait behind it; it also checks "in use"
   only for its own process.
10. **The pipeline has no span**: with the root filter, a change outside HTTP, a reaction or a job has no trace at all.
11. **`Tarol.Security`'s counter** has no unit and uses a static `Meter`, unlike `Tarol.Caching`'s `IMeterFactory`.
12. **The sample's worker traces leave out `Tarol.Sagas`** (only the broker's, the producer's, `Tarol.Queries` and `Tarol.Jobs`).
13. **`UseNpgsqlReadModels` resolves `NpgsqlDataSource` from DI**, which `UseNpgsqlStore(Func<IServiceProvider, NpgsqlDataSource>)`
    does not register. Documented in 15D, or registered by 15B.
14. **`PushTests.After_a_reconnect_the_subscriptions_are_replayed`** waits a fixed 300 ms "for the replay on Reconnected". Under
    load the replay takes longer, the message goes out before the server knows the subscription, and `Until` times out. Fix:
    publish a marker every 200 ms until the first one arrives (bounded by the event, 15 s cap), then assert (15-0).
15. **`PushTests.A_connection_that_closes_again_while_the_client_restarts_is_started_again`** failed once in CI (2026-12-04,
    `InvalidOperationException: … connection is not active`): it waited only for `Connected`, but the connection the server is
    about to abort is `Connected` for a moment too, and the marker was published into it. Fix: also wait until a connection
    after the aborted one arrived (`AbortNext` below 0). With a 500 ms delay before the abort the old wait fails every time and
    the new one passes (3 of 3) **[verified]**; the client's restart was never at fault.

## 6. Decided design (sketch for 15-0 and 15A–15D; names final in the PRs)

### 6.1 Contracts in `Tarol.Persistence` (15B)

```csharp
// one part of the operations snapshot: a package registers it as a singleton (like MaintenanceTask)
public sealed record OperationsSignal(string Meter, string Name, string Unit, string Description,
    Func<IServiceProvider, CancellationToken, Task<IReadOnlyList<SignalValue>>> Read);
public readonly record struct SignalValue(double Value, string? TagName = null, string? TagValue = null);

// a kind of dead letters the admin entry pages, re-drives and discards
public interface IDeadLetterSource
{
    string Kind { get; }                                   // "reactions", "jobs", "messages"
    Task<DeadLetterPage> List(DeadLetterQuery query, CancellationToken cancellationToken);
    Task<bool> Redrive(long id, string actor, CancellationToken cancellationToken);
    Task<bool> Discard(long id, string actor, CancellationToken cancellationToken);
}
public sealed record DeadLetterQuery(long After = 0, int Limit = 50, Option<Id<ITenant>> Tenant = default, string? Name = null);
```

The ports get the same paging: `IOutbox.DeadLetters(DeadLetterQuery)` and `Discard(id)`, `IJobRows.DeadJobs(DeadLetterQuery)` and
`Discard(id)`, `IMessageDeadLetters.List(DeadLetterQuery)` and `Discard(id)`. The `max` overloads stay. Also on the ports:
`IOutbox.OldestDue()`, the age signal; `Pending` stays and is documented as a count.

### 6.2 Schema upgrades (15A)

* `NpgsqlSchema.Steps` (and `NpgsqlBusSchema.Steps`, the `messages_dead` steps): `UpgradeStep(Version, CompatibleFrom, Sql,
  Concurrently, Index)`.
* `NpgsqlSchema.Version = 2`. Version 2:
  * `compatible_from` on `schema_version`;
  * `outbox_dead (dead_at)` and `jobs_dead (dead_at)` built `CONCURRENTLY`;
  * `operations_audit (id, at, actor, action, target, detail jsonb)`.
* `messages_dead` gets its own `schema_version`, a `dead_at` index and `operations_audit` in its schema.
* `EnsureSchema` follows §4 of the concept note: polled session lock, the version 1 script only on an empty schema, steps with
  `lock_timeout` (option, 2 s) and up to 5 retries, the bump in the step's transaction, the `compatible_from` check.
* `NpgsqlStoreOptions.Schema` → `SchemaMode` `Upgrade` (default) | `VerifyOnly`. `NpgsqlSchema.UpgradeScript(schema, from)`
  returns the SQL of the steps after `from`.
* Logs 8001–8005: step applied, step retried (lock timeout), invalid index dropped, newer compatible schema, refused.
* A test fixture "version 1 database": the released version 1 script, populated, then upgraded by the new code, with the contract
  suite run afterwards.

### 6.3 Instruments, logs, traces, gate (15B)

* The instruments of the concept note's §2, each package on its own meter from `IMeterFactory` (an optional `IMeterFactory`
  parameter where today a type is constructed without DI, as `MemoryPageCache` does).
* `Tarol.Changes`: `ActivitySource "Tarol.Changes"` (`change <Name>`, Internal, tags `tarol.change`, `tarol.outcome`) and logs
  7001–7003.
* The root filter on the data sources Tarol builds (`UseNpgsqlStore(connectionString)`, the bus from a connection string), with
  the option `TraceRootCommands` (default false).
* `Tarol.Queries.Npgsql`: the projection gate (`NpgsqlReadModelOptions.SingleRunner`, default true; session
  `pg_try_advisory_lock(hashtext('tarol.projection:<schema>:<name>:<version>'))`, retry every 1 s), and `DropVersion` with
  `lock_timeout` and retries.
* `Tarol.Security`: the unit `{request}` and `IMeterFactory`.
* The signal and dead-letter registrations of each package (reactions, jobs, projections, messages, bus subscriptions).

### 6.4 `Tarol.Operations` (15C)

```csharp
builder.Services.AddTarol(…)
    .UseNpgsqlStore(cs)
    .AddOperations(o => { o.PollEvery = TimeSpan.FromSeconds(15); o.Thresholds.ReactionsDegraded = TimeSpan.FromSeconds(30); o.DeadRetention = null; });
app.MapTarolHealth();                                      // /health/live, /health/ready, /health/tarol
app.MapTarolAdmin("/tarol/admin", policy: "tarol-admin");  // required policy; no policy = no endpoints
```

* `OperationsHost` (a `BackgroundService`) polls the registered signals into a snapshot. The observable gauges (meter
  `Tarol.Operations`) and the checks read the snapshot. A failed poll keeps the last values and marks the snapshot stale; `ready`
  turns Unhealthy after 3 polls.
* The checks:
  * `live`: the process;
  * `ready`: the snapshot is fresh, the schema compatible, `IsListening` where `NpgsqlProjectionPositions` is registered;
  * `tarol`: the thresholds of the concept note's §3.
* `IDeadLetterAdmin`: `List(kind, query)`, `Redrive(kind, id)`, `Redrive(kind, filter, max ≤ 1,000)`, `Discard(kind, id)`,
  `Projections()` (name, version, state, lag, rows, bytes, superseded), `DropVersion(name, version)`. Each writes
  `operations_audit` and a log line (15001–15005) with the actor `ClaimsPrincipal.Identity.Name`.
* The endpoints:

| Method | Path | Does |
|---|---|---|
| GET | `{prefix}/dead/{kind}?after=&limit=&tenant=&name=` | one page + `next` |
| POST | `{prefix}/dead/{kind}/{id}/redrive` | 204, 404 |
| POST | `{prefix}/dead/{kind}/redrive?tenant=&name=&max=` | `{ redriven }` |
| DELETE | `{prefix}/dead/{kind}/{id}` | 204, 404 |
| GET | `{prefix}/projections` | the versions |
| DELETE | `{prefix}/projections/{name}/{version}` | 204, 409 (current, or the lock timed out) |

* `tarol.purge-dead` as a `MaintenanceTask` when `DeadRetention` is set.
* The skill `tarol-operations`, README, `Tarol.Operations.AotSmoke` (0 IL warnings; with `TAROL_PG` a snapshot, a page and a
  re-drive natively), `Tarol.Operations.PackageTests`.

### 6.5 Guide and sample (15D)

* `docs/operations/README.md`:
  * the meters and instruments, the snapshot;
  * health groups and Kubernetes probes;
  * the admin entry;
  * upgrades: rolling deploys, `VerifyOnly`, `UpgradeScript` for a migration tool;
  * OpenTelemetry: `AddSource("Tarol.*", "Npgsql")`, `AddMeter("Tarol.*", "Npgsql")`, parent-based sampling, the root filter on a
    data source the app builds.
* `samples/Sagas`:
  * API and worker with `AddOperations`, `MapTarolHealth`, the AppHost's `WithHttpHealthCheck("/health/ready")`;
  * the admin entry behind a Zitadel role;
  * metrics to OTLP;
  * traces with `Tarol.*` and `Npgsql`.

## 7. Earlier decisions that constrain operations (not re-asked)

| Decision | Text (as recorded) | Consequence here |
|---|---|---|
| P-4 (persistence.md) | shipped versioned idempotent SQL + `EnsureSchema()` | versions become steps; the script stays the version 1 baseline |
| P-5 | tenant first in every key | the audit and dead-letter queries filter by tenant first; no tenant tag on metrics |
| S-5, S-13 (sagas.md) | dead letters in `outbox_dead`, re-driven by a human after 10 attempts | the admin entry is that human's tool; retention is off by default (O-5) |
| M-9 (messaging.md) | `messages_dead` in the consumer's database, re-driven by id | a source per consumer database; its audit lives next to it |
| J-7, J-9 (jobs.md) | `jobs_dead` and re-drive; Tarol's maintenance as system jobs (`MaintenanceTask`) | `tarol.purge-dead` is a `MaintenanceTask`; `IJobRows.Overdue` feeds the snapshot |
| QR-3 (queries.md) | old versions dropped explicitly | `DropVersion` stays explicit (O-5) |
| CA-2, caching.md §17 | `IsListening` public for step 15 | an input of `ready` |
| R-5, R-6 (rest.md) | authorization of changes by roles; checked only with a principal | the admin endpoints are not changes: an ASP.NET Core policy guards them (§2.3) |
| rest.md §8 | row 15 takes the denial counter and the admin entry | the counter gets its unit (15B); the entry is §6.4 |
| D-1, D-14 | no Marten, no EF Core | no EF migrations; schema steps are Tarol's SQL |
| D-15 | Docker for integration tests; Aspire for samples | upgrade tests on Testcontainers; the AppHost probes `/health/ready` |
| conventions | no reflection on AOT paths, no package the shared framework provides, no upward references | `FrameworkReference` for health checks; contracts in `Tarol.Persistence` |
| time.md, TKRN001 | no ambient clock | the poll, thresholds and audit times use the injected `TimeProvider` |

## 8. Plan impact

* **Row 15:** "designed", the split 15-0 and 15A–15D (O-7).
* **Row 16 (data protection):**
  * the audit table holds actors (personal data);
  * dead letters hold payloads (`messages_dead.data`, `last_error` texts);
  * retention and erasure of both belong there;
  * no tenant or subject in metric tags (O-1).
* **Row 17 (release):** the public API baseline must include the new port overloads; the release notes name the schema
  version 2 and its rolling-deploy rule.
* **Row 18 (samples):** ArtFlow runs with `AddOperations`; its AppHost waits on `/health/ready`.

## 9. Owner answers (2026-11-17)

Rounds:
* **Round 1**, after the inventory and the schema, gauge, span and retention probes: O-1, O-4, O-5, O-6.
* **Round 2**, after the AOT sizes, the health, dead-letter and runner probes: O-2, O-3, O-7, O-8.

The prefix O- was free (taken: C-, CA-, D-, J-, M-, P-, Q-, QR-, R-, S-, T-). Not asked because already decided: §7.

| # | Question (with the numbers it was asked with) | Answer |
|---|---|---|
| O-1 | How are metrics organized? (`Counter.Add` 1.9 / 10.8 ns, `Histogram.Record` 3.2 / 7.5 ns, ~10 ppm of a 1.8 ms commit; `Pending` 30 ms at 1M rows, a querying gauge blocks the exporter 33 ms per scrape; a snapshot round 1.2–2.1 ms at any size, a cached scrape 1 µs) | **Per package + snapshot** (recommended): one meter per package named like its `ActivitySource`; `tarol.<area>.<what>`, UCUM units, durations as histograms in `s`, low-cardinality tags (never the tenant), `IMeterFactory`; database numbers as observable gauges over a snapshot polled every 15 s, never a query per scrape. |
| O-2 | How do health checks work? (`IHealthCheck` only in the ASP.NET Core shared framework; AOT 10.75 MB, +177 KB with the package, +6.6 MB with Kestrel, 0 IL warnings; 9 µs per report natively; a backlog must not fail the API's readiness) | **`IHealthCheck`, three groups** (recommended): in `Tarol.Operations` on the ASP.NET Core shared framework; `live` (process), `ready` (database, schema compatible, checkpoint LISTEN), `tarol` (backlogs: reactions 30 s / 5 min, dead letters > 0 Degraded, jobs 1 / 10 min, projection lag 30 s / 5 min; configurable), not part of readiness; `MapTarolHealth()`. |
| O-3 | What is the admin entry? (the three ports return their first page only; keyset paging reaches all 250; no discard; discard + audit in one statement) | **Library API + endpoints** (recommended): keyset paging with filters and `Discard(id)` on the ports, `IDeadLetterAdmin` over reactions, jobs and messages, projection versions with `DropVersion`, `operations_audit` in the same statement + a log line, `MapTarolAdmin(prefix, policy)` with a required policy, re-drive by filter capped at 1,000. |
| O-4 | Schema migrations beyond version 1? (no lock: 99 of 120 concurrent first starts fail; old code refuses version 2; blocking lock + `CONCURRENTLY` deadlocks 100 of 120, polled 0; on 1M events: `ADD COLUMN` 8 ms max commit, volatile default 5.1 s, `CREATE INDEX` 299 ms, `CONCURRENTLY` 11 ms; behind a 3 s reader 2.9 s, with `lock_timeout` 207 ms) | **Versioned steps in `EnsureSchema`** (recommended): version 1 script only on an empty schema, missing steps under a polled session advisory lock, `lock_timeout` 2 s + retries, `CONCURRENTLY` outside a transaction with invalid-index cleanup, `schema_version.compatible_from`, `UpgradeScript(from)`, `VerifyOnly`; additive steps within a major. |
| O-5 | Retention and drops? (purge of 200,000 in 0.6–3 s; a run that finds nothing 17–39 ms without a `dead_at` index, 0.4–0.6 ms with; `DropVersion` waits 2.8 s behind a reader, a new reader waits 2.6 s then `42P01`; with `lock_timeout` 202 ms, readers unaffected) | **Keep dead letters; drops explicit** (recommended): no default retention, optional `DeadRetention` as the system job `tarol.purge-dead` with a `dead_at` index in the version 2 steps; `DropVersion` explicit (QR-3) with `lock_timeout` and retries, listed by the admin entry, never scheduled. |
| O-6 | What does Tarol ship for OpenTelemetry? (an idle worker: 51 root Npgsql spans/s, 4.4 M a day; with the command filter 0, the reactions' commands stay children; wildcards supported) | **Guidance + root filter** (recommended): no package, no OpenTelemetry dependency; `Tarol.*` wildcards; the data sources Tarol builds get the Npgsql root-command filter by default (opt-out); a `Tarol.Changes` ActivitySource, one span per pipeline run. |
| O-7 | Packages and PRs? (contracts in the lowest package as 14C's `MaintenanceTask`) | **`Tarol.Operations`, 15-0 + 15A–15D** (recommended): contracts in `Tarol.Persistence`; 15-0 the SignalR test fix; 15A schema upgrades; 15B instruments, logs, paging, ActivitySource, root filter, gate; 15C `Tarol.Operations`; 15D guide and sample. |
| O-8 | Several workers on one projection? (200,000 events: 1 runner 1.98 s; 2 runners 1.71 s, 198 of 398 batches wasted; 4 runners 2.26 s, 592 of 792 wasted; gated 1.51 s, 0 wasted) | **Advisory-lock gate, on by default** (recommended): a session `pg_try_advisory_lock` per projection version, others retry every second; the checkpoint guard stays. |

## 10. Changes against steps 7–14 (announced here, made in 15-0 and 15A–15D)

| Where | Change | Why |
|---|---|---|
| `Tarol.Persistence` | `OperationsSignal`, `SignalValue`, `IDeadLetterSource`, `DeadLetterQuery`, `DeadLetterPage`; `IOutbox.DeadLetters(DeadLetterQuery)`, `Discard`, `OldestDue`; `IJobRows.DeadJobs(DeadLetterQuery)`, `Discard`; in-memory parity | O-1, O-3 (15B) |
| `Tarol.Persistence.Npgsql` | `NpgsqlSchema.Version = 2` with steps; `EnsureSchema`: lock, no re-run, upgrade, **accepts a newer compatible schema** (behaviour change); `SchemaMode.VerifyOnly`; `UpgradeScript`; logs 8001–8005 | O-4 (15A) |
| `Tarol.Persistence.Npgsql` | `UseNpgsqlStore(connectionString)` builds its data source with the root-command filter (`TraceRootCommands = false`): **fewer Npgsql spans** (behaviour change) | O-6 (15B) |
| `Tarol.Messaging` | `IMessageDeadLetters.List(DeadLetterQuery)`, `Discard`; meter `Tarol.Messaging` | O-1, O-3 (15B) |
| `Tarol.Messaging.Npgsql` | bus and `messages_dead` steps (`messages_dead` versioned, `dead_at` index, audit), the same lock and `compatible_from`; the bus's own data source gets the root filter | O-4, O-6 (15A, 15B) |
| `Tarol.Changes` | meter and `ActivitySource "Tarol.Changes"`; logs 7001–7003 | O-1, O-6 (15B) |
| `Tarol.Sagas`, `Tarol.Jobs`, `Tarol.Queries` | meters with the instruments of the concept note's §2 | O-1 (15B) |
| `Tarol.Queries.Npgsql` | the single-runner gate, **on by default** (behaviour change: one runner per projection version works); `DropVersion` with `lock_timeout` + retries | O-8, O-5 (15B) |
| `Tarol.Security` | `tarol.authorization.denied` gets the unit `{request}` and `IMeterFactory` | O-1 (15B) |
| `Tarol.Operations` (new) | snapshot, gauges, checks, admin API and endpoints, `tarol.purge-dead` | O-2, O-3, O-5 (15C) |
| `tests/Messaging/Tarol.Messaging.SignalR.Tests/PushTests.cs` | the reconnect tests wait for the first delivered marker, not 300 ms | §5 item 14 (15-0) |
| `samples/Sagas` | operations wired; traces with `Tarol.*` and `Npgsql` | 15D |
| `docs/architecture/{jobs,sagas,messaging,queries,caching,persistence}.md` | step 15 pointers ("designed in operations.md") | this PR |
| `Directory.Packages.props` | nothing new: health checks come from the shared framework, no OpenTelemetry in packages | O-2, O-6 |

No change to `IAggregateStore`, `ChangePipeline`'s results, the outbox claim, the job claim or the event codec.

## 11. What the implementation must do (in the decided order)

The PRs stack 15A → 15B → 15C → 15D (15-0 stands alone): **retarget each PR to `main` before its base is merged**, and put a fix
found later into the lowest branch it belongs to.

### PR 15-0 `tests(signalr): wait for the replayed subscription, not 300 ms`
* Both reconnect tests in `PushTests.cs`: after `Connected`, publish a marker every 200 ms until the inbox has one (15 s cap),
  then publish the message under test and assert.
* Run `Tarol.Messaging.SignalR.Tests` 25 times in Release, alone, then the full suite once.

### PR 15A `persistence.npgsql, messaging.npgsql: versioned schema upgrades`
* `UpgradeStep`, `NpgsqlSchema.Steps`, `Version = 2` (§6.2), `UpgradeScript`, `SchemaMode`.
* `EnsureSchema` per §4 of the concept note, for the store, the bus and `messages_dead`.
* Logs 8001–8005.
* Integration tests (Testcontainers):
  * 6 concurrent first starts → 0 failures;
  * a populated version 1 database (the shipped version 1 script) upgraded while writers commit, then the contract suite;
  * old code (version 1 constant in a test double) on version 2 with `compatible_from` 1 starts, with 3 refuses;
  * an interrupted `CONCURRENTLY` step is rebuilt;
  * a step behind a held reader times out, retries and completes;
  * `VerifyOnly` on an old schema fails fast with both versions.
* Run the concurrency tests 10–25 times in Release, alone.

### PR 15B `instruments, logs and traces per package; dead-letter paging; the projection gate`
* The contracts of §6.1 with in-memory parity and the shared contract suites (paging, filters, discard).
* Meters and instruments (§2 of the concept note); `IMeterFactory`; the `Tarol.Security` unit.
* The `Tarol.Changes` source and logs; the root filter on Tarol-built data sources.
* `SingleRunner` and `DropVersion`'s `lock_timeout`.
* Tests: instruments via `MeterListener` (names, units, tags, no tenant tag); the activity tree of a change run by a reaction; the
  gate (two hosts, one works, the other takes over after `pg_terminate_backend`), bounded by events, not by wall-clock counts.
* Skills `tarol-changes`, `tarol-sagas`, `tarol-queries-npgsql`, `tarol-persistence-npgsql` updated (meters, logs, gate, upgrades).

### PR 15C `operations: Tarol.Operations — snapshot, health checks, admin entry`
* `src/Operations/Tarol.Operations/` per the conventions §8 (§6.4):
  * `FrameworkReference Microsoft.AspNetCore.App`;
  * `AddOperations`, `OperationsHost`, the gauges;
  * `MapTarolHealth`, `MapTarolAdmin`, `IDeadLetterAdmin`, `tarol.purge-dead`;
  * logs 15001–15005;
  * README, XML docs, the skill `skills/tarol-operations/SKILL.md`.
* Tests:
  * unit tests on `FakeTimeProvider`: thresholds, stale snapshot, groups;
  * HTTP tests (`TestServer`): the endpoints, the required policy (no policy → `InvalidOperationException` at mapping), 401/403,
    paging, re-drive by filter capped, audit rows;
  * integration tests: the snapshot SQL on a populated store.
* `Tarol.Operations.AotSmoke` (0 IL warnings) and `Tarol.Operations.PackageTests`.

### PR 15D `docs: the operations guide; samples/Sagas with health, metrics and the admin entry`
* `docs/operations/README.md` (§6.5); CHANGELOG, root README package table; `docs/architecture/operations.md` status; plan row 15
  "done".
* `samples/Sagas` wired; the AppHost run (`apphost.sh`) passes with `/health/ready` as the wait condition.

## 12. Skill evaluation checklist (`tarol-operations`, 15C; updates in 15B)

| Task given to an agent | Expected API | Mistakes to avoid |
|---|---|---|
| add Kubernetes probes to the API and the worker | `AddOperations()`, `MapTarolHealth()`; liveness `/health/live`, readiness `/health/ready` | the `tarol` group as readiness (a backlog takes the API out); a database check in liveness |
| alert when reactions are stuck | the gauge `tarol.reactions.oldest_due` (or `/health/tarol`) | alerting on `Pending`/`backlog` size; a gauge callback that queries the database |
| export Tarol's metrics and traces | `AddMeter("Tarol.*", "Npgsql")`, `AddSource("Tarol.*", "Npgsql")` | listing sources one by one and missing `Tarol.Sagas`; tracing Npgsql roots on a data source the app builds |
| let operators re-drive dead letters | `MapTarolAdmin("/tarol/admin", policy: "tarol-admin")` + the policy | mapping without a policy; deleting rows by hand (no audit); re-driving without paging |
| deploy a new version while the old one runs | nothing: `EnsureSchema` upgrades additively; `compatible_from` | running the version 1 script by hand; a contract step in a minor version |
| use a migration tool | `SchemaMode.VerifyOnly` + `NpgsqlSchema.UpgradeScript(schema, from)` | `EnsureSchema` and the tool both upgrading |
| keep dead letters for 30 days only | `o.DeadRetention = TimeSpan.FromDays(30)` (needs `AddJobs`) | a cron job with `DELETE` without the index or the audit |
| drop an old projection version | the admin entry / `DropVersion` after no process reads it | dropping while old pods still run (`42P01`) |
| add a counter to the app's own change | the app's own meter; `tarol.*` names are Tarol's | the tenant as a tag |

## 13. Verification of this PR (SDK 11.0.100) **[verified]**

Docs and probes only; the package code is `main` at `c20d2ca` (step 14 done).
* **At the start on `main`** (2026-11-17, worktree at `c20d2ca`):
  * `dotnet build Tarol.slnx`: 0 warnings;
  * `dotnet format --verify-no-changes`: clean;
  * `dotnet test --solution Tarol.slnx` with Docker: **1591 of 1591** (as 14C recorded in jobs.md §17.7);
  * `eng/aot-smoke.sh` with `TAROL_PG`, `TAROL_NATS`, `TAROL_RABBITMQ`: **22 apps**, 0 IL warnings, all checks passed;
  * `dotnet pack -c Release` + `eng/verify-packages.sh`: OK;
  * CI run 172 of `main` (`build`, `aot-smoke`, `integration`): green.
* **On this branch** (2026-11-17, at `04ab4fd`; only docs and probes changed), in a detached worktree:
  * `dotnet build Tarol.slnx`: 0 warnings, 0 errors;
  * `dotnet format --verify-no-changes`: clean;
  * `dotnet test --solution Tarol.slnx` with Docker: **1591 of 1591** (the SignalR reconnect test passed in both full runs);
  * `eng/aot-smoke.sh` with `TAROL_PG`, `TAROL_NATS`, `TAROL_RABBITMQ`: 22 apps, 0 IL warnings, all checks passed;
  * `dotnet pack -c Release` + `eng/verify-packages.sh`: OK.
* **The probe**: `all.sh` sections 0–9 ([`output.txt`](probes/operations/output.txt)). The run was interrupted by a worker restart
  after section 5 and resumed (sections 6–9 ran after the restart). The schema probe was fixed twice before the recorded run: the
  upgrader first deadlocked with `CONCURRENTLY` (§5 item 2), and re-ran the version 1 script on a live store. The retention bench
  gained the steady-state column, and the gauge seed's times now follow feed order.

## 14. Open items

* The message transports' health and broker-side backlog (NATS `num_pending`, RabbitMQ queue depth): in 15C if the transports
  expose them cheaply, else later.
* Exemplars and per-tenant numbers: not without step 16's rules.
* A contract step (a drop or rename) has no case yet; the first one sets `compatible_from` and needs a major version (step 17's
  release notes).
* `UseNpgsqlReadModels` and a data source the app provides (§5 item 13): register or document it in 15B.

## 15. Implementation 15A: versioned schema upgrades

`persistence.npgsql, messaging.npgsql: versioned schema upgrades`, on `main` (after #51). Labels as in the conventions. 15-0 (#52,
the SignalR reconnect tests) stands alone; its second commit (an upcast test that rewrote events of the shared `tarol` schema and
broke the store contract's feed test, 1 of 1591 in 15-0's first run) is also on this branch, so this PR is green on its own.

### 15.1 Public API

`Tarol.Persistence.Npgsql`:
* `UpgradeStep(Version, CompatibleFrom, Sql, Concurrently = false, Index = null)`;
* `SchemaMode { Upgrade, VerifyOnly }`, `SchemaState(Version, CompatibleFrom, StepsRun)`;
* `NpgsqlSchemaDefinition(owner, schema, versionTable, baseline, steps)` with `Version`, `Steps`, `UpgradeScript(from)`;
* `NpgsqlSchemaUpgrader(dataSource, definition, logger?)` with `LockTimeout` (2 s), `Attempts` (5), `Ensure(mode, ct)`;
* `NpgsqlSchema.Version = 2`, `Steps(schema)`, `Definition(schema)`, `UpgradeScript(schema, from)`, `AuditScript(schema)`;
  `Script(schema)` is the version 1 baseline (it stores version 1);
* `NpgsqlStoreOptions.SchemaMode` (`Upgrade`), `SchemaLockTimeout` (2 s);
* `NpgsqlAggregateStore(…, ILogger? logger = null)`; `EnsureSchema(SchemaMode, ct)` returns `SchemaState`; `EnsureSchema(ct)`
  uses the option. `UseNpgsqlStore` passes `ILogger<NpgsqlAggregateStore>`;
* logs 8001 step applied, 8002 step retried (lock timeout or deadlock), 8003 invalid index dropped, 8004 newer compatible
  schema, 8005 refused (the ids were free: §1 lists 1001–1002, 9001–9011, 11001–11415, 12001–12103, 14001–14010).

`Tarol.Messaging.Npgsql`:
* `NpgsqlBusSchema.Steps(schema)` (none), `Definition`, `UpgradeScript(schema, from)`; `DeadLettersVersion = 2`,
  `DeadLettersSteps`, `DeadLettersDefinition`, `DeadLettersUpgradeScript`;
* `NpgsqlBus.EnsureSchema(SchemaMode, ct)`; `NpgsqlBusOptions.SchemaMode`, `SchemaLockTimeout`;
* `NpgsqlMessageDeadLetters(…, ILogger? logger = null)`, `EnsureSchema(SchemaMode, ct)`; `UseNpgsqlDeadLetters` passes its logger.

Version 2 of the store: `operations_audit (id, at, actor, action, target, detail jsonb)`, `outbox_dead_at` and `jobs_dead_at`
(`CONCURRENTLY`). `messages_dead` version 2: `operations_audit` in its schema and `messages_dead_at` (`CONCURRENTLY`); its version is
in `messages_dead_version`, so it can share the store's schema and still have its own version.

### 15.2 Deliberate differences from §6 and §11

| Sketch | Built | Why |
|---|---|---|
| `NpgsqlSchema.Steps` as a property | `Steps(schema)`, plus `NpgsqlSchemaDefinition` and a public `NpgsqlSchemaUpgrader` | the SQL names the schema; one upgrader serves the store, the bus and `messages_dead`, and tests build an "old code" definition from it |
| the bus gets version 2 steps | the bus stays at version 1 and only gains `compatible_from` (in the preparation, not a step) | it needs no new object; code of steps 11–14 keeps running on it |
| the version 1 script only on an empty schema | also on a version 1 schema without `compatible_from` (from before step 15), once | version 1 grew without a bump (the `fingerprint` column in step 10, `jobs`/`jobs_dead` in 14B); re-running it once on such a schema adds them, as `EnsureSchema` did before; never again once versioned |
| one advisory lock per schema "per script" | one key per **PostgreSQL schema** (`tarol.schema:<schema>`) | the store and `messages_dead` share `tarol` and both create `operations_audit`: they must not race |
| several steps per version | the version is stored in the last step of its version; earlier steps are idempotent and re-run after a crash | version 2 has three steps (one transactional, two `CONCURRENTLY`) |
| retry on lock timeout (`55P03`) | also on `40P01` (deadlock) | a step's lock can lose a deadlock against a commit; the retry is the same |
| an invalid index dropped in a `DO` block | `DROP INDEX CONCURRENTLY IF EXISTS` after a probe; `UpgradeScript` keeps the `DO` block | the upgrader runs outside a transaction anyway and should not take an `ACCESS EXCLUSIVE` lock on the table; a script must be self-contained |
| `Tarol.Messaging.Npgsql` → `Tarol.Messaging` | + `Tarol.Persistence.Npgsql` | the upgrader; a sibling on Npgsql, not an upward reference (O-7) |
| `EnsureSchema` without a timeout | steps run with `CommandTimeout = 0` | a `CONCURRENTLY` build on a large table can take minutes; `lock_timeout` bounds the waiting, cancellation the rest |

### 15.3 Changes against steps 7–14

| Where | Change | Kind |
|---|---|---|
| `NpgsqlAggregateStore.EnsureSchema` | takes a polled session advisory lock; runs the version 1 script only on an unversioned schema; runs steps; **accepts a newer schema while `compatible_from` ≤ its version** (it refused any newer one) | behaviour (operations.md §10) |
| `NpgsqlSchema.Version` | 1 → 2 (steps of §15.1) | schema: additive, `CONCURRENTLY`; code of step 14 refuses a version 2 schema (it knows 1): deploy 15A everywhere, or let old pods restart after |
| `NpgsqlSchema.Script` | the version 1 baseline: stores version 1, not `Version` | behaviour for migration tools: the current schema is `UpgradeScript(schema, 0)` |
| `NpgsqlBus.EnsureSchema` | the upgrader (session lock polled, was a transaction lock); accepts a newer compatible schema | behaviour |
| `NpgsqlMessageDeadLetters.EnsureSchema` | versioned (`messages_dead_version`, version 2) | schema: additive |
| constructors of `NpgsqlAggregateStore`, `NpgsqlMessageDeadLetters` | an optional last `ILogger?` parameter | source compatible (binary: a new signature) |
| `Tarol.Messaging.Npgsql` | depends on `Tarol.Persistence.Npgsql` | package graph |

### 15.4 Tests

`Tarol.Persistence.Npgsql.IntegrationTests` (Testcontainers PostgreSQL 17):
* `SchemaUpgradeTests` (7):
  * 6 data sources (6 "processes") start at once on an empty schema, 5 rounds: 0 failures, the steps ran once, both indexes valid;
  * a populated version 1 database (the shipped baseline, 200 streams, 500 + 500 dead rows) upgraded by two upgraders at once while
    4 writers commit: no writer fails, the steps ran once, the rows survived, the writers kept committing after it;
  * old code (a definition that knows version 1) on version 2 starts (`Upgrade` and `VerifyOnly`); a schema of version 4 with
    `compatible_from` 1 runs no step; with `compatible_from` 3 both refuse, with both numbers in the message;
  * an interrupted `CONCURRENTLY` build (a unique index over duplicates, `23505`, leaves `outbox_dead_at` INVALID) is dropped and
    built again (log 8003), not unique;
  * `VerifyOnly` on a missing schema, a version 1 schema of step 14 and a versioned version 1 schema fails fast, names both
    versions and creates nothing; after an upgrade it passes;
  * `UpgradeScript(schema, 0)` and `UpgradeScript(schema, 1)` run statement by statement (autocommit, as psql) give a schema
    `VerifyOnly` accepts; `UpgradeScript(schema, 2)` is empty;
  * the definition refuses steps out of order, below version 2, a `CompatibleFrom` above its version, a concurrent step without
    its index; the upgrader refuses a zero lock timeout.
* `SchemaUpgradeLockTests` (1, in a collection that runs alone: it holds a transaction): a step behind a held `SHARE` lock on
  `outbox_dead` times out after 200 ms (log 8002, bounded by the event), retries and completes once the lock is released.
* The contract suites on a schema that the version 1 script created and `EnsureSchema` upgraded: `UpgradedStoreContractTests`,
  `UpgradedOutboxContractTests`, `UpgradedJobRowsContractTests`.
* Changed: `EnsureSchema_is_idempotent_accepts_a_newer_compatible_schema_and_refuses_an_incompatible_one`; the pre-step-10
  fingerprint test now starts from the version 1 baseline (an unversioned schema).

`Tarol.Messaging.Npgsql.IntegrationTests`: 8 buses at once, a newer compatible bus schema accepted, an incompatible one refused;
a bus schema of step 14 gains `compatible_from` and `VerifyOnly` passes; `messages_dead` of step 14 with a row upgraded together
with the store in the same schema (two of each at once): one lock serializes them, the row survives, the index is valid.

`Tarol.Persistence.Npgsql.AotSmoke`: `UpgradeScript` and `EnsureSchema(VerifyOnly)` natively.

**Repeated in Release, alone [verified]**: `SchemaUpgradeTests` + `SchemaUpgradeLockTests` 10 times: 10 × 8 of 8 (300 concurrent
first starts, 0 failures); the three bus/`messages_dead` schema tests 10 times: 10 × 3 of 3.

### 15.5 Skill checklist (`tarol-persistence-npgsql`, `tarol-messaging-npgsql`, updated)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| deploy a new version while the old one runs | nothing: `EnsureSchema` at startup; `compatible_from` | running `NpgsqlSchema.Script` by hand on a live schema |
| use a migration tool | `UpgradeScript(schema, from)` + `SchemaMode.VerifyOnly` | `Script()` as the whole schema; the script in one transaction (`25001`); tool and `Upgrade` both upgrading |
| old pods refuse after a deploy | read 8005: "compatible from N; … knows M" | lowering `compatible_from` by hand |

### 15.6 Suppressions

None.

### 15.7 Verification (SDK 11.0.100, 2026-11-17) **[verified]**

At `9291f8f` (the code of this PR), in a separate detached worktree, with Docker and the smoke containers:
* `dotnet build Tarol.slnx`: 0 warnings, 0 errors;
* `dotnet format Tarol.slnx --verify-no-changes`: clean;
* `dotnet test --solution Tarol.slnx` with Docker: **1650 of 1650** (1591 at the start, + 59: `SchemaUpgradeTests` 7,
  `SchemaUpgradeLockTests` 1, the three contract suites on an upgraded schema, 2 bus/`messages_dead` tests);
* `eng/aot-smoke.sh` with `TAROL_PG`, `TAROL_NATS`, `TAROL_RABBITMQ`: **22 apps, 0 IL warnings**, all checks passed (the upgrade
  script and `EnsureSchema(VerifyOnly)` of `Tarol.Persistence.Npgsql.AotSmoke` natively);
* `dotnet pack -c Release` + `eng/verify-packages.sh`: OK;
* the repeated runs of §15.4: 10 of 10 each.

## 16. Implementation 15B: instruments, logs and traces per package; dead-letter paging; the projection gate

`instruments, logs and traces per package; dead-letter paging; the projection gate`, stacked on 15A. Labels as in the conventions.

### 16.1 Public API

`Tarol.Persistence` (the contracts of O-7):
* `OperationsSignal(Meter, Name, Unit, Description, Read)`, `SignalValue(Value, TagName?, TagValue?)`, `OperationsSignals` (the
  meter `Tarol.Operations` and the gauge names);
* `IDeadLetterSource` (`Kind`, `List`, `Redrive(id, actor)`, `Discard(id, actor)`), `DeadLetterQuery` (`After`, `Limit` 1–200,
  `Tenant`, `Name`), `DeadLetterPage(Items, Next)`, `DeadLetterItem`, `DeadLetterKinds`; `DeadLetter.ToItem()`, `DeadJob.ToItem()`;
* `IOutbox.DeadLetters(DeadLetterQuery)`, `Discard(id)`, `OldestDue()`; `IJobRows.DeadJobs(DeadLetterQuery)`, `Discard(id)`;
  `OutboxRow.DueAt` (init property). `UseStore` registers an `IDeadLetterSource` for the outbox and the job rows (the store's own
  when it implements one); `UseInMemoryStore` the in-memory signals.

`Tarol.Persistence.Npgsql`: `NpgsqlOutbox` and `NpgsqlJobRows` implement `IDeadLetterSource` (audited); `NpgsqlTracing.TraceOnlyInActivities()`;
`NpgsqlStoreOptions.TraceRootCommands`; the snapshot signals (registered by `UseNpgsqlStore`); `UseNpgsqlStore(Func)` registers
the data source (`TryAdd`).

`Tarol.Messaging`: `IMessageDeadLetters.List(DeadLetterQuery)`, `Discard(id)`, and the default methods `Take(id, actor)`,
`Discard(id, actor)`; `DeadMessage.Tenant`, `ToItem()`; `InMemoryMessageDeadLetters.Count`; `MessageConsumers.Redrive(id, actor)`,
`MeterName`; optional `IMeterFactory` on `MessageConsumers` and `MessagePublisher`. `AddMessaging` registers the `messages`
source; `UseInMemoryDeadLetters` its signal. `Tarol.Messaging.Npgsql`: `NpgsqlMessageDeadLetters` paging, `Count`, audited
`Take`/`Discard`; `NpgsqlBus.Backlog(application)`; `NpgsqlBusOptions.TraceRootCommands`; signals `tarol.messages.backlog`, `.dead`.

`Tarol.Changes`: `ChangePipeline.ActivitySourceName`, `MeterName` (`"Tarol.Changes"`), optional `ILogger<ChangePipeline>` and
`IMeterFactory`; logs 7001 (error result, Warning), 7002 (conflict, Debug), 7003 (exception, Error).

`Tarol.Sagas`: `ReactionWorker.MeterName`, optional `IMeterFactory` on `ReactionWorker` and `ReactionHost`. `Tarol.Jobs`:
`JobHost.MeterName`. `Tarol.Queries`: `IProjectionGate`, `IProjectionGateLease`, `ProjectionHost.MeterName`, `IsRunner`, optional
`gate` and `meters` on both hosts; logs 12010 (this host is the runner), 12011 (the gate was lost). `Tarol.Queries.Npgsql`:
`NpgsqlProjectionGate` (`RetryEvery` 1 s, `CheckEvery` 5 s, `Key`), `NpgsqlReadModelOptions.SingleRunner` (true),
`NpgsqlReadModels.DropLockTimeout` (200 ms), `DropAttempts` (5); signal `tarol.projections.lag`. `Tarol.Security`: optional
`IMeterFactory` on `ChangeAuthorization`.

| Meter | Instruments |
|---|---|
| `Tarol.Changes` | `tarol.changes.runs` `{change}`, `tarol.changes.duration` `s`; `tarol.change`, `tarol.outcome` (committed, conflict, invalid, denied, not_found, error) |
| `Tarol.Sagas` | `tarol.reactions.runs` `{row}`, `.duration`, `.lateness` `s`; `tarol.reaction`, `tarol.outcome` (completed, retried, buried) |
| `Tarol.Jobs` | `tarol.jobs.occurrences` `{occurrence}`, `.duration`, `.lateness` `s`; `tarol.job`, `tarol.outcome` (ran, retried, dead, skipped) |
| `Tarol.Queries` | `tarol.projections.events` `{event}`, `.batches` `{batch}`, `.batch.duration` `s`; `tarol.projection`, `tarol.outcome` (written, refused) |
| `Tarol.Messaging` | `tarol.messages.consumed` `{message}`, `.duration` `s` (`tarol.consumer`; completed, dropped, retried, buried); `tarol.messages.published` (`tarol.contract`; published, skipped, failed) |
| `Tarol.Security` | `tarol.authorization.denied` now `{request}`, from `IMeterFactory` |
| `Tarol.Operations` (signals; gauges in 15C) | `tarol.reactions.backlog`, `.oldest_due`, `.dead`; `tarol.jobs.overdue`, `.dead`; `tarol.projections.lag`; `tarol.messages.dead`, `.backlog` |

### 16.2 Deliberate differences from §6 and §11

| Sketch | Built | Why |
|---|---|---|
| `DeadLetterQuery` positional | init properties with validation (`Limit` 1–200, `After` ≥ 0) | a positional record cannot validate |
| audit "in the same statement" | reactions: the re-drive's CTE (`DELETE … RETURNING` → `INSERT INTO outbox` and `INSERT INTO operations_audit`) inside the existing transaction with the stream lock; jobs and messages one statement | the outbox re-drive needs its stream lock first (S-8) |
| the ports' `Redrive`/`Discard(id)` audit | only the `IDeadLetterSource` acts (with an actor) audit; the ports stay unaudited | an actor is needed for an audit row; the ports are for code |
| the messages source in `Tarol.Messaging.Npgsql` | in `Tarol.Messaging` over `IMessageDeadLetters` + `MessageConsumers`, with default interface methods `Take(id, actor)` / `Discard(id, actor)` that `messages_dead` overrides | a re-drive runs the consumer, which lives in `Tarol.Messaging`; nothing references upward |
| messages `Tenant` filter | the envelope header `ce-tenant` (`headers->>'ce-tenant'`) | `messages_dead` has no tenant column |
| `UseNpgsqlReadModels` resolves `NpgsqlDataSource` (open, §14) | `UseNpgsqlStore(Func)` registers its data source with `TryAdd` | registered rather than documented; an Aspire registration wins |
| the gate in `Tarol.Queries.Npgsql` | the hosts in `Tarol.Queries` take an `IProjectionGate`; `Tarol.Queries.Npgsql` registers `NpgsqlProjectionGate` | the loop is generic; any store can supply a gate |
| the gate holds its lock | the lease pings its connection every `CheckEvery` (5 s) and the host asks again when it is gone | a terminated session is only noticed on the next command |
| `DropVersion` failure | `TimeoutException` after `DropAttempts`; "in use in this process" stays `InvalidOperationException` | 15C maps both to 409 |
| bus backlog on the `deliveries_due` index | `starts_with(subscription, '<app>.')` and a count | a range `[app., app/)` matched nothing under a linguistic collation (found by the test) |
| lateness for every reaction | from `OutboxRow.DueAt`, which both stores fill at the claim | no extra query |
| new event ids 12010/12011 | in `Tarol.Queries` (free: 12001–12003 and 12101–12103 are taken) | the gate's log lines belong to the host |

### 16.3 Changes against steps 7–14

| Where | Change | Kind |
|---|---|---|
| `IOutbox`, `IJobRows`, `IMessageDeadLetters` | new members (paging, `Discard`, `OldestDue`) | **breaking for implementers** of the ports (Tarol's own and the test doubles updated); callers unaffected |
| `UseNpgsqlStore(connectionString)`, `UseNpgsqlBus(connectionString)` | Npgsql traces commands only inside an activity | **behaviour: fewer Npgsql spans** (operations.md §10); `TraceRootCommands = true` restores |
| `UseNpgsqlReadModels` | `SingleRunner` on: one host per projection version runs | **behaviour** (operations.md §10, O-8); `SingleRunner = false` restores |
| `NpgsqlReadModels.DropVersion` | `lock_timeout` 200 ms, 5 attempts, then `TimeoutException` | behaviour: it no longer waits behind readers |
| `UseNpgsqlStore(Func)` | registers `NpgsqlDataSource` unless one is | additive registration |
| `ChangeAuthorization` | the counter's unit `{request}`, an instance meter from `IMeterFactory` | metadata |
| `ChangePipeline`, `ReactionWorker`, `ReactionHost`, `MessageConsumers`, `MessagePublisher`, `ProjectionHost<TRow>`, `SqlProjectionHost`, `ChangeAuthorization` | optional trailing parameters (`ILogger`, `IMeterFactory`, `IProjectionGate`) | source compatible |
| `IOutbox.Pending` | documented as a full count | docs |

### 16.4 Tests

* Contracts (memory, PostgreSQL, upgraded version 1 schema): outbox paging by id with tenant and reaction filters, discard,
  `OldestDue` (claimed heads count, scheduled rows only when due, `DueAt` on the claim); job-rows paging, filters, discard.
* `Tarol.Persistence.Npgsql.IntegrationTests.OperationsTests` (5): audited re-drive and discard of reactions and jobs (rows, actor,
  target, detail); the store's signals on a populated schema (oldest due 120 s, 3 dead, backlog 1 after `ANALYZE`, a job 120 s
  overdue); the root filter (`ActivityListener` on `Npgsql`, a marker query: idle 0 roots, inside an activity 1 child;
  `TraceRootCommands` 1 root); the data source registered by `UseNpgsqlStore(Func)` unless one is.
* `Tarol.Messaging.Npgsql.IntegrationTests`: `messages_dead` paging by id, subscription and `ce-tenant`, audited take and discard;
  the bus backlog per subscription of the application (not of `artflowx.*`).
* Instruments through a per-test `IMeterFactory` (`tests/Shared/Metrics/Measurements.cs`): names, units, outcome tags and only
  the declared tag keys (never the tenant) for changes, reactions (lateness 42 s on a fake clock), jobs (one occurrence through
  the job host), projections (written and refused), messages (a poison message buried), authorization (`{request}`).
* Spans: `change CreateAuction` is `Internal` under the caller's activity; the change a reaction runs is the child of
  `reaction MarkPayoutDue`.
* The gate: in memory, one host runs and the other takes over when it stops; a host whose gate breaks asks again and goes on; on
  PostgreSQL two hosts, the runner's session terminated (`pg_terminate_backend` on its advisory lock), the second takes over,
  the first notices, 20 rows exact, bounded by events (30 s caps). `DropVersion` behind a reader (alone: it holds a transaction):
  `TimeoutException`, a reader arriving meanwhile waits < 1 s. The lag signal: 0, 45 s after a commit 45 s later, 0 after the
  catch-up.

**Repeated in Release, alone [verified]**: the PostgreSQL gate, lag and drop tests 10 × 3 of 3; the in-memory gate and batch tests
10 × 3 of 3 (after the fix of `be422cf`: the first version broke the runner's gate and expected the other host to take over; the
host that lost it won it back in 5 of 10 runs, correct behaviour, wrong test); the store's operations tests 10 × 5 of 5.

### 16.5 Skill checklist

| Skill | Added | Task to check |
|---|---|---|
| `tarol-changes` | span, meter, outcome tags, logs 7001–7003 | "trace and count my changes" → `AddSource/AddMeter("Tarol.*")`, no own wrapper span |
| `tarol-sagas` | meter, lateness, alert on `oldest_due`, paging | "alert on stuck reactions" → `tarol.reactions.oldest_due`, not `Pending` |
| `tarol-jobs` | meter, paging and discard of dead jobs | "list all dead jobs" → `DeadJobs(DeadLetterQuery)` with `After` |
| `tarol-queries-npgsql` | rules 7–9: the gate, `DropVersion` timeout, lag | "run two workers" → nothing to do (`SingleRunner`); "drop v1" → after old pods are gone |
| `tarol-persistence`, `tarol-persistence-npgsql` | contracts; root filter, signals, audited sources | "my own data source spams spans" → `TraceOnlyInActivities()` |
| `tarol-messaging` | meter, paging, audited re-drive | "re-drive a dead message as a person" → `Redrive(id, actor)` |

### 16.6 Suppressions

None.

### 16.7 Verification (SDK 11.0.100, 2026-11-17) **[verified]**

At `be422cf` (the code of this PR), in a separate detached worktree, with Docker and the smoke containers:
* `dotnet build Tarol.slnx`: 0 warnings, 0 errors;
* `dotnet format Tarol.slnx --verify-no-changes`: clean;
* `dotnet test --solution Tarol.slnx` with Docker: **1684 of 1684** (15A's 1650, + 34: the contract additions on three stores, the
  operations tests of the store, bus, read models and packages, the gate and drop tests);
* `eng/aot-smoke.sh` with `TAROL_PG`, `TAROL_NATS`, `TAROL_RABBITMQ`: **22 apps, 0 IL warnings**, all checks passed;
* `dotnet pack -c Release` + `eng/verify-packages.sh`: OK;
* the repeated runs of §16.4: 10 of 10 each.

## 17. Implementation 15C: `Tarol.Operations`

`operations: Tarol.Operations — snapshot, health checks, admin entry`, stacked on 15B. Labels as in the conventions.

### 17.1 Public API

`Tarol.Operations` (new package; `FrameworkReference Microsoft.AspNetCore.App`, `ProjectReference Tarol.Persistence` only):
* `AddOperations(this TarolBuilder, Action<OperationsOptions>?)`; `OperationsOptions` (`PollEvery` 15 s, `StaleAfter` 3,
  `Thresholds`, `DeadRetention` null, `PurgeBatch` 1000); `OperationsThresholds` (reactions 30 s / 5 min, jobs 1 / 10 min, lag
  30 s / 5 min, `DeadDegraded` 0); `OperationsTarolBuilderExtensions.PurgeDeadJob` (`tarol.purge-dead`);
* `OperationsHost` (`Snapshot`, `Signals`, `PollOnce`), `OperationsSnapshot` (`Values`, `LastSuccess`, `LastPoll`, `Failures`,
  `LastError`, `Has`, `Max`, `Sum`);
* `TarolHealthTags` (`live`, `ready`, `tarol`), `TarolHealthEndpoints.MapTarolHealth(prefix = "/health")`; the checks
  `tarol-live`, `tarol-ready`, `tarol-reactions`, `tarol-dead-letters`, `tarol-jobs`, `tarol-projections`;
* `IDeadLetterAdmin` (`Kinds`, `List`, `Redrive` by id and by filter, `Discard`, `Projections`, `DropVersion`, `MaxRedrive` 1000),
  `DeadLetterAdmin`; `TarolAdminEndpoints.MapTarolAdmin(prefix, policy)`; `OperationsJson`, `DeadLetterView`, `DeadLetterPageView`,
  `RedriveView`, `AdminError`;
* logs 15001 re-drive, 15002 re-drive by filter, 15003 discard, 15004 drop, 15005 a failed poll (the ids were free).

`Tarol.Persistence` (contracts the package reaches the others through): `ReadinessCheck`, `IReadModelAdmin`, `ProjectionVersion`,
`IDeadLetterRetention`. Implemented and registered by `Tarol.Persistence.Npgsql` (`NpgsqlOutbox`, `NpgsqlJobRows` retention; the
readiness `schema`; `NpgsqlAggregateStore.Ensured`), `Tarol.Messaging.Npgsql` (`NpgsqlMessageDeadLetters` retention) and
`Tarol.Queries.Npgsql` (`NpgsqlReadModels : IReadModelAdmin`, the drop audited in its transaction; the readiness
`checkpoint-listen` with `PushCheckpoints`; an optional `TimeProvider` on `NpgsqlReadModels`).

### 17.2 Deliberate differences from §6.4 and §11

| Sketch | Built | Why |
|---|---|---|
| `ready`: schema compatible, `IsListening` | a `ReadinessCheck` contract the packages register | `Tarol.Operations` must not reference `Tarol.Queries.Npgsql` or `Tarol.Persistence.Npgsql` (O-7); an incompatible schema already stops the host at `EnsureSchema` |
| `IDeadLetterAdmin.Projections()` / `DropVersion` | through `IReadModelAdmin` in `Tarol.Persistence` | the same reason; without read models the list is empty and a drop is refused |
| `tarol.purge-dead` over the dead tables | through `IDeadLetterRetention` (one audited `DELETE … LIMIT` per call, oldest first, on the `dead_at` indexes) | the package has no SQL of its own |
| a drop 409 for "current" | 409 for the newest version of the name, a version in use in this process, or a lock timeout | "current" is the newest version; the API process may not host the projection |
| the endpoints through minimal-API binding | plain `RequestDelegate`s that parse route and query values themselves | no Request Delegate Generator in a library, 0 IL warnings, every bad value a 400 |
| an unknown kind | `KeyNotFoundException` from the admin, 404 from the endpoints | one rule for list and acts |
| the actor `ClaimsPrincipal.Identity.Name` | else the `sub` claim, else `unknown` | tokens without a name claim (Zitadel's access tokens) |
| the transports' health (§14, open) | not in 15C | NATS and RabbitMQ expose no cheap broker-side backlog through the transports yet; later |

### 17.3 Changes against steps 7–14

| Where | Change | Kind |
|---|---|---|
| `Tarol.Operations` | new package | additive |
| `Tarol.Persistence` | `ReadinessCheck`, `IReadModelAdmin`, `ProjectionVersion`, `IDeadLetterRetention` | additive |
| `UseNpgsqlStore`, `UseNpgsqlDeadLetters`, `UseNpgsqlReadModels` | register the retention sources, the readiness checks and `IReadModelAdmin` | additive registrations |
| `NpgsqlAggregateStore` | `Ensured` (the last `EnsureSchema` state) | additive |
| `NpgsqlReadModels` | implements `IReadModelAdmin`; optional `TimeProvider` | additive |

### 17.4 Tests

* `Tarol.Operations.Tests` (15): the thresholds on the snapshot and their configuration, "not measured" for a signal nobody
  registered, a failed poll keeping the values and `ready` Unhealthy after 3 (`FakeTimeProvider`), a package's readiness
  problem, the gauges (a scrape reads no signal; tags), the host's poll on its clock, the JSON report; over `TestServer`: no
  policy → `InvalidOperationException`, 401 and 403, pages following `next` with tenant and name filters, 400 for `limit=201`,
  404 for an unknown kind, re-drive and discard by id (204/404, the actor), the filtered re-drive capped at 1,000 and at `max`,
  projection versions and the 409s, `/health/live` 200, `/health/ready` 503 before the first poll and 200 after; the skill example.
* `Tarol.Operations.IntegrationTests` (3, PostgreSQL 17): the snapshot over a populated store (oldest due 360 s, 2 dead, a job
  360 s overdue) and the checks (ready Healthy, reactions Unhealthy, jobs Degraded, dead letters Degraded); the admin entry pages,
  re-drives (by id and by filter) and discards with one audit row each; `tarol.purge-dead` within and after the retention, and
  none without one.
* `Tarol.Operations.AotSmoke` (the 23rd app): Kestrel with `MapTarolHealth` and `MapTarolAdmin`, the snapshot, the groups and
  the policy; with `TAROL_PG` the store's signals, a page of dead jobs, an audited re-drive and `ready` over the database.
  Natively: 0 IL warnings, 18.3 MB **[verified]**.
* `Tarol.Operations.PackageTests`: `AddOperations` over the in-memory store from the packed package, a poll, six checks Healthy.

### 17.5 Skill checklist

The evaluation of `tarol-operations` is §12 (tasks, expected API, mistakes to avoid); every API name of the skill compiles in
`SkillExampleTests`.

### 17.6 Suppressions

None.

### 17.7 Verification (SDK 11.0.100, 2026-11-17) **[verified]**

At `71467b7` (the code of this PR), in a separate detached worktree, with Docker and the smoke containers:
* `dotnet build Tarol.slnx`: 0 warnings, 0 errors;
* `dotnet format Tarol.slnx --verify-no-changes`: clean;
* `dotnet test --solution Tarol.slnx` with Docker: **1702 of 1702** (15B's 1684, + 15 `Tarol.Operations.Tests`, + 3
  `Tarol.Operations.IntegrationTests`);
* `eng/aot-smoke.sh` with `TAROL_PG`, `TAROL_NATS`, `TAROL_RABBITMQ`: **23 apps, 0 IL warnings**, all checks passed
  (`Tarol.Operations.AotSmoke` natively with Kestrel and the database);
* `dotnet pack -c Release` + `eng/verify-packages.sh`: OK (the `Tarol.Operations` package with its skill; the consumer: 5 signals
  polled, 6 checks Healthy).

**Found in 15D's AppHost run and fixed here (`6015d35`)**: the `checkpoint-listen` readiness reported "down" in every process
before its first checkpoint read (`NpgsqlProjectionPositions` starts its `LISTEN` lazily), so the sample's API and worker
stayed at `/health/ready` 503. It now fails only after the `LISTEN` started and lost its connection; the LISTEN-loss test of
`PushedCheckpointTests` checks it (before the start, while listening, after `pg_terminate_backend`). Verified by that suite and
by the full run of 15D (§18.6), which contains this commit.

## 18. Implementation 15D: the guide and the sample

`docs: the operations guide; samples/Sagas with health, metrics and the admin entry`, stacked on 15C. Labels as in the conventions.

### 18.1 What it adds

* **The guide** [`docs/operations/README.md`](../operations/README.md): the meters and the snapshot gauges, the health groups and
  Kubernetes probes, the admin entry and retention, schema upgrades and rolling deploys (`VerifyOnly`, `UpgradeScript`),
  OpenTelemetry (`AddSource("Tarol.*", "Npgsql")`, `AddMeter("Tarol.*", "Npgsql")`, parent-based sampling, the root filter on
  a data source the app builds), and the log ids.
* **`samples/Sagas`**:
  * API and worker register `AddOperations()` and map `MapTarolHealth()`; the worker becomes a `WebApplication` (slim) with an
    HTTP listener on 5081 for its probes;
  * the API maps `MapTarolAdmin("/tarol/admin", policy: "tarol-admin")`, the policy requiring the new Zitadel project role
    `tarol-admin` that `ZitadelSetup` grants alice;
  * both export traces with `Tarol.*` and `Npgsql` (the worker no longer lists its sources one by one, so `Tarol.Sagas` and
    `Tarol.Changes` are in; §5 item 12) and metrics with `Tarol.*` and `Npgsql` to OTLP;
  * the AppHost health-checks `/health/ready` of the API and the worker; `apphost.sh` waits on `/health/ready` (it waited on a
    `/health` that always said "ok"), prints the worker's `/health/tarol`, calls the admin entry as alice, bob and anonymously,
    prints the schema versions and the audit rows, and waits for the first metric export of both.
* Plan row 15 "done" with the per-PR status; the concept note's status; CHANGELOG.

### 18.2 Deliberate differences from §6.5 and §11

| Sketch | Built | Why |
|---|---|---|
| the admin entry "behind a Zitadel role" | a project role `tarol-admin` granted to alice, an ASP.NET Core policy `RequireRole("tarol-admin")` | the policy is the app's (O-3); Zitadel only supplies the role claim |
| the worker with `MapTarolHealth` | the worker on `WebApplication.CreateSlimBuilder` with port 5081 | `IHealthCheck` endpoints need an HTTP listener (operations.md §3) |
| billing | unchanged | the third system shows that operations are optional per process |

### 18.3 Changes against steps 7–14

| Where | Change | Kind |
|---|---|---|
| `samples/Sagas` | operations wired, the role `tarol-admin`, the worker's port 5081, OTLP metrics, `Tarol.*`/`Npgsql` traces | sample |
| `samples/Sagas/apphost.sh` | waits on `/health/ready`; health, admin, schema and metric checks | sample |

### 18.4 Skill checklist

None new: `tarol-operations` (15C, §12) covers what the guide shows; the sample is its worked example.

### 18.5 Suppressions

None. The AppHost's `ASPIRE010` warning comes from Aspire's own targets and is unchanged since step 11 (the sample is not part
of `Tarol.slnx`).

### 18.6 Verification (SDK 11.0.100, 2026-11-17) **[verified]**

* **The AppHost run** (`samples/Sagas/apphost.sh <build dir> 5`, JIT, NATS, 79 s): the API's `/health/ready` 200 after 20 s, the
  worker's `/health/live` and `/health/ready` 200; every step of steps 11–14 as before (5 auctions, 5 payouts, 5 sagas completed,
  billing 5 + 5, the list read-after 0 stale, 304s, the job report); the worker's `/health/tarol` Healthy (0 dead letters, 0 s
  backlogs); the admin entry: alice 200, bob 403, anonymous 401, projections `auction-list v1 current`; schema version 2
  (compatible from 1), `messages_dead` 2, 0 audit rows; traces from api, billing and worker, **metrics from api and worker**;
  spans now include `change …` (the `Tarol.Changes` source), `reaction …` and `postgresql` children of the requests and reactions.
  The first run showed `/health/ready` 503 throughout: the readiness fix of 15C (§17.7). One run did not start because the
  session's disk allowance was spent by the verification worktrees; they were removed and the run repeated.
* **The same run with the Native AOT API and worker** (`ARTFLOW_API_NATIVE`, `ARTFLOW_WORKER_NATIVE`): `/health/ready` 200 after
  16 s, the worker's probes 200 on 5081, the admin entry 200/403/401, metrics from api and worker. Both publish with **0 IL
  warnings**: api 26.7 MB (24.8 MB in step 14), worker 25.4 MB (20.0 MB: it now carries Kestrel for its probes).
* **The repository** at `bf70c13` (the code of this PR, which contains 15-0's 60 s reconnect cap, below), in a separate detached
  worktree, with Docker and the smoke containers:
  * `dotnet build Tarol.slnx`: 0 warnings, 0 errors;
  * `dotnet format Tarol.slnx --verify-no-changes`: clean;
  * `dotnet test --solution Tarol.slnx` with Docker: **1702 of 1702** (no new tests: 15D changes docs and the sample);
  * `eng/aot-smoke.sh` with `TAROL_PG`, `TAROL_NATS`, `TAROL_RABBITMQ`: **23 apps, 0 IL warnings**, all checks passed;
  * `dotnet pack -c Release` + `eng/verify-packages.sh`: OK.
* **Two earlier full runs of this branch were not green, neither from step 15's code**: one lost 2 Zitadel tests to a Docker
  port clash when Testcontainers started their container ("port is already allocated"); the next failed
  `PushTests.A_connection_that_closed_for_good_is_started_again_by_the_client` at "Connected" after 30 s: the client retries
  after 0, 1, 2, 5 s and then every 10 s ±20 %, and under the suite's load the restarted server missed the early attempts. 15-0
  now waits up to 60 s (still bounded by the event; 10 runs of the SignalR tests in Release: 10 × 18 of 18), merged upward
  through 15A–15D.

**Step 15 done** (plan row 15).

## 19. The store's check (review finding GAP-1, 2026-12-24)

`AddOperations` registers one more check in the `tarol` group, `tarol-store`: Degraded with the text of
`TarolStore.InMemoryOutsideDevelopment` when the application runs on the in-memory store in a host whose environment is not
Development, else Healthy. It reads the registrations, not the database, and is not part of `ready`. Behaviour change: the
JSON of `/health/tarol` has one more entry, and such a host answers `Degraded` (200) where it answered `Healthy`. The
decision, the API and the tests are in [persistence.md §33](persistence.md#33-an-in-memory-store-outside-development-is-reported-or-refused-review-finding-gap-1-2026-12-24).

## 20. Quarantined projection streams (2026-12-24)

A projection sets a stream aside whose data it cannot apply ([queries.md §31](queries.md#31-one-stream-whose-data-cannot-be-applied-no-longer-stops-the-projection-2026-12-24)).
Behaviour changes here:

* `tarol-dead-letters` counts the streams of the gauge `tarol.projections.quarantined` and is Degraded when there are any; its text
  ends with `, N quarantined projection streams`.
* The admin entry has the kind `projections` when read models or search are registered. Its `name` is `<projection> v<version>`, its
  subject `<type>/<stream>/<event>`. A re-drive requests a retry (the runner applies it before its next batch), a discard only
  stops the report. Both write `operations_audit`.
* `DeadRetention` never deletes these records: they say which rows are wrong.

## 21. Technical settings in the application (2026-12-26)

The owner asked for the days until a user is forgotten to be configurable in the application, as part of general technical settings that also hold the
mail server. Opt-in: `AddAdminSettings()`; without it nothing changes and `{prefix}/settings` does not exist.

* **API**: `TarolBuilder.AddAdminSettings`, `TarolSettings`, `SettingDefinition`, `SettingKind`, `SettingTest`, `SettingState`, `SettingSource`,
  `SettingRefusal`, `ISettingStore`, `StoredSetting`, `InMemorySettingStore` (Tarol.Persistence); `NpgsqlSettingStore`, `NpgsqlAggregateStore.Settings`
  (Tarol.Persistence.Npgsql); `SettingView`, `SettingsChange` (Tarol.Operations).
* **What there is**: `Tarol:Users:ForgetAfterDays` (2 to 36500, 0 = never; `AddUserNames`) and `Tarol:Mail:*` (`AddSmtpMail`). A key is the
  configuration key. A package or an application adds its own as a `SettingDefinition` singleton.
* **Who decides**: the configuration (or the option in code) gives the **default**, the administrator's value goes before it, taking it back returns to
  the default. **Exception**: a group with a secret (the mail server) belongs to the deployment entirely as soon as the configuration names one of its
  settings or code sets them. Otherwise an administrator could send the deployment's password to a server of their own.
* **Secrets** are sealed with the key store and never answered. Without a key store they are refused (`Settings.NoKeyStore`). Another host, port, user or
  TLS setting needs the password again (`Settings.SecretAgain`).
* **Everywhere at once**: values are read from the store at each use, so every process follows without a restart. They hold for the installation, not
  per tenant.
* **Audited**: each change is a row of `operations_audit` (action `setting`, who, from, to), in the same transaction; a secret's row has no values.
* **Not a setting on purpose**: how long the audit itself is kept (`AuditRetention`). An administrator could delete their own traces.
* **Behaviour change** with `AddAdminSettings` only: `AddSmtpMail` starts without a server; sending fails (503 `Auth.CodeNotSent`) until one is set.
* Codes: `Settings.Unknown`, `Settings.Value` (400); `Settings.Locked`, `Settings.SecretAgain`, `Settings.NoKeyStore`, `Settings.Test` (409). A
  problem names its `setting`. The sample (`samples/Sagas/Api`) has them on.

Tests **[verified]**: `TarolSettingsTests`, `AdminTests`, `SmtpMailTests`, `UsersEndpointTests`, `SettingStoreContract` (in memory and PostgreSQL 17, with the
audit row). Broken on purpose (the password's protection): two tests noticed. **[unverified]**: a real mail server on the internet. Suppressions: none.

**Skill evaluation checklist** (`tarol-operations`):

| Task | Expected | Mistakes to avoid |
|---|---|---|
| let an administrator set the mail server | `AddAdminSettings`, `AddSmtpMail` without `Tarol:Mail` in the configuration, `UseNpgsqlKeyStore`, `MapTarolAdmin` | a settings aggregate of one's own; the password in an event |
| keep users for two years | `Tarol:Users:ForgetAfterDays` 730, in the configuration or in the application | a job of one's own |
| why does the mail form refuse changes | the configuration names a `Tarol:Mail` value | editing the table by hand |

## 22. U+0000 in `name` of the dead letters (Tarol Meridian, 2026-12-29)

* `GET dead/{kind}?name=` and `POST dead/{kind}/redrive?name=` passed the text to PostgreSQL, which refuses U+0000 in a parameter (`22021`): a 500. Now 400 `Admin.Query`, as any
  other malformed parameter. The entry's other texts need nothing: `kind` is looked up in memory, a projection's `name` is part of the path, where Kestrel refuses the
  character itself, and a setting's value has no control characters.
* **Public API**: none. **Suppressions**: none.
* **Test** **[verified]** (fails without the change): `AdminTests.Every_admin_error_is_a_problem_with_a_code`.
