# Tarol.Primitives

Event-sourced aggregates with child entities, and short user code. Behaviour methods check their guards and raise
pure-payload events; `On` handlers apply them, live and on replay, through one generated dispatch. Child entities route,
cascade and cannot be changed without an event; invariants run when the events are handed to the store; analyzers keep
decisions out of `On` handlers. The current state is written as queryable JSON with every commit and read back without
replay. Native-AOT ready, no reflection.

## Install

```bash
dotnet add package Tarol.Primitives
```

It brings `Tarol.Kernel`, `Tarol.Results`, `Tarol.Options` and `Tarol.StronglyTypedId` (and their analyzers).

## 30 seconds

```csharp
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

public partial class Gallery : AggregateRoot<Gallery>
{
    public EntitySet<Room> Rooms { get; } = [];
    public string Name { get; private set; } = "";

    public static Gallery Open(string name) { var g = new Gallery(Id<Gallery>.New()); g.Raise(new Opened(name)); return g; }
    public Room AddRoom(string title) => Raise(new Room.Added(title));          // creates the child, returns it

    public sealed record Opened(string Name) : Event;
    private void On(Opened e) => Name = e.Name;
}

public partial class Room : Entity<Gallery, Room>
{
    public string Title { get; private set; } = "";
    public bool IsOpen { get; private set; } = true;

    public Result Close(DateTimeOffset now) => !IsOpen ? Error.Conflict("Room.Closed") : Raise(new Closed(now));   // guard, then raise
    public sealed record Added(string Title) : Created;
    public sealed record Closed(DateTimeOffset At) : Event;

    private void On(Added e) => Title = e.Title;
    private void On(Closed e) => IsOpen = false;
}

// load, decide, hand off
var gallery = Gallery.Rehydrate(id, history);                 // replay: no guard or invariant runs
var result = gallery.Rooms[0].Close(now);
if (result.IsSuccess && AggregateChanges.Prepare(gallery) is { IsSuccess: true })   // invariants
    store.Append(gallery.Id, gallery.UncommittedChanges);      // StreamEvent: version, entity id, parent id, payload

// stored state: written with every commit, read without replay
byte[] state = AggregateState.Write(gallery, options);     // {"id":…,"version":3,"schema":…,"name":"Tate","rooms":[{"id":…,"title":"Turner",…}]}
var loaded = AggregateState.Read(gallery.Id, state, options);   // Option<Gallery>: None when the shape changed → replay
```

## What you get

* **Events** derive from the base of the type they target, written unqualified inside it: `Event`, `Created`,
  `CreatedIn<TParent>` (a child with two owner types), `Deleted`. They are plain records: value equality, no envelope,
  any JSON context (also in the same assembly) can serialize them. `[EventType("alias", version)]` pins the stored name.
* **Generated** in your partial classes: `Rehydrate(id, history)`, `EventTypeOf(event)`, `StreamType` (the stored
  name of the aggregate's streams: `[StreamType("…")]` or the snake-cased name, unique per compilation, TPRM028),
  `EventTypes` (alias, version and type of every event, for an event codec), the dispatch (target, then
  owners bottom-up, then the root), the identity maps (`IRegistry<T>.TryFind`), cascade on delete, the invariant check.
* **Strict replay**: a gap, a foreign event, an unknown or duplicate entity or an unknown event type throws.
* **Failure means discard**: a failed behaviour, a broken invariant or an exception; after an `On` handler threw the
  instance is broken and refuses further work.
* **Stored state**: every instance field of the root and its entities, as camelCase JSON with children nested by id
  and `id`/`version`/`schema` on the root (`Gallery.WriteState`/`ReadState`, or `AggregateState.Write`/`Read`).
  Generated writer/reader code, no reflection, nothing runs on read (no handler, invariant or rule). `StateSchema` is a
  stable hash of the shape and of the events' versions (an aggregate with all events in version 1: of the shape alone): an
  old row reads as `None`, the store replays and rewrites it on the next commit.
  `[StateName("x")]` pins a name, `[Transient]` leaves a cache out, `[LoadByReplay]` turns the state off.
* **Lifecycles**: `[Lifecycle] public enum AuctionStatus { [To(Closed)] Open, [To(Settled)] Closed, Settled }` declares
  the graph once. Generated `AuctionStatusLifecycle`: `Initial`, a Mermaid `Diagram` (edges labelled by
  `[Transition<AuctionStatus>(from, to)]` on events), `IsEdge`, `IsTerminal`, `Edges`, and the guards
  `status.CanTransitionTo(to)` and `status.RequireTransitionTo(to)` (`Error.Conflict("AuctionStatus.NotAllowed", "Closed -> Closed")`).
  `[Entry]` on a member lets a new root or entity also start there (`IsEntry`, `Entries`).
  A step no `[To]` allows (a forgotten guard), or a new root or entity that is not in an entry state, is caught on
  the live path and returned by `AggregateChanges.Prepare` before the invariants:
  `Error.Internal("Lifecycle.ForbiddenStep", "Auction.Status: Settled -> Open by Reopened")`. 0 bytes on the valid path;
  replay and state loads never check, so old history loads. A `switch` naming every state needs no `_` arm.
* **Tests** without a host: `AggregateTest.Given(Gallery.Open("Tate")).And(…).When(g => g.Tag("x"))` → `Result`, `Events`;
  `AggregateTest.StoredStateMatchesReplay(gallery, options)` proves state == replay for your own aggregates.
* **Diagnostics** `TPRM001`–`TPRM027` (errors, except the warnings TPRM017, TPRM018, TPRM022, TPRM023): missing
  handlers, unowned or ambiguous children, assignable containers, invariant shape, duplicate aliases, state assigned
  outside `On`, rules/throws/clocks/raises inside `On`, generated plumbing used directly; lifecycle targets that are not
  states, unreachable states, redundant edges, enums that cannot be lifecycles, `[To]` without `[Lifecycle]`, a
  `[Transition]` that is no edge, states no `On` assigns, an `On` that does not perform its `[Transition]`; fields the
  state cannot hold, state names used twice, state attributes without effect, `[Transient]` members filled in `On`.
* **JSON contexts** (Native AOT has no reflection fallback): TPRM035 (warning) names a type Tarol serializes that no
  `JsonSerializerContext` of the assembly generates: an event or a JSON state member of an aggregate registered with
  `codec.Add<T>()`, an `[Endpoint]` input with a body, a view, the row of a list or row query, a webhook payload. TPRM036
  (info) names an entry the context generates anyway, through another entry's members. The code fixes add and remove the
  entries (fix all in one edit per context); list only what Tarol reads and the generator cannot reach.
  Suppressor `TPRMSPR01`: CS8524 on a complete `switch` over a `[Lifecycle]` enum.

## Unique keys

`[Unique(nameof(Name))]` on a root declares a key unique across its streams in a tenant: a system's name, a component's
name within its system (`[Unique(nameof(System), nameof(Name))]`), a customer number. The generator writes
`T.UniqueKeys` (`UniqueKey<T>`, no reflection) and the store claims each key **in the commit**: a second stream with the key
fails its commit with the declared `Error` (`Error.Conflict`, 409; default `<Root>.<Members>Taken`). `ReleasedIn` names
states of a `[Lifecycle]` member that free the key, `Comparison = UniqueComparison.OrdinalIgnoreCase` compares ignoring
case. TPRM037 reports a declaration it cannot generate (an unknown, `Option<T>`, container or `[PersonalData]` member, an
unknown release state, a repeated name, a use on an entity).

```csharp
[Unique(nameof(System), nameof(Name), Error = "Component.NameTakenInSystem", ReleasedIn = [nameof(ComponentState.Decommissioned)])]
public partial class Component : AggregateRoot<Component> { … }
```

## Personal data and retention (step 16)

`[PersonalData]` marks a member of an event, of an aggregate's or entity's stored state, or of a projection row. Its
value leaves the process sealed with its subject's key and reads as `null` once the subject is erased; the subject is
the stream id, or `Subject = nameof(Placed.Customer)`. `[Retention(Days = n)]` on a root deletes its streams n days
after their last event. The generator emits the marks on `T.EventTypes` (no reflection); TPRM030–TPRM033 check them.
See `docs/architecture/data-protection.md` in the repository.

## Links

* Skill for coding agents: `skills/tarol-primitives/SKILL.md` (in the package).
* Concept and decisions: `docs/architecture/domain-core.md`, `docs/architecture/state-transitions.md`,
  `docs/migration/primitives.md`, `docs/migration/state-transitions.md` in the repository.

Licence: AGPL-3.0-only, see `LICENSE`; a commercial licence is available from the owner (`NOTICE`).
