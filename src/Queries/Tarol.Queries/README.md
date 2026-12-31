# Tarol.Queries

Projections and read models for [Tarol](https://github.com/CLorat/Tarol-Net): a row record with `When(event)` methods
under `[Projection(name, Version)]` gets a generated switch and column map; a hosted `ProjectionHost` per projection reads
the store's event feed after its checkpoint and writes the rows and the checkpoint in one guarded batch, idempotent by
stream version; list queries with equality filters, whitelisted sorts, an opaque cursor, a bounded offset and a page ETag;
read-your-writes waits; an in-memory read store and `ProjectionTest`. Native-AOT ready.

The PostgreSQL read tables are in `Tarol.Queries.Npgsql`; the GET endpoints over query records in `Tarol.Changes.AspNetCore`.

## Install

```bash
dotnet add package Tarol.Queries          # brings Tarol.Persistence; the generator is bundled
```

## 30 seconds

```csharp
[Projection("auction-list", Version = 1)]
public sealed partial record AuctionRow(Guid Id, string Title, string Seller, [Sort] DateTimeOffset EndsAt,
    AuctionStatus Status, [Sort] decimal HighestBid, int Bids)
{
    public static AuctionRow When(Auction.Opened e, RecordedEvent r)                 // creates the stream's row
        => new(r.StreamId, e.Title, e.Seller, e.EndsAt, AuctionStatus.Open, 0m, 0);
    public AuctionRow When(Auction.BidPlaced e) => this with { HighestBid = e.Amount, Bids = Bids + 1 };
    public AuctionRow When(Auction.Closed e) => this with { Status = AuctionStatus.Closed };
}

// the worker process hosts the projection; every process that reads registers the read store
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>())
    .UseInMemoryStore()
    .UseInMemoryReadModels()                                                          // UseNpgsqlReadModels() in production
    .AddProjections(p => p.Add<AuctionRow>());

// a page: tenant first, equality filters, a [Sort] column, the cursor of the previous page
var page = await readModels.Store<AuctionRow>().Search(new ListQuery(tenant)
{
    Filters = [new ColumnFilter("status", AuctionStatus.Open)],
    Sort = "ends_at",
    After = previous?.Next,
}, ct);
```

## What runs

| Piece | What it does |
|---|---|
| generator | implements `IProjection<TRow>` explicitly: `Name`, `Version`, `StreamType` (of the one aggregate the `When`s read), `Columns` (every scalar member except `Id`/`Tenant`/`Version`/`Doc`, in snake case), `Apply` (static `When` without a row, instance `When` with one, otherwise the same row) |
| `ProjectionHost<TRow>` | per batch (default 2,000 events): the feed after the checkpoint, the events of its stream type, the stored rows of their streams, `Apply` per event skipping versions ≤ the row's, then one `Write`: checkpoint moved from the position it read (guarded: a second runner is refused and re-reads), rows upserted. `Building` until it has every commit there was when it came to the end of the feed (also those an open transaction holds back), then `Current`. Backoff on errors, a span `project <name>` of `Tarol.Queries`, logs 12001–12003 |
| `IProjectionQuarantine` | a stream whose data cannot be applied (a value the table refuses, an event that does not decode) is set aside instead of stopping the projection: its row stays as it was, log 12005, dead letters of the kind `projections`, retried on a re-drive, after new events and once by every new process (a deployment with the fix). An error that hits every stream still stops the projection, and transient errors and a missing master key are retried. Design: `docs/migration/queries.md` §31 |
| `ISqlProjection` / `SqlProjectionHost` | your own SQL in the batch transaction (cross-stream tables), on a store that implements `ISqlProjectionStore` |
| `ListQuery` / `Page<T>` / `Cursor` | tenant always, equality filters (a `null` value: `IS NULL`), `Texts` (a search by part of a text, upper and lower case alike, without an index; `docs/migration/queries.md` §36), one sort (a `[Sort]` column or the id) with the id as tie-break, `Limit` 1–200, `After` (cursor bound to sort and filters) or `Offset` ≤ 1,000, `Count` opt-in, `Facets` (≤ 8 columns of an id, text, bool or enum, or arrays of them: the rows of the filters per value, the most frequent first, ≤ 500 values with `Capped`; both stores, `docs/migration/queries.md` §28); the page has `Next`, a weak `ETag` over (id, version), `Next`, `Total` and the facets, the checkpoint `Position` |
| `[From<TRow>(reference, member)]` | a copied column (Tarol Atlas 03): a member of another projection's row, found through a `Guid` reference column, kept in step. The host never reads the feed past the referenced projection's checkpoint and passes the store the referenced streams of each batch; the store copies into new rows and re-copies into every row referencing a changed one (chains included). An erasure or retention of a referenced stream clears the copy. Design: `docs/migration/queries.md` §21 |
| `[Count<TRow>(reference)]`, `[Collect<TRow>(reference, member)]` | rollup columns (Tarol Atlas 07): the number of rows of another projection whose reference column (a `Guid` or a list of ids) holds this row's id, or the distinct values of one of their columns, optionally filtered by a `bool` column (`Where`). A write of the referencing projection recomputes the rows it referenced before and after, a write of this one computes its rollups from the referencing table, and the batch that makes the referencing projection current recomputes them all, in the writing transaction. Lists answer 503 while the referencing projection builds. Design: `docs/migration/queries.md` §23 |
| `[Max<TRow>(reference, member)]`, `[Min<TRow>(reference, member)]` | the highest or lowest value of a scalar column of the referencing rows, kept in step like `[Count]` (also when the column or the `Where` is a `[From]` copy that changes upstream). The member is `T?` (`null` when no row matches, never a default enum member) of an enum (declaration order, its numbers rising in it), `short`, `int`, `long`, `decimal`, `DateOnly`, `DateTimeOffset` or `string`; it filters and ranges, and is no `[Sort]` (nullable). With `Within = nameof(Parent)` (a `Guid`/`Guid?` column of the row itself) the value also covers the rows referencing every row below it, to any depth, entered only where `WithinWhere` (a `bool` column of the row) is true; a loop in the hierarchy ends. Design: `docs/migration/queries.md` §26, §27 |
| `IProjectionPositions` | `WaitFor<TRow>(position, timeout)`: the host's signal in its process, the stored checkpoint polled elsewhere; a row with rollups waits for the projections it rolls up over too |
| `QueryRows` | the rows of a query for a reading reaction (N-8, skill `tarol-reactions`): `[OnEvent<T>]` factory `From(e, recorded, QueryRows rows)` returning `IAsyncEnumerable<X>`, one change per row. It waits until the projection has handled the event (`QueryRowsOptions.Wait`, default 30 s; then `TimeoutException` and the row is retried), reads the event's tenant only, page by page in the id order, with the filters the factory adds. Needs the read stores and the projection's positions in the worker's process. For a reading change (`IReads<T, QueryRows, long>`, N-37, skill `tarol-changes`) it is created for the operation's tenant and `Count<TRow>(filters)` counts the rows without waiting: 503 `Projection.Building` while the projection builds |
| `IProjectionObserver` | told after every written batch that changed rows (`ProjectionWritten`: projection, tenants, position, state; no row data); `AddProjections` gives each host the observers in DI. `UiEventsBuilder.FindingsChanged` (Tarol.Messaging.SignalR) is one. Called on the host's loop: return at once; a failure is logged (12012) |
| `InMemoryReadModels`, `ProjectionTest<TRow>` | the same semantics in memory (ordinal text, uuids in PostgreSQL order) for tests |

## Rules

* A projection never decides and never reads another aggregate: `When` methods are pure functions of the row and the
  event. A decision never reads a projection (it lags the commit).
* Rows are per stream, keyed (tenant, stream id). Totals across streams are an `ISqlProjection`.
* A value of another aggregate's row is a `[From]` copy, not a `When` for its events (TQRY003); host the referenced
  projection too, or the copying one waits at the start.
* A count, list, highest or lowest value of the rows that reference a row is a `[Count]` / `[Collect]` / `[Max]` / `[Min]` rollup; host the referencing projection too.
* Changing the row or its logic means `Version + 1`: the new version builds from the start next to the old one.
* Lists are tenant-scoped; row rules (`ChangeHandler<,>`) do **not** run on lists.

## Diagnostics

| Id | When |
|---|---|
| TQRY001 | `[Projection]` on a type that is not a non-generic `partial record` class (containing types partial), a bad name or version |
| TQRY002 | no static `When` creating the row, or two `When`s (of one kind) for one event |
| TQRY003 | a `When` that takes no event of the projection's one aggregate, a second parameter other than `RecordedEvent`, or returns another type |
| TQRY004 | `[Sort]` on a member without a non-nullable column |
| TQRY007 | `[From]` the store cannot keep in step: a referenced row per entity, of an SQL projection or the row itself, a reference that is no `Guid` column or itself a copy, a copy of a rollup, a type mismatch, no `init` |
| TQRY008 | `[Count]` / `[Collect]` / `[Max]` / `[Min]` the store cannot keep in step: over a non-projection, an SQL projection or the row itself, a reference that is no `Guid` / list-of-ids column, a `Where` that is no `bool` column, a reference, filter or collected column that is itself a rollup, an unsupported member type (`int` for a count; `IReadOnlyList<T>` or `T[]` of `Guid`, `string`, `short`, `int`, `long` for a collection; `T?` of an orderable scalar for a max or min, an enum whose numbers fall in declaration order), a `Within` that is no `Guid`/`Guid?` column of the row itself or is a copy or rollup, a `WithinWhere` that is no `bool` column or lacks `Within`, a copy and a rollup on one member, no `init` |

## Operations (step 15)

Meter `"Tarol.Queries"`: `tarol.projections.events`, `tarol.projections.batches` (outcome written | refused),
`tarol.projections.batch.duration`. `IProjectionGate` lets one host of a projection version run (`IsRunner`); the
PostgreSQL read stores provide one.

* **Connections**: a batch borrows a pooled connection while it reads and writes, and a feed `NOTIFY` wakes every
  projection at once. `AddProjections` therefore lets at most 8 batches of the process run at once
  (`ProjectionConcurrency`, `ProjectionConcurrency.DefaultMax`); the others wait in arrival order, a few milliseconds each.
  Change it with `p.MaxConcurrentBatches(n)` (more for faster parallel catch-up, when the pool and `max_connections`
  allow). A host you create yourself has no limit unless you set `Concurrency`. Up to 0.1.0-preview.29 there was no
  limit: 96 projections kept about 96 pooled connections.

* **Personal data (step 16)**: `IReadModelStore.Replace`/`Remove` and `ProjectionEraser<TRow>`, the erasure participant `AddProjections` registers for every projection: it re-folds an erased subject's streams without moving the checkpoint.

## Links

* Concept: `docs/architecture/queries.md`; decisions QR-1 … QR-7: `docs/migration/queries.md`.
* Agent skill: `skills/tarol-queries/SKILL.md` (in this package).
* Findings (a state the domain allows but that should not stay so, read in SQL with `today` as a parameter): skill
  `skills/tarol-findings/SKILL.md`, [architecture/queries.md §11](https://github.com/CLorat/Tarol-Net/blob/main/docs/architecture/queries.md).
