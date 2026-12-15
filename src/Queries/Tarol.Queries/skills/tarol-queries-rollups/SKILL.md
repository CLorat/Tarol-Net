---
name: tarol-queries-rollups
description: >-
  Use when a Tarol list row must show something computed from the rows of another projection that reference it: how many
  components a system has, the links pointing at a component, the highest protection level of the processes needing a space.
  Covers [Count<TRow>], [Collect<TRow>], [Max<TRow>], [Min<TRow>] with Where, Within (a hierarchy: the spaces inside a space),
  list-of-ids references, hosting, rebuilds and TQRY008. Do not add a When for another aggregate's event, compute it in the client, or write an SQL projection for it.
---
# Tarol.Queries: rollup columns ([Count], [Collect], [Max], [Min])

A rollup is the reverse of a `[From]` copy (skill `tarol-queries`): a member of row `A` computed from the rows of `B` whose
reference column holds `A`'s id. A column like any other: filter, `[Sort]`, range, set, OpenAPI.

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
5. `[Max<TFrom>(reference, member)]` / `[Min<…>]` on a `T?` member: the highest / lowest value of a scalar `T` or `T?` column,
   `null` when no row matches (never a default enum member). `T`: an enum (declaration order, its numbers rising), `short`,
   `int`, `long`, `decimal`, `DateOnly`, `DateTimeOffset`, `string`. Filter and range it; it cannot be `[Sort]` (nullable).
   `Within = nameof(Parent)` (a `Guid`/`Guid?` column of **this** row) also reads the rows referencing every row below it, to
   any depth; `WithinWhere = nameof(IsActive)` (a `bool` column of this row) enters only such rows. A loop ends. Max/min only.
6. The member needs `{ get; init; }`. Add a rollup with a new `Version` of the row.
7. Reference, `Where` and `Of` are `TFrom`'s own columns: not a rollup of `TFrom` (TQRY008). A copy of a rollup is TQRY007.
   A rollup over a copied column works, also in `Where` (a re-rated process re-copies, which recomputes). Other transitive
   closures (everything a component depends on through links) are not offered.
8. Host **both** projections in every process that projects them: `p.Add<SystemRow>().Add<ComponentRow>()`. The writes of
   either side keep the rollup in step in the same batch and transaction; the stores come from `IReadModels`.
9. While the referencing projection builds, a list of the rolled-up rows answers 503 (`ProjectionState.Building`);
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

The highest rating of the processes that need a space, copied into each need and rolled up:

```csharp
public enum ProtectionLevel { Public, Internal, Restricted, HighSecurity }    // lowest first

[Projection("needs")]
public sealed partial record NeedRow(Guid Id, Guid Process, Guid Space, bool IsActive)
{
    [From<ProcessRow>(nameof(Process), nameof(ProcessRow.Protection))]
    public ProtectionLevel ProcessProtection { get; init; }

    public static NeedRow When(Need.Created e, RecordedEvent r) => new(r.StreamId, e.Process, e.Space, true);
    public NeedRow When(Need.Retired e) => this with { IsActive = false };
}

[Projection("spaces")]
public sealed partial record SpaceRow(Guid Id, [Sort] string Name, Guid? Parent)
{
    [Max<NeedRow>(nameof(NeedRow.Space), nameof(NeedRow.ProcessProtection), Where = nameof(NeedRow.IsActive))]
    public ProtectionLevel? Protection { get; init; }                         // null: no active need

    [Max<NeedRow>(nameof(NeedRow.Space), nameof(NeedRow.ProcessProtection), Where = nameof(NeedRow.IsActive), Within = nameof(Parent))]
    public ProtectionLevel? Earned { get; init; }                             // and the spaces inside it, to any depth

    public static SpaceRow When(Space.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.Parent);
}
```

Filter: `new ColumnFilter("protection", null)`, `new RangeFilter("protection", RangeBound.AtLeast, ProtectionLevel.Restricted)`.

Host: `builder.UseInMemoryReadModels().AddProjections(p => p.Add<VendorRow>().Add<SystemRow>().Add<ComponentRow>().Add<LinkRow>())`.
Query: `new ListQuery(tenant) { Sort = "components", Descending = true, Ranges = [new RangeFilter("components", RangeBound.AtLeast, 1)] }`.
Test: `ProjectionTest<SystemRow>.Create()` hosts the components projection too; `Given(...)`, then `await test.CatchUp()`.

## How it stays right (rebuilds and order)

* A write of `ComponentRow` recomputes the systems it referenced before and after (a move updates both), a write of
  `SystemRow` computes its rollups from the components table as it is. Either order of events gives the same row.
* Erasure and retention of a component recompute its system.
* `Within`: a need written recomputes its space and every space above; a space moved, retired (`WithinWhere`) or removed
  recomputes its old and new parent and theirs.
* A rebuild of either side alone (a new `Version`) ends with the same rows.

## Common mistakes

| Mistake | What happens |
|---|---|
| `[Count]` on a `long`, `[Collect]` on `List<Guid>` or of an enum column | TQRY008 "the rollup type … is not supported" |
| `[Max]` on a non-nullable member, or over a `bool`, `Guid`, list | TQRY008 "is not nullable" / "is not orderable" |
| `[Max]` over an enum `{ High = 3, Low = 1 }` | TQRY008 "do not rise in declaration order" |
| a reference that is a `string`, the key `Id`, or a rollup of `TFrom` | TQRY008 "is no reference column" / "is itself a rollup" |
| `Where` on a `bool?` or a non-bool member | TQRY008 "the filter … is no bool column" |
| `Within` naming a `string`, a list, `Id`, a copy or a rollup; `WithinWhere` without `Within` | TQRY008 "is no parent column" / "is a rollup or a copy" / "needs Within" |
| `[Count<ComponentRow>]` inside `ComponentRow`, on an `Sql = true` row, with `[From]` or a second rollup | TQRY008 |
| `[From<SystemRow>(…, nameof(SystemRow.Components))]` | TQRY007: a copy of a rollup would go stale |
| `new InMemoryReadModelStore<SystemRow>()` for a row with rollups | `InvalidOperationException` |
| hosting only `SystemRow` | the rollup counts nothing until the components are projected, and the list stays 503 |
| `When(Component.Added e)` on `SystemRow` to count | TQRY003 (one aggregate per row) |

## AOT

The generator writes the descriptors (`ProjectionCount<…>`, `ProjectionCollect<…>`, `ProjectionMax<…>`, `ProjectionMin<…>`) with
delegates; no reflection. The Npgsql store computes the values in SQL (a recursive query for `Within`) and writes the `jsonb`
with your `JsonSerializerContext`.
