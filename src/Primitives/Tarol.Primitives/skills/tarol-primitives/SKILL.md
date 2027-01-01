---
name: tarol-primitives
description: >-
  Use when writing event-sourced aggregates with Tarol.Primitives: AggregateRoot<T>, child entities (Entity<TRoot,T>,
  EntitySet, EntityRef), events (Event, Created, CreatedIn<TParent>, Deleted, [EventType]), On handlers, behaviour
  methods that return Result and take now, [Invariant], Rehydrate/StreamEvent, AggregateChanges.Prepare/Committed, the
  AggregateTest given/when/then helper, the stored state (StateSchema, WriteState/ReadState, AggregateState,
  [LoadByReplay], [StateName], [Transient], StoredStateMatchesReplay), lifecycles ([Lifecycle], [To], [Transition<T>],
  <Enum>Lifecycle, CanTransitionTo/RequireTransitionTo, Lifecycle.ForbiddenStep), personal data ([PersonalData],
  Subject = nameof(…)), [Retention(Days)], unique keys ([Unique], UniqueKey<T>, T.UniqueKeys), and fixing TPRM001-TPRM038.
  Do not decompile or web-search, do not hand-write a dispatch switch or a state serializer, do not use the old
  DomainEvent<TRoot,TEntity>/CreateDomainEvent/DomainClock/ToSnapshot/[SnapshotIgnore] API.
---
# Tarol.Primitives

## Rules

1. **Partial classes.** Root: `public partial class Order : AggregateRoot<Order>`. Entity:
   `public partial class Line : Entity<Order, Line>`. The generator writes the rest (TPRM002 if not partial).
2. **Events are records nested in the type they target**, deriving from its unqualified base:
   `public sealed record Renamed(string Name) : Event;` (root or entity), `: Created` (creates this entity),
   `: Deleted` (removes it and everything it owns), `: CreatedIn<Order>` (a child with several owner types). Top level:
   `: Line.Event`. Payload only: business time is a field (`At`), never an id or version.
3. **Behaviour methods decide, `On` handlers apply.** A behaviour checks guards and returns `Result`/`Result<T>`;
   `Raise` returns `Success`, so `return Raise(new X(…));` works. Pass time in: `Close(DateTimeOffset now)`.
   An `On(TEvent e)` handler only assigns the event's data: no `Result`-returning call, no `throw`, no clock, no `Raise`
   (TPRM014). State is assigned **only** in `On` handlers (or private helpers called only from them, or constructors);
   anything else is TPRM013. Caches: `[Transient]`.
4. **Children.** The owner declares `public EntitySet<Line> Lines { get; } = [];` or
   `public EntityRef<Shipping> Shipping { get; } = new();` (get-only; TPRM008). The owner creates:
   `public Line Add(string sku) => Raise(new Line.Added(sku));` (returns the child; a non-owner is CS0311).
   The entity raises its own events and deletes itself: `public Success Remove() => Raise(new Removed());`.
   Ancestors may handle a child's event (`private void On(Line.Added e)` on `Order`): target first, then owners, root last.
5. **Invariants**: `[Invariant] private Result NotNegative() => Price >= 0 ? Result.Success() : Error.Conflict("Line.Negative");`
   on the root or an entity (TPRM009 for another shape). They run in `AggregateChanges.Prepare(aggregate)`, never on replay.
6. **Load and commit**: `Order.Rehydrate(id, history)` (gapless `StreamEvent`s from version 1), then the behaviour, then
   `AggregateChanges.Prepare` → store `UncommittedChanges` → `AggregateChanges.Committed`. Any failure or exception:
   discard the instance; after a throwing `On` it is `IsBroken` and refuses work.
7. **New aggregate**: `var o = new Order(Id<Order>.New()); o.Raise(new Opened(...));` inside a static factory (the
   generated constructor is private).
8. **Stored state.** Every commit also stores the aggregate's current state; a load reads it without replay. Captured:
   **every instance field** of the root and its entities (auto-property backing fields included), as camelCase JSON
   (`Name` → `"name"`, `_tags` → `"tags"`), children nested with their `id`, `id`/`version`/`schema` on the root,
   `null` written, enums by name. Keep state in plain data: no entity, root, collection of them, delegate or `object`
   in a field (TPRM024): hold children in `EntitySet`/`EntityRef`, refer by `Id<T>`. Derived caches: `[Transient]`, and
   never fill one in `On` (TPRM027; `_cache = null;` is fine). Rename a stored member safely with
   `[StateName("oldName")]`. Shape changes and a new event version (`[EventType("…", 2)]`) need nothing: `StateSchema`
   changes, old rows load by replay and are rewritten on the next commit. `[LoadByReplay]` on the root turns the state off. Member types other than primitives,
   `Id<T>`, enums, `T?`/`Option<T>` of them go through the JSON options: list them in your `JsonSerializerContext`
   (with value objects of the same assembly: metadata-only and `ValueObjectJson.Options(context)`, see AOT).
9. **Lifecycles.** `[Lifecycle]` on a state enum, `[To(...)]` on each state with outgoing edges (initial = member 0
   or `[Lifecycle(Initial = nameof(X))]`); `[Entry]` on a member lets a creation also start there (proposed or raised).
   Generated `<Enum>Lifecycle` (nested `Auction.Status` → `AuctionStatusLifecycle`):
   `Initial`, `Entries`, `IsEntry`, `Diagram`, `IsEdge`, `IsTerminal`, `Edges`, and `state.CanTransitionTo(to)` / `state.RequireTransitionTo(to)`
   (`Error.Conflict("<Enum>.NotAllowed", "<From> -> <To>")`) to guard behaviours; `On` just assigns. A step no `[To]`
   allows, or a new root/entity in no entry state (`(new) -> X`), is caught live and `Prepare` returns
   `Error.Internal("Lifecycle.ForbiddenStep", …)` before the invariants. Replay and `ReadState` never check. Optional
   `[Transition<T>(from, to)]` on an event labels the edge. A switch naming every state needs no `_` arm (TPRMSPR01).
   Stored by name: a state name is forever; a new member changes `StateSchema`.

## Example

```csharp
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

public partial class Order : AggregateRoot<Order>
{
    public EntitySet<Line> Lines { get; } = [];
    public bool IsOpen { get; private set; }
    public bool Submitted { get; private set; }

    public static Order Start() { var o = new Order(Id<Order>.New()); o.Raise(new Started()); return o; }
    public Result<Line> Add(string sku, int quantity)
        => Submitted ? Error.Conflict("Order.Submitted") : Raise(new Line.Added(sku, quantity));
    public Result Submit(DateTimeOffset now) => Lines.Count == 0 ? Error.Conflict("Order.Empty") : Raise(new SubmittedAt(now));

    public sealed record Started : Event;
    public sealed record SubmittedAt(DateTimeOffset At) : Event;
    private void On(Started e) => IsOpen = true;
    private void On(SubmittedAt e) => Submitted = true;
}

public partial class Line : Entity<Order, Line>
{
    public string Sku { get; private set; } = "";
    public int Quantity { get; private set; }
    public Success Remove() => Raise(new Removed());

    public sealed record Added(string Sku, int Quantity) : Created;
    public sealed record Removed : Deleted;
    private void On(Added e) => (Sku, Quantity) = (e.Sku, e.Quantity);
    [Invariant] private Result Positive() => Quantity > 0 ? Result.Success() : Error.Conflict("Line.Quantity");
}

// test
var outcome = AggregateTest.Given(Order.Start()).When(o => o.Submit(DateTimeOffset.UnixEpoch));
// outcome.Result == Result.Failure(Error.Conflict("Order.Empty")); outcome.Events is empty

// stored state: write, read back without replay, and prove state == replay
var order = Order.Start();
order.Add("SKU", 2);
byte[] json = AggregateState.Write(order, options);                     // {"id":…,"version":2,"schema":…,"isOpen":true,…,"lines":[…]}
Order loaded = AggregateState.Read(order.Id, json, options).GetValueOrThrow();   // None: another schema → replay
AggregateTest.StoredStateMatchesReplay(order, options);                 // throws with both JSON strings if they differ

// lifecycle
[Lifecycle]
public enum JobState { [To(Done)] Open, Done }

public partial class Job : AggregateRoot<Job>
{
    public JobState State { get; private set; }
    public string Title { get; private set; } = "";
    public static Job Start(string title) { var j = new Job(Id<Job>.New()); j.Raise(new Opened(title)); return j; }
    public Result Finish() => State.RequireTransitionTo(JobState.Done).Bind(() => Raise(new Finished()));
    public Success Reopen() => Raise(new Reopened());   // no guard: Prepare -> "Job.State: Done -> Open by Reopened"

    public sealed record Opened(string Title) : Event;
    [Transition<JobState>(JobState.Open, JobState.Done)] public sealed record Finished : Event;
    public sealed record Reopened : Event;
    private void On(Opened e) => Title = e.Title;
    private void On(Finished e) => State = JobState.Done;
    private void On(Reopened e) => State = JobState.Open;
}
```

## Personal data and retention (step 16)

* `[PersonalData]` on a member of an event (`[property: PersonalData]` on a positional record), of the stored state of a
  root or entity, or of a projection row: the store seals its whole JSON value with the subject's key, and once the
  subject is erased it reads as `null`. The member must be nullable (TPRM030).
* The subject is the stream id. `Subject = "…"` names a non-nullable `Guid` or `Id<T>` member of the same type
  (TPRM031). In a positional record write `nameof(Placed.Customer)`: a bare `nameof(Customer)` compiles only when a type
  of that name happens to be in scope.
* Mark the event **and** the state member: an unmarked state member stores the value in plain JSON.
* `[Retention(Days = 3650)]` on the root: `tarol.retention` deletes the whole stream that many days after its last event
  (TPRM033 for a non-root or `Days < 1`).
* The generator puts the marks on `T.EventTypes` (`EventCatalogEntry.Personal`, `EventCatalog.State`,
  `RetentionDays`); marking a member does not change `StateSchema`.

```csharp
[Retention(Days = 3650)]
public partial class Customer : AggregateRoot<Customer>
{
    [PersonalData] public string? Email { get; private set; }
    public string Country { get; private set; } = "";
    public sealed record Registered([property: PersonalData] string? Email, string Country) : Event;
    private void On(Registered e) { Email = e.Email; Country = e.Country; }
}
public partial class Order : AggregateRoot<Order>
{
    public Guid Customer { get; private set; }
    [PersonalData(Subject = nameof(Customer))] public string? ShipTo { get; private set; }
    public sealed record Placed(Guid Customer, [property: PersonalData(Subject = nameof(Placed.Customer))] string? ShipTo) : Event;
    private void On(Placed e) { Customer = e.Customer; ShipTo = e.ShipTo; }
}
```

## Unique keys

* `[Unique(nameof(Name))]` on the root: the key is unique across the root's streams in a tenant. The store claims it **in
  the commit** (no projection, no lag); a second stream with the key fails `Append` with `Error.Conflict(Error)` (409).
* Several members form one key: `[Unique(nameof(System), nameof(Name))]` (a name within its system). An empty or `null`
  member claims nothing. A new value moves the claim; the old key is free after that commit.
* `Error = "Component.NameTaken"` names the conflict (default `<Root>.<Members>Taken`); `Name` names the key for `Find`
  (default the members joined with `+`); `Comparison = UniqueComparison.OrdinalIgnoreCase`; `ReleasedIn =
  [nameof(ComponentState.Decommissioned)]` frees the key in states of a `[Lifecycle]` member.
* Decide nothing about uniqueness in the behaviour: the commit decides. Never read a projection to check a name.
* The generator writes `T.UniqueKeys` (`UniqueKey<T>`: `Name`, `Error`, `KeyOf`); invalid declarations are TPRM037.

```csharp
[Unique(nameof(Code), Error = "Component.CodeTaken", Comparison = UniqueComparison.OrdinalIgnoreCase)]
[Unique(nameof(System), nameof(Name), Error = "Component.NameTakenInSystem", ReleasedIn = [nameof(ComponentState.Decommissioned)])]
public partial class Component : AggregateRoot<Component> { … }
```

**JSON contexts:** events are often named alike (`Child.Registered`, `Guardian.Registered`, an entity's `Added`). List them
in your `JsonSerializerContext` with a unique name each, or System.Text.Json's generator fails with SYSLIB1031:
`[JsonSerializable(typeof(Guardian.Registered), TypeInfoPropertyName = "GuardianRegistered")]`.

## Common mistakes

| Mistake | Result |
|---|---|
| `public void Rename(string n) => Name = n;` | TPRM013: raise an event, assign in `On` |
| `private void On(Placed e) { if (e.Amount <= 0) throw …; }` or `Money.Create(…)` inside `On` | TPRM014: guards belong in the behaviour; replay must accept history |
| event without `On` on its target | TPRM004 (creation/deletion events are exempt) |
| `On(Line.Added)` on a type that does not own `Line` | TPRM005 |
| entity with no `EntitySet`/`EntityRef` owner | TPRM006; two owner types with `: Created` → TPRM007, use `CreatedIn<T>` |
| `EntitySet<T> Lines { get; set; }` | TPRM008 |
| `[Invariant] bool …` | TPRM009 |
| two events with one `[EventType]` alias | TPRM010 |
| two aggregates named alike in one project (`A.Order`, `B.Order`) | TPRM028: one stream type; pin `[StreamType("b_order")]` |
| calling `Dispatch`, `CheckInvariants`, `__map0` | TPRM015 |
| `DateTime.UtcNow` in the domain | TKRN001 (Tarol.Kernel): take `now` as a parameter |
| replaying out of order / another stream / unknown entity | `InvalidOperationException` from `Rehydrate` |
| `private Line? _current;`, `List<Line>`, `Func<…>` or `object` field on an aggregate | TPRM024: keep `Id<Line>`, use `EntitySet`/`EntityRef`, `[Transient]`, or `[LoadByReplay]` |
| `_name` field and `Name` property, or a member named `id`/`version`/`schema` | TPRM025: pin one with `[StateName("…")]` |
| `[StateName]` on a computed/`[Transient]`/static member, `[LoadByReplay]` on an entity | TPRM026 |
| `[Transient]` member assigned from the event in `On` | TPRM027: drop `[Transient]` (it is state) or only reset it |
| `[To(3)]`; unreachable state; `[To(A)] A` | TPRM016; TPRM017, TPRM018 (Warnings) |
| `[Lifecycle, Flags]`, aliased members, bad `Initial`, private nested enum | TPRM019 |
| `[To]` or `[Entry]` without `[Lifecycle]`; `[Transition]` that is no `[To]` edge | TPRM020; TPRM021 |
| state no `On` assigns; `On` not assigning its `[Transition]`'s `To` | TPRM022; TPRM023 (Warnings) |
| calling/overriding `ApplyLive`, `ApplyRaised`, `ForbiddenStep` | TPRM015 |
| a member type missing from the JSON context | `NotSupportedException` from `WriteState`/`ReadState` naming the member |
| `[PersonalData] string Email` (not nullable) | TPRM030 |
| `Subject` naming a `string`, a `Guid?`, a missing member or itself | TPRM031 |
| `[PersonalData]` inside a value object, on a `[Transient]`/static/computed member, in a `[LoadByReplay]` state | TPRM032: mark the member that holds the value |
| `[Retention]` on an entity or with `Days = 0` | TPRM033 |
| an event, a JSON state member or an endpoint input missing from the `JsonSerializerContext` | TPRM035 (code fix adds it); an entry reached anyway: TPRM036 |
| a context with value objects of its assembly in the default `GenerationMode` | TVAL011 (code fix): an `Option<T>` of a value object is stored as `{"value":…}` and does not load |
| a computed public property (`=> …`) on an event or projection row with `[PersonalData]` members | TPRM034: it would be stored unsealed; a method or `[JsonIgnore]` |
| `[Unique]` naming a missing, static, `Option<T>`, `[PersonalData]` or container member; an unknown or ambiguous `ReleasedIn` state; a repeated `Name`; on an entity | TPRM037 (nothing generated for it); a personal key is `StoreLookups.DefinePersonal` |
| `[AuditItem]` on a `[PersonalData]` or `[NotAudited]` member, or on two members of an event | TPRM038 (skill `tarol-audit`) |
| checking "name taken" against a projection or `Find` in the behaviour | a race: declare `[Unique]` and let the commit refuse |
| the order's own id as the subject of the customer's address | erasing the customer misses it: `Subject = nameof(Placed.Customer)` |

## AOT

No reflection: dispatch is a generated `switch`, private constructors, container mutators and stored fields are reached
through `[UnsafeAccessor]`, and the state JSON is generated `Utf8JsonWriter`/`Utf8JsonReader` code. Events and the
state's member types (`List<string>`, records, value objects…) go in your own `JsonSerializerContext`. With value
objects of the context's own assembly, make it metadata-only
(`[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]`, TVAL011; the default mode's fast
path writes `{"value":…}`) and use `ValueObjectJson.Options(context)` from Tarol.Validations.
