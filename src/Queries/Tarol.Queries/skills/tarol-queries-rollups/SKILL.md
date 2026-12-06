---
name: tarol-queries-rollups
description: >-
  Use when a Tarol list row must show something computed from the rows of another projection that reference it: how many
  components a system has, which systems list a vendor, the links pointing at a component. Covers [Count<TRow>],
  [Collect<TRow>] with Where, list-of-ids references, hosting, read-after-write, rebuilds and TQRY008. Do not add a When for
  another aggregate's event, count in the client, write an SQL projection for it, or decompile the package.
---
# Tarol.Queries: rollup columns ([Count], [Collect])

A rollup is the reverse of a `[From]` copy (skill `tarol-queries`): a member of row `A` computed from the rows of projection
`B` whose reference column holds `A`'s id. It is a column like any other: filter, `[Sort]`, range, set, OpenAPI.

## Rules

1. `[Count<TFrom>(nameof(TFrom.Reference))]` on an `int` member: the number of `TFrom` rows referencing this row.
   `[Collect<TFrom>(nameof(TFrom.Reference), nameof(TFrom.Member))]` on an `IReadOnlyList<T>` or `T[]` member (`T`: `Guid`,
   `string`, `short`, `int`, `long`; no enums): the distinct values of `Member`, sorted like the store sorts (ids in
   PostgreSQL's `uuid` order). `nameof(TFrom.Id)` collects the referencing rows' ids.
2. `TFrom` is another `[Projection]` row (not this row, not `Sql = true`). The reference is a `Guid`, `Guid?` or a list of ids
   (`Guid[]`, `IReadOnlyList<Guid>`) column of `TFrom`; a list counts a row once even if it lists the id twice.
3. `Where = nameof(TFrom.IsActive)` keeps only rows whose non-nullable `bool` column is `true`. A computed column
   (`public bool IsActive => State == PartState.Active;`) works.
4. `Of` may be a scalar column (nulls skipped) or an array column (the union of the arrays).
5. The member needs `{ get; init; }`. Add a rollup with a new `Version` of the row.
6. Reference, `Where` and `Of` are `TFrom`'s own columns: not a rollup of `TFrom` (TQRY008). A copy of a rollup is TQRY007.
   A rollup over a copied column works. Transitive closures (everything a component depends on, recursively) are not offered.
7. Host **both** projections in every process that projects them: `p.Add<SystemRow>().Add<ComponentRow>()`. The writes of
   either side keep the rollup in step in the same batch and transaction; the stores come from `IReadModels`.
8. While the referencing projection builds, a list of the rolled-up rows answers 503 (`ProjectionState.Building`);
   `IProjectionPositions.WaitFor<SystemRow>` waits for the referencing projection too.

## Example

```csharp
[Projection("systems", Version = 2)]
public sealed partial record SystemRow(Guid Id, [Sort] string Name, IReadOnlyList<Guid> SupportedBy)
{
    [Count<ComponentRow>(nameof(ComponentRow.System), Where = nameof(ComponentRow.IsActive))]
    [Sort] public int Components { get; init; }

    [Collect<ComponentRow>(nameof(ComponentRow.System), nameof(ComponentRow.Frameworks), Where = nameof(ComponentRow.IsActive))]
    public IReadOnlyList<string> Frameworks { get; init; } = [];

    public static SystemRow When(SoftwareSystem.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.SupportedBy);
}

[Projection("components")]
public sealed partial record ComponentRow(Guid Id, string Name, Guid System, string[] Frameworks, bool IsActive)
{
    [Collect<LinkRow>(nameof(LinkRow.Target), nameof(LinkRow.Source))]       // the components that need this one
    public IReadOnlyList<Guid> NeededBy { get; init; } = [];

    public static ComponentRow When(Component.Added e, RecordedEvent r) => new(r.StreamId, e.Name, e.System, e.Frameworks, true);
    public ComponentRow When(Component.Decommissioned e) => this with { IsActive = false };
}

[Projection("vendors")]
public sealed partial record VendorRow(Guid Id, string Name)
{
    [Count<SystemRow>(nameof(SystemRow.SupportedBy))]                          // a list-of-ids reference
    [Sort] public int Supports { get; init; }

    public static VendorRow When(Vendor.Created e, RecordedEvent r) => new(r.StreamId, e.Name);
}
```

Host: `builder.UseInMemoryReadModels().AddProjections(p => p.Add<VendorRow>().Add<SystemRow>().Add<ComponentRow>().Add<LinkRow>())`.
Query: `new ListQuery(tenant) { Sort = "components", Descending = true, Ranges = [new RangeFilter("components", RangeBound.AtLeast, 1)] }`.
Test: `ProjectionTest<SystemRow>.Create()` hosts the components projection too; `Given(...)`, then `await test.CatchUp()`.

## How it stays right (rebuilds and order)

* A write of `ComponentRow` recomputes the systems it referenced before and after (a move updates both), a write of
  `SystemRow` computes its rollups from the components table as it is. Either order of events gives the same row.
* Erasure and retention of a component recompute its system.
* A rebuild of either side alone (a new `Version`) ends with the same rows; when the referencing projection becomes current,
  every rollup over it is recomputed once.
* Npgsql: one `(tenant, reference)` index on the referencing table, an advisory lock per rolled-up table orders concurrent
  writers (skill `tarol-queries-npgsql`).

## Common mistakes

| Mistake | What happens |
|---|---|
| `[Count]` on a `long`, `[Collect]` on `List<Guid>` or of an enum column | TQRY008 "the rollup type … is not supported" |
| a reference that is a `string`, the key `Id`, or a rollup of `TFrom` | TQRY008 "is no reference column" / "is itself a rollup" |
| `Where` on a `bool?` or a non-bool member | TQRY008 "the filter … is no bool column" |
| `[Count<ComponentRow>]` inside `ComponentRow`, or on an `Sql = true` row | TQRY008 |
| a member with both `[From]` and `[Count]`, two rollups on one member | TQRY008 |
| `[From<SystemRow>(…, nameof(SystemRow.Components))]` | TQRY007: a copy of a rollup would go stale |
| `new InMemoryReadModelStore<SystemRow>()` for a row with rollups | `InvalidOperationException` "rolls up the rows of other projections" |
| hosting only `SystemRow` | the rollup counts nothing until the components are projected, and the list stays 503 |
| `When(Component.Added e)` on `SystemRow` to count | TQRY003 (one aggregate per row) |

## AOT

The generator writes the descriptors (`ProjectionCount<TRow, TFrom>`, `ProjectionCollect<TRow, TFrom, TElement>`) with
delegates; no reflection. The Npgsql store computes the values in SQL and writes the row's `jsonb` with your
`JsonSerializerContext`.
