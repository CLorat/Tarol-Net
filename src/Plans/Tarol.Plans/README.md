# Tarol.Plans

Where something is, for [Tarol](https://github.com/CLorat/Tarol-Net): two values that an event, a command, a state or a view holds as a member.
`PlanSheets` are the drawings of a thing: the floors of a building, the sides of a trailer. `PlaceOnPlan` is a point on one of them, and belongs to
what stands there: a camera, a damage. Native-AOT ready, no registration, no service; the pictures are files with a scope of `Tarol.Files`.

The page's half is `@clorat/tarol-components/plans` (Tarol-Svelte): it shows a sheet, moves and zooms it, and draws pins on it.

## Install

```bash
dotnet add package Tarol.Plans     # brings Tarol.Files and Tarol.Validations
```

## 30 seconds

```csharp
public sealed record PlanDrawn(PlanSheets Plan) : Event;          // of the building
public sealed record Placed(PlaceOnPlan? Place) : Event;          // of the camera

// may this plan replace the stored one? files: those of PlanCheck.NewFiles(plan, Plan) this writer may use
var check = PlanCheck.Check(rules, plan, Plan, files);
if (check.Errors.ToInvalid("plan") is { } invalid)
    return invalid;                                               // 400, each error at its sheet: "plan.0198…"
return check.Plan == Plan ? Result.Success() : Raise(new PlanDrawn(check.Plan));   // check.Plan: with the sizes of the files

// may the camera stand there?
PlaceCheck.Check(place, Place, new PlanOf(buildingId, buildingPlan))               // null, or Place.NotHere, Place.SheetGone, Place.OffSheet
```

## The form

```json
{"sheets":[{"id":"0198…","name":"Ground floor","picture":{"id":"0198…","width":5826,"height":4120,"small":"0198…"}}]}
{"of":"0198…","sheet":"0198…","x":2310,"y":4120}
```

* **A measure of its own.** 10,000 is the width of a sheet's first picture, and the same unit counts down. Another picture of the sheet must have the same
  proportions within 0.5 %, so no place moves by more than that; a drawing with other edges is a new sheet.
* **`of`** is the thing on whose plan the place is, also when its type gives the sheets: forty trailers may share the drawings of their model. `kind` is
  there only where a place may be on the plans of several kinds of things.
* **No version number.** A later version adds optional members whose absence says something. Reading leaves out what this version doesn't know;
  an input with such a member is refused (`Plan.UnknownMember`), because saving it would lose something.

| Piece | What it does |
|---|---|
| `PlanSheets`, `PlanSheet`, `PlanPicture` | always in **normal form**: one plan, one JSON, whatever the application's JSON settings are. `Parse`, `Create`, `ToJson`, `Find`, `Files` (what the event keeps), `==` |
| `PlaceOnPlan` | the place; a record |
| `PlanCheck` | `NewFiles` (what to ask `IScopedFileStore.Usable`), `Check` (a new plan against rules, stored plan and files) |
| `PlaceCheck` | `Check` (a new place), `ToDo` (why a stored one no longer counts); a thing with several plans is given once for each |
| `PlanErrors` | the 17 codes, and `ToInvalid` |
| `PlanChanges` | what happened between two versions: "Ground floor: new drawing" |
| `PlanRules`, `PlanLimits` | the most sheets of a field; 50 sheets, names of 80 characters, pictures of 10 MiB and 25 million pixels, small ones of 1 MiB and 1,600 pixels |

## Rules worth knowing

* **A picture's size comes from its file**, never from the request.
* **Removing a sheet is never refused.** What stands on it has something to do; the same sheet put back brings the places back.
* **What is there may stay**: a stored name, picture, number of sheets or place isn't checked again.
* **Not there and not yours get the same answer**, for a picture and for a place.
* **Ask for the place in its command, and take it off with another one.** An optional member would take something off whenever a request lacks it.
* **A plan is no photo of a person.** Pictures are encrypted with the tenant's key, so erasing one person doesn't erase them.

What isn't here: who may see which plan, a thing's own sheets against those of its type, areas, directions, PDF or SVG drawings, making small pictures.

The user guide is [docs/plans](https://github.com/CLorat/Tarol-Net/blob/main/docs/plans/README.md).
