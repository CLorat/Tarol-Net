---
name: tarol-list-endpoints
description: >-
  Use when a Tarol projection is read over HTTP: [Endpoint("GET …")] on an IQuery<TRow> record (filters, a Sort enum,
  [FromClaim], paging with after/limit/offset/count, facet counts (?facets=), Tarol-Read-After, 503 while building), one row with IRowQuery<TRow>, rows
  scoped by domain data with IListScope<TQuery> and RequiresScope, set filters from repeated query keys (string[]? Tags), a search box with [Contains], and fixing TQRY005, TQRY006 and TWEB002 for queries. The
  projection itself is skill tarol-queries. Do not add a request parameter for "my" rows, and do not write a Minimal API
  endpoint that reads IReadModels.
---
# List and row endpoints (Tarol.Changes.AspNetCore)

A query record names a projection row (`IQuery<TRow>`: a page, `IRowQuery<TRow>`: one row) and carries `[Endpoint("GET …")]`; the
generator writes the endpoint, its access check (the role map's `Read<T>`, for one row the row rules too), and its OpenAPI operation. Rows come from the
projection of skill `tarol-queries`.

## Rules and example


```csharp
public enum AuctionSort { EndsAt, [Descending] HighestBid }

[Endpoint("GET /auctions", Policy = "auctions:read")]
public sealed record AuctionSearch(AuctionStatus? Status, string? Seller, AuctionSort Sort = AuctionSort.EndsAt) : IQuery<AuctionRow>;

[Endpoint("GET /my/auctions")]
public sealed record MyAuctions([FromClaim("sub")] string Seller) : IQuery<AuctionRow>;
// one row (TN-54): the caller's tenant's row of a [PerTenant] aggregate, or by a route id; 404 X.NotFound, ETag = row version
[Endpoint("GET /house/row")] public sealed record TenantHouseRow : IRowQuery<HouseRow>;
[Endpoint("GET /auctions/{auction}/row")] public sealed record AuctionRowById(Guid Auction) : IRowQuery<AuctionRow>;
```

* Filter members are **nullable** and named like a row member (`Status` → column `status`); `?status=Open` (enum names,
  case-insensitive). A member named `Sort` of an enum whose members name `[Sort]` members (or `Id`) is the order.
* Ranges (TN-44): `[AtLeast(nameof(Row.Day))] DateOnly? From, [AtMost(nameof(Row.Day))] DateOnly? Until` lists
  `?from=2026-11-01&until=2026-11-30` (both inclusive, both optional; a null column never matches). The member's type is
  the column's (TQRY005 otherwise); mark the column `[Sort]` when the range is the common case, for the index.
* A search box: `[Contains(nameof(Row.Name), nameof(Row.Key))] string? Q` lists the rows where one of these texts contains `?q=`, in upper or
  lower case (`É` = `é`, not `e`; `%` and `_` are ordinary). At most 100 characters (400 `Length`), empty = no search. It reads the tenant's rows
  one by one, without an index: for some ten thousand rows; ranked results or more text: `Tarol.Search`.
* `?sort=HighestBid` names an enum member (case-insensitive); a member without `[Descending]` ascends. The default is
  the `Sort` member's default value.
* A text filter with the character U+0000 is 400 `Format` on its member: no stored text has it. Do not check for it yourself.
* `[FromClaim("sub")]` binds the caller's claim (403 without it); never add a request parameter for "my" rows. The row's
  column must hold the same value (store the actor's id, e.g. `context.Operation.Actor.Id`, in the event).
* Paging keys: `limit` (default 50, ≤ 200), `after` = the previous page's `next`, `offset` (≤ 1,000), `count=true`. Answer:
  `{ "items": […], "next": "…" | null, "total": n }`, weak `ETag` (304), `Tarol-Position`.
* Figures without rows: `?facets=status,categories&limit=1` counts every row of the filters and the caller's scope per value
  of the list's **own** enum, `bool?` or `Guid?` filters (and `Guid[]?`/enum-array set filters, per element). Answer adds
  `"facets": { "status": [{ "value": "Open", "count": 4 }, …] }` (the filter's text: an enum's name, a UUID, `true`; `null`
  for rows without one; most frequent first, ≤ 500) and `"facetsCapped": [names]`. Another name is 400 `facets: Unknown`:
  add the filter member to count by a column. Never page through a list to count it.
* Read your own write: send the change answer's `Tarol-Position` (text `<transaction>.<position>`, e.g. `7341.1000412`;
  copy it as it is) as `Tarol-Read-After`; after 2 s the list answers with
  `Tarol-Stale: true`. 503 + `Retry-After` while a new projection version builds (also while an open transaction holds events back from it). A test or start-up step waits for all hosts of
  the process with `ProjectionHosts.WaitUntilCurrent(timeout, ct)` (`Building` names the rest) instead of retrying on 503;
  `p.ReadyWhenCurrent()` keeps readiness down until then. A host that keeps failing names why in `host.LastFailure`
  (`ProjectionHosts.Failing`, also in the readiness text).
* Grant the list or row query with the role map: `roles.Role("bidder").May<Read<Auction>>()`. Row rules do not run on lists.
* **One row by id is judged like a view**: the endpoint loads the row's aggregate and runs its `ChangeHandler<Read<T>, T>` rules
  and a `ViewHandler<TRowQuery, T>` (403 with the rule's code, never a 304). A rule can only refuse the row; the grant comes from
  the role map. For a `PerEntity` row, `T` is the aggregate that holds the entity. The rule sees the aggregate as it is now; the row can
  be older while the projection lags. A row of an `Sql` projection has no aggregate: give it an `IListScope<TRowQuery>` with
  `RequiresScope = true`; a row outside the scope is 404. A scope works on every row query.
* Rows that depend on domain data ("a parent sees only their children's entries"): implement `IListScope<TQuery>` and
  mark the entry `RequiresScope = true` (startup fails without the registration). When an `IRelation` already answers "the
  ids this caller is related to" (the one `MayRelated` grants by), `services.AddRelationScope<TQuery, TRelation>("id")` is the
  scope (`"id"` = the row id, or an id / id-array column); it does not grant the list: `Read<T>` still must.

```csharp
[Endpoint("GET /logs", RequiresScope = true)]
public sealed record Logs(Guid? Child) : IQuery<LogRow>;          // LogRow(Guid Id, Guid Child, Guid[] Tagged, …)

public interface IChildren                                         // your port: null = every child
{
    ValueTask<IReadOnlySet<Guid>?> Visible(ClaimsPrincipal user, DateTimeOffset now, CancellationToken ct);
}

public sealed class ChildScope(IChildren children) : IListScope<Logs>
{
    public async ValueTask<ListScope> Scope(ChangeContext context, ClaimsPrincipal principal, CancellationToken ct)
        => await children.Visible(principal, context.Now, ct) is { } visible
            ? ListScope.In(nameof(LogRow.Child), visible)           // = ANY(…); on Guid[] Tagged: overlap (&&)
            : ListScope.All;                                       // null: the owner sees every row
}
// services.AddScoped<IListScope<Logs>, ChildScope>();
```
  An empty set (or `ListScope.None`) answers an empty page, never an unfiltered one. `SetFilter.IdColumn` ("id") filters
  the row id. The scope binds the cursor (another scope's cursor is a 400) and the page cache key.
* Array members (`Guid[]`, `string[]`, `int[]`, `long[]`, `short[]`, an int enum's array, or `IReadOnlyList<T>` of them)
  are array columns: set filters only, never a sort or an equality filter.
* Set filters from the request (N-19): a nullable array query member (`string[]? Tags` or `IReadOnlyList<T>?`) reads the
  repeated key, `?tags=a&tags=b`. On an array column of the same element type the row shares a value with the set
  (overlap); on a scalar column the row's value is one of them (IN, e.g. `AuctionStatus[]? Status`). Absent: no filter.
  A value that does not parse is a `Format` field error (400). Not with `[FromClaim]`, a route value or a range bound.
  OpenAPI: an array schema of the element (`style: form`, `explode: true`: the defaults).
* Only the row goes in your `JsonSerializerContext`; the query record is bound by generated code. An `ISqlProjection`'s
  tables are not served by list endpoints: read them behind your own port.
* Register the read models in the API process too (`UseNpgsqlReadModels()` / `UseInMemoryReadModels()`).

## Common mistakes

| Mistake | What happens |
|---|---|
| a scope that returns `ListScope.All` when the caller's set is empty | the caller sees every row: return the empty set (or `ListScope.None`) |
| `RequiresScope = true` without the registration, or on a change | `InvalidOperationException` at `MapChanges`; TWEB002 |
| a `ViewHandler<TQuery, T>` for a list, or for a row query of an `Sql` projection | `MapChanges` throws "has the row rule …, which can never run": use an `IListScope<TQuery>` |
| a `ViewHandler<TRowQuery, TOther>` that names another aggregate than the projection's | `MapChanges` throws "judges another aggregate and can never run" |
| a `Read<T>` row rule, and a row query of an `Sql` projection without a scope | `MapChanges` throws: register an `IListScope<TQuery>` (`ListScope.All` when the rule does not concern those rows) |
| a non-nullable filter, a member naming no column, a sort naming a non-`[Sort]` member | TQRY005 |
| `string? Tags` on an array column; `int[]? Tags` on a `string[]` column; `?tags=a,b` | TQRY005 "is an array: filter it with an array member"; TQRY005 "holds string, not int"; one value `a,b` |
| `[FromClaim]` on a member the route also names | TQRY006 (warning: the claim wins) |
| `IQuery<TRow>` with POST | TWEB002 |
| a list answer 403 for a caller who may read single auctions by a row rule | lists need the role map's `Read<T>` |
| a list of one row and `items[0]` in the client | `IRowQuery<TRow>`: one row, 404 when missing, `ETag` = the row's version (304 only when nothing but events can change the row: no copies, rollups, SQL or `[PersonalData]`) |

## AOT

The endpoints are generated; the row goes through your `JsonSerializerContext`, the query record is bound by generated code.
