# Audit (Tarol.Audit, Tarol.Audit.Npgsql; Tatalu TN-64)

A new family, not migrated from `CLorat/Tarol`: Tarol had no change log. Design: [audit.md](../architecture/audit.md); owner
decisions AU-1 … AU-5 (2026-11-26, every recommendation taken). Labels as in the plan.

## Decisions as built

| # | Decision | As built |
|---|---|---|
| AU-1 | option B, two packages | `Tarol.Audit` (host, log, endpoint, observer, in-memory store), `Tarol.Audit.Npgsql` (store) |
| AU-2 | every member audited by default, `[NotAudited]` to leave one out | the Primitives generator emits `EventCatalogEntry.Audit` only for events that differ from "every member"; no second generator |
| AU-3 | `RecordedAt` and an optional `[AuditTime]` member | `AuditEntry.At` and `CapturedAt` (`[AuditTime]`, else `Tarol-Captured-At`, TN-60) |
| AU-4 | own retention | `Tarol:Audit:RetentionDays` / `AuditRegistry.RetentionDays`, maintenance task `tarol.audit.purge` |
| AU-5 | authenticated denials only | anonymous refusals counted (`tarol.audit.anonymous_denials`), not written |

Not built from the design: `[Audited("name")]` (mapping several members onto one field: the JSON name already spans events
that name a member alike), `[AuditSubject]` (the row's target is the entity or the stream), `GET {prefix}/objects/{id}` (the
`target` filter answers it), OpenAPI metadata for `MapAudit`. The reaction-side `[OnAnyEvent<T>]` (decision R-3) is not needed by
the audit, which reads the feed (design §5); it is not built.

## Public API

* **Tarol.Primitives:** `NotAuditedAttribute`, `AuditRemovedAttribute`, `AuditTimeAttribute`, `AuditMember`, `EventAudit`,
  `EventCatalogEntry.Audit`. Generator: an entity's `Deleted` event is `Removed` without a mark.
* **Tarol.Persistence:** `EventCodec.TryDescribe(streamType, event, out entry)`, `Encode(streamType, event, payload)`,
  `SubjectsOf(streamType, type, payload, stream, subjects)`, `SealStored(streamType, type, payload, stream, keys, sealed)`.
* **Tarol.Audit:** `AuditKind`, `AuditEntry`, `AuditQuery`, `AuditPage`, `AuditValueKey`, `AuditBatch`, `IAuditStore`,
  `InMemoryAuditStore`, `AuditRegistry`, `AuditHost`, `IAuditLog`, `AuditLogs.Over`, `AuditTarolBuilderExtensions.AddAudit`/
  `UseInMemoryAudit`/`PurgeJob`, `AuditEndpoints.MapAudit`.
* **Tarol.Audit.Npgsql:** `NpgsqlAuditStore` (`Script(version)`), `UseNpgsqlAudit(schema, dataSource)`.

## Behaviour worth knowing

* Values are compared in plain text: a sealed value is sealed with a fresh nonce each time, so the store's seal is opened with
  the subject's key before "same value: no row for the field".
* Every audited event leaves a row: one that changed no field (it has none, or repeats their values) has one with `Field` null and its alias
  in `Event` (since 2026-12-31; before, only an event without an audited member did).
* String values are written without escaping non-ASCII letters (`"Bären"`, not `"Bären"`): a person reads the log.
* Reads and denials carry the aggregate's CLR name in `StreamType` (`Child`), feed rows the stream type (`child`).
* Row ids are UUIDv8 derived from the event and the field: a replayed batch or a rebuild writes the same rows. Since 2027-01-01 they start with the event's
  position, see [below](#the-rows-of-one-commit-in-the-order-of-its-events-2027-01-01).

## Changes after the first release

### Events without members (Tarol-Net 04, part 1)

* **Behaviour:** an event of an audited aggregate with no audited member (no members, or only `[NotAudited]`/`[AuditTime]`
  ones) now writes **one row**: `Field`, `Before`, `After` null, `Event` the alias, kind `Created` on the object's first event,
  else `Changed`, id derived from the event id and `""` (like a `Removed` row), so a rebuild writes the same row. Before, such
  an event wrote nothing, so lifecycle steps (`WentLive`, `Retired`) were missing from the history. A whole event marked
  `[NotAudited]` still writes nothing. A rebuild (`a.Version`) adds these rows for past events.
* **Not built:** a `state` field with before/after for a declared lifecycle step: the step is set in the `On` handler, the
  codec does not know it; the alias names the step.
* **Public API:** none (doc comments of `AuditKind.Created`/`Changed` and `AuditEntry.Field` name the new row).
* **Tests:** `ChangeLogTests.An_event_without_members_is_one_row_with_its_alias_and_a_rebuild_writes_it_again`,
  `NpgsqlAuditTests.An_event_without_members_is_one_row_and_a_rebuild_writes_it_again` (both failed without the change:
  no row). Test domain: `Child.FellAsleep`.

### `MapAudit` in the OpenAPI document (Tarol-Net 04, part 2)

* **Behaviour (document):** `MapAudit` describes itself as the generated list entries do: `x-tarol-kind: list`, operation
  `Tarol.Audit`, its query parameters (`target`, `actor`, `streamType`, `field`, `kind` with its names, `from`, `to`, `after`,
  `limit`), the answer `{ items: AuditRow[], next }`, `x-tarol-errors` (`Auth.Forbidden`, `Auth.Tenant`) and the list's problems,
  so `tarol-codegen` writes a typed `tarolAudit` read (a `Page<AuditRow>`). Before, the endpoint was a bare `RequestDelegate` and
  had no operation. The document needs the application's `AddOpenApi(o => o.AddTarolEndpoints())` (an application with entries).
* **Behaviour (answer):** as a list it now waits for `Tarol-Read-After` (then `Tarol-Stale: true`; a malformed value is 400), answers
  the log's stored checkpoint as `Tarol-Position`, a weak `ETag` of the body (304 for a matching `If-None-Match`), the list's cache
  headers (`Cache-Control: private, no-cache`, `Vary: Authorization`), and **503 `Projection.Building` with `Retry-After`** while the
  log's version has not reached the head of the feed (a new `Version` rebuilding, or a process whose log never ran). The rows are
  unchanged.
* **JSON:** `AuditKind` carries `[JsonConverter(typeof(JsonStringEnumConverter<AuditKind>))]`: serialized with System.Text.Json it
  is its name (as `ActorKind`), which the endpoint always wrote.
* **Public API (Tarol.Audit):** `AuditRow` (the declared row: `before`/`after` are `JsonNode?`), `AuditActorView`,
  `AuditJsonContext` (added to the HTTP JSON options' resolver chain by `AddAudit`, for the document under Native AOT).
* **Tarol.Changes.AspNetCore:** a `JsonNode` member is described as any JSON value ([client-contract §33](client-contract.md)).
* **Tests:** `EndpointTests.Every_row_is_the_declared_AuditRow` (strict: unmapped members and missing required members fail),
  `Like_a_list_it_answers_its_position_and_a_weak_etag_and_waits_for_read_after`, `While_the_log_is_being_built_it_answers_503_with_retry_after`
  (the last two fail without the change); `Tarol.Changes.AspNetCore.Tests.OpenApiAuditTests` (the operation, parameters, page,
  `AuditRow`, `AuditKind` names, `JsonNode`; fails without the change: no `/history` operation).
* **Not verified by running:** `tarol-codegen` itself (Tarol-Svelte) was not run against the document; the test checks what its
  `generate.ts` requires of a list (a known `x-tarol-kind`, an `operationId`, `items` in the 200 schema, typed query parameters,
  no schema without a type) **[verified by reading]**.

### Several targets in one query (Tarol-Net 04, part 3)

* **Need:** a system's page shows the history of the system, its components and their links: one request per object (about 15).
* **Public API:** `AuditQuery.Targets` (`IReadOnlyList<Guid>?`: rows whose target is any of them; empty = no filter; with `Target`
  as well, both must hold) and `AuditQuery.MaxTargets` (100). `IAuditLog.Query` answers 400 `target`/`Range` above it.
* **Behaviour:** `MapAudit` reads every `target` value (`?target=a&target=b`): one value is `Target` as before, several are
  `Targets`. Before, a repeated `target` used the last value. A malformed value is 400 `target`/`Format`. The cursor is unchanged:
  the order is the log's (recorded time, then id) over all targets, so paging works across them. PostgreSQL: `target = ANY($n)`,
  served by the existing `(tenant, target, at DESC)` index; no schema change.
* **Document:** the `target` parameter is an array of UUIDs (form, exploded by default: `?target=a&target=b`), as N-19's set
  filters are (`QueryParameter.Multiple`); a generated client passes several targets as an array (tarol-svelte
  0.1.0-preview.14's array query values). It was one `uuid` until Tarol-Atlas's request Net 05 (item 1, 2026-12-06): a
  client then wrote the repeated key by hand. `OpenApiAuditTests` checks the array; it fails with the scalar **[verified]**.
* **Bounds in the document** (Tarol-Svelte BC-27, 2026-12-06): the `target` array has `maxItems: 100`
  (`AuditQuery.MaxTargets`) and `limit` has `minimum: 1`, `maximum: 200` (`AuditQuery.MaxLimit`), so a client splits many
  targets by the published maximum instead of a copied 100. Before, both were only in the descriptions. Public API (in
  `Tarol.Changes.AspNetCore`): `QueryParameter.MaxItems`, `Minimum`, `Maximum` (`init`, default `null`: nothing emitted, so
  every other list's document is unchanged; the generated transformer sets `maxItems`/`minimum`/`maximum` from them).
  `OpenApiAuditTests` checks the three; it fails without `MaxItems` on `target` and without the emitter's `maximum`
  **[verified]**. The generator snapshots `lists`, `openapi` and `topics` changed by those emitter lines only.
* **Not built:** "the streams whose rows reference this id": the log does not know references; the caller lists the ids.
* **Tests:** `ChangeLogTests.Several_targets_paged_give_the_rows_of_the_separate_queries_merged`,
  `NpgsqlAuditTests.Several_targets_paged_give_the_rows_of_the_separate_queries_merged`,
  `EndpointTests.A_repeated_target_lists_several_objects_and_too_many_are_a_field_error`: paged with `limit` 1 or 2, the same row
  ids as the separate queries merged newest first; all three fail without the change.

### Every aggregate of a module (Tarol Atlas 57, 2026-12-15)

* **Need:** Tarol Atlas audits all 31 aggregates of its model and named each in `AddAudit(a => a.Add<Site>()…)`; an aggregate
  added later was left out unnoticed (its own test compared the list with the codec's stream types).
* **Public API:** `AuditRegistry.AddModule(TarolModule module)`: every aggregate the module registers with the event codec
  (`module.Aggregates`), read through a codec of the module's own (its `Json`), so another module's aggregates are not added.
  `AuditRegistry.Remove<T>()` leaves one out again, e.g. an aggregate kept only for its stored events. A module without
  aggregates adds none; one with aggregates and no `Json` is refused (`InvalidOperationException` naming the module).
* **Behaviour:** none for existing registrations. With the generated module (`[assembly: GenerateTarolModule]`) a new
  aggregate is audited from its first build: `AddAudit(a => a.AddModule(GeneratedModule.Module).Remove<Issue>())`.
* **Not chosen:** `[NotAudited]` on an aggregate class (a third meaning of the attribute, read by no generator yet), and a
  registry that reads the application's codec (`AddAudit` would need it before the services exist, and an application of
  several modules could not audit one of them).
* **Tests:** `RegistryTests` (3: the module's aggregates, `Remove`, no aggregates and no JSON context) and
  `WiringTests.AddModule_feeds_the_log_of_an_application_registered_by_its_module`; with `AddModule` adding nothing the first and
  the wiring test fail **[verified]**.

### The application a change came through (2026-12-25)

* **Public API:** `AuditEntry.Client` and `AuditRow.Client` (`string?`), `client` in `MapAudit`'s answer and its OpenAPI document (optional):
  `OperationContext.Client` of the event ([kernel.md §16](kernel.md)). A generated client gets an optional member.
* **PostgreSQL:** the column `client` in `audit_rows_v<n>` and `audit_access`. The tables have no schema version, so `Script(version)` adds
  it to tables made before, only when it is missing: `ALTER TABLE` locks readers out even when there is nothing to do. The role
  that starts the host must own the tables for that, or a migration tool runs the script first.
* **Limits:** no filter by it. A read or denial does not have it: `AccessRecord` carries the actor, not the context.
* **Tests** **[verified]**: `ChangeLogTests.Each_row_names_the_application_the_change_came_through`,
  `NpgsqlAuditTests.The_application_is_a_column_and_tables_of_before_it_get_it_once`, `EndpointTests` and `OpenApiAuditTests` (the answer).

### Several kinds in one list, and U+0000 (Tarol Meridian, 2026-12-29)

* **Need:** a history of changes read the newest 50 rows of every kind and left the refusals out itself. 50 refused calls of any signed-in
  caller filled the page, and the history looked empty. `kind` took one value (a repeated one used the last).
* **Public API:** `AuditQuery.Kinds` (`IReadOnlyList<AuditKind>?`: rows of any of them; empty = no filter; with `Kind` as well, both must
  hold), as `Targets` beside `Target`.
* **Behaviour:** `MapAudit` reads every `kind` value (`?kind=Created&kind=Changed`): one value is `Kind` as before, several are `Kinds`. A malformed
  value among them is 400 `kind`/`Format`, also `Created,Changed` in one value, which was read as `Changed`. PostgreSQL: a query for changes only does
  not read `audit_access`, one for reads and denials only does not read the rows. No schema change.
* **Document:** the `kind` parameter is an array, so a client generated anew takes `['Changed']` where it took `'Changed'`.
* **U+0000** in `Actor`, `StreamType` or `Field` is 400 with the code `Format`. PostgreSQL refuses the character in a parameter (`22021`): it was a 500.
* **Not built:** a filter by `stream` (an aggregate with every entity it ever had). The rows have the column, but no index leads with it, so it
  would read the tenant's whole log; it needs an index on existing tables. Until then a caller lists the ids as targets.
* **Tests** **[verified]** (each fails without its change): `EndpointTests.A_repeated_kind_keeps_the_changes_in_view_behind_a_page_of_refusals`,
  `EndpointTests.Text_with_U0000_is_a_field_error`, `OpenApiAuditTests` (the array),
  `NpgsqlAuditTests.Several_kinds_give_the_changes_without_reads_and_refusals`.

### Hosts that create the tables at the same time (2026-12-29)

`Script(version)` creates `projections` under the lock of the read tables' preparation ([queries.md §33](queries.md)) and its own tables under
`tarol.audit:<schema>`, so hosts that start together on a new database no longer log `23505`, or fail with it, also when the schema does not exist yet. It takes each
lock only when one of the tables, one of the indexes or one of the columns `client` and `item` is missing: the change log starts while a read table fills a new column. Hosts that added `client`
to older tables at the same time deadlocked (`40P01`): each held a `SHARE` lock from `CREATE INDEX IF NOT EXISTS` and waited for the others' with `ALTER TABLE`. Tests, each
fails without its change **[verified]**: `NpgsqlAuditTests.Hosts_that_create_the_audit_tables_at_the_same_time_all_succeed`,
`NpgsqlAuditTests.A_host_that_waited_while_another_one_created_the_schema_succeeds`, `NpgsqlAuditTests.Hosts_that_add_the_later_columns_at_the_same_time_all_succeed`,
`NpgsqlAuditTests.A_prepared_change_log_does_not_wait_for_a_read_tables_upgrade`.

### The items of a list, and a row for every event (Tarol Meridian, 2026-12-31)

* **Need:** an administrator defines fields inside one object (`FieldDefined(Key, Label)`, `FieldRetired(Key)`). The log compared per object and member, so a field was compared
  with whichever came before it (`"height"` → `"weight"`, `"Height"` → `"Weight"`), two fields with the same label had one row, and an event whose values all repeat (retire,
  restore, retire of one field) left none.
* **Decision:** every event leaves a row. This changes AU-2's "same value as before: no row" to "no row for the field".
* **Public API:** `AuditItemAttribute` and `EventAudit.Item` (Tarol.Primitives), `AuditEntry.Item`, `AuditQuery.Item`, `AuditRow.Item`, `AuditBatch.RemovedValues` (Tarol.Audit).
  `MapAudit` has `?item=`, its rows `item`.
* **`[AuditItem]`** marks the member of an event that names the item. The values are kept per item, every row of the event has `Item`, and the member is no field. The first event of
  an item writes `Created` rows, the first event of its object still those of the object. A null key makes the event one of the object itself.
* **`Item` is the key as a person reads it:** a text or an id as it is, any other key (a number, a record) as its JSON. So `?item=height` finds what the row says. The key is unique
  in its list only: name the target too.
* **`[AuditRemoved]` with an item** writes one `Removed` row with the item and forgets that item's values only; the same key used again starts with `Created`. On an entity's
  `Deleted` event the mark says nothing: the entity goes.
* **TPRM038** (error): an `[AuditItem]` that is `[PersonalData]` (AU-3: the item is plain text on the row, also after an erasure) or `[NotAudited]`, and a second one in an event.
* **One item member per event, and the key alone is the item.** Two lists of one object that use equal keys share the values of members with the same JSON name, and a removal from
  one forgets both. Make them entities, or put the list into the key.
* **Kinds do not depend on batches any more:** an object or item whose first event sets no field is remembered with an empty value, so its next event is `Changed` also when it
  comes in a later batch. A rebuild writes the rows of the running log, `Kind` included.
* **One host, one batch at a time** (Tarol.Queries): `ProjectionHost.RunOnce` and `CatchUp` wait for a batch that runs. A `CatchUp` beside the running loop, as in a test of an app, could
  write events a second time from the checkpoint the loop had moved. The log stored nothing new for them before; now each left a row without a field. Two hosts were guarded already.
* **PostgreSQL:** a column `item` (text, null), added to existing tables as `client` was, by the hosts or with `Script(version)`; it needs the tables' owner. No index: a query names the
  target too. `audit_values.field` holds the item's JSON, U+001F and the member; an item longer than 256 characters is its SHA-256 there, because an index entry holds 2.7 KB.
  The host reads the last values of all items of the objects in a batch.
* **After marking,** raise `a.Version`: without it the marked events go on from no value at all (`Created` again), and past events that repeated a value have no row. The rows that
  existed keep their ids.
* **An `IAuditStore` of your own** stores and filters `Item`, and deletes `AuditBatch.RemovedValues` before it writes `Values`; else a key used again is compared with the item removed.
* **Tests** **[verified]** (each fails without its change): `ItemContract` in memory (`ItemTests`) and in PostgreSQL (`NpgsqlItemTests`): two fields and the first changed, equal labels, repeated
  values, a key used again, a removed object, a removal as the first event, paging, a rebuild in one batch; `ChangeLogTests` (two tests said "no row" before;
  `Two_runs_of_one_host_at_the_same_time_handle_an_event_once`), `NpgsqlAuditTests` (the columns), `EndpointTests.The_rows_of_one_item_are_asked_by_its_key`, `OpenApiAuditTests`, `AuditCatalogTests`, `PersonalDataDiagnosticTests.TPRM038_*`.
* **Suppressions:** none.

### The rows of one commit in the order of its events (2027-01-01)

* **Before**: the log is read by time, then id. All events of a commit have one time, and the id was a hash, so the rows of one save came in any order.
* **Now** the id of a row begins with the event's position in the store (48 bits) and the field's place in the event, counted down (12 bits); the last 62 bits are the hash as before. The
  list stays newest first: the last event of a save on top, the fields of one event in the order of its members. Read backwards, the events come as they were raised.
* **No change** of the schema, the API or the cursor; both stores sort by the same two columns as before, and an `IAuditStore` of your own needs no change.
* **Rows that exist keep their ids** and their order until `a.Version` is raised; then the log is built anew with the new ids, the same at every later rebuild. Don't keep a row's id elsewhere across this
  one rebuild. Rows of reads and denials have a random id of their time, as before.
* **Limit**: more than 4,096 members of one event, or a store with more than 2^48 events: the order among these is any again, the ids stay unique.
* **Tests** **[verified]**: `ItemContract.The_rows_of_one_commit_come_in_the_order_of_its_events` in memory and in PostgreSQL (five events, several fields each, pages of one row, a rebuild); it fails without the change.
* **Suppressions:** none.

## Tests and verification

* `Tarol.Audit.Tests` (13): `ChangeLogTests` (7: before/after, device time, entities and removal, sealing and erasure, same name
  no row, filters/cursor/tenants, rebuild), `WiringTests` (4), `EndpointTests` (2). `Tarol.Primitives.Tests.AuditCatalogTests` (1).
* `Tarol.Audit.Npgsql.IntegrationTests` (4, Docker): sealed values and erasure, entities/paging/filters/tenants, rebuild and the
  checkpoint guard, reads and denials with retention and tenant erasure.
* `Tarol.Audit.AotSmoke` and `Tarol.Audit.Npgsql.AotSmoke`: 0 IL warnings; the Npgsql app's database checks ran against
  PostgreSQL 17 with `TAROL_PG` **[verified]**.
* `Tarol.Audit.PackageTests`: consumer of the packed packages.
* Suppressions: none.

Full verification 2026-11-26 **[verified]**: `dotnet format --verify-no-changes` clean; `dotnet build Tarol.slnx` 0 warnings;
`dotnet test --solution Tarol.slnx` with Docker 2325 tests: 2 generator snapshots (`Orders`, `Gallery`) differed by the intended
`Audit = new EventAudit(false, true, [])` on entity `Deleted` events and were accepted, then 181 of 181; `dotnet pack -c Release` +
`eng/verify-packages.sh` exit 0 (`skills/tarol-audit`, `skills/tarol-audit-npgsql` in the packages and the consumer's assets);
`eng/aot-smoke.sh` exit 0, 30 apps, 0 IL warnings.

## Skill evaluation checklist

| Task | Expected skill and API | Mistakes to avoid |
|---|---|---|
| a change log of the children's data | `tarol-audit`: `AddAudit(a => a.Add<Child>())`, `UseNpgsqlAudit()`, `MapAudit` | one reaction per event, an audit aggregate |
| audit every aggregate of the model | `AddAudit(a => a.AddModule(GeneratedModule.Module))`, `.Remove<T>()` for one left out | listing each `Add<T>()` by hand |
| a checksum member that is no fact | `[property: NotAudited(Reason = …)]` | filtering rows after the fact |
| the time of an offline capture | `[property: AuditTime] DateTimeOffset At` or `Tarol-Captured-At` | a string member |
| erase a child but keep "who changed what when" | `EraseSubject`; values read `null`, rows stay | deleting rows |
| a typed history in the UI client | `MapAudit` + `AddOpenApi(o => o.AddTarolEndpoints())`; the generated `tarolAudit` read, `AuditRow` | typing the rows by hand from the JSON |
| "changed by Anna through the assistant" | `AuditRow.client` with the actor; the app maps ids to names | taking the client for the actor |
| "show what changed on this asset" | `?kind=Created&kind=Changed&kind=Removed` or `AuditQuery.Kinds` | reading every kind and dropping `Denied` rows from the page |
| the history of one field an administrator defined | `[property: AuditItem] string Key` in every event of the list, `AuditQuery { Target, Item }` | `[AuditItem]` on an entity's id, on a personal member, or no new `a.Version` |
| log sensitive reads | `[Endpoint(…, Sensitive = true)]` with `AddAudit` | a path-matching middleware |
