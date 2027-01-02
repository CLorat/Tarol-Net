# Plans

`Tarol.Plans` says where something is: `PlanSheets`, the drawings of a thing, and `PlaceOnPlan`, a point on one of them (step note
[migration/plans.md](../migration/plans.md)). The page's half is `@clorat/tarol-components/plans` in Tarol-Svelte.

## Who has what

| | Belongs to | Example |
|---|---|---|
| `PlanSheets` | the thing that is drawn, or its type | the floors of a building; the sides of a trailer's model |
| `PlaceOnPlan` | **the record that says something is there** | the camera, the damage; "part 7 in assembly 3", where one part stands in several assemblies |

A plan never lists what stands on it. Who shows a building's plan asks for the cameras of the building that have a place, with the rights and filters any list
has, and draws those with `of` = this building.

## The measure

10,000 is the width of a sheet's **first** picture, and the same unit counts down, in whole numbers: on a picture of 5826 × 4120 pixels the last corner is
10000 × 7072. So a place means the same on a phone and on a print, and when the same drawing comes in more pixels. `PlanPicture.Depth` is how far down
a picture goes.

Another picture of a sheet has the same proportions (within 0.5 %). One with other edges would move every place without anybody noticing, so the
check refuses it with `Plan.Proportions`. The writer adds it as a new sheet. Within the 0.5 % nothing moves further than that, but the lower edge does: with a picture of
5826 × 4100 pixels the last step is 7038, and a place at 7072 has something to do (`Place.OffSheet`).

## Saving a plan

1. **Upload** each picture before the save, with a [scope](../files/README.md#the-pictures-of-a-text-step-fi-g) of this plan, `PlanLimits.Picture` or `PlanLimits.Small` as
   rules. The page makes the small one, a new one for each drawing: the server has no image library.
2. **The command** has `PlanSheets Plan`. `IValidatable` refuses only a member of a later version.
3. **Look up** the files the stored plan doesn't have: `PlanCheck.NewFiles(plan, stored)`, then `IScopedFileStore.Usable(context, scope, ids, ct)`. In a command that is
   an `IReads<T, TReader, TData>`.
4. **In the aggregate**: `PlanCheck.Check(rules, plan, stored, files)`. `Errors.ToInvalid("plan")` is a refusal with each error at its sheet, or `null`. Raise the
   event with `check.Plan`: its sizes are those of the files. A width and height in the request are ignored.
5. **Keep the files**: `services.KeepFiles<Building, Building.PlanDrawn>((id, e) => [new KeptFiles($"building/{id}/plan", e.Plan.Files)])`. Without a registration the
   host doesn't start; an event that isn't named loses its pictures after 7 days.

What is stored may stay: a name, a picture and a number of sheets that are there aren't checked again. **Removing a sheet is never refused**, also when
something stands on it. Its files stay, because the event that brought them still names them, so the history can show the old drawing and somebody can put the
sheet back. Keep its id then: the places come back with it.

`tests/Plans/Tarol.Plans.Changes.Tests` is such an application: a trailer's model with drawings, trailers, damages with a place, uploads and a route that reads.

## Saving a place

`PlaceCheck.Check(place, stored, plans)` takes the things this record may be on, each with the plan that counts there:

```csharp
PlaceCheck.Check(place, Place, new PlanOf(room.Id.Value, room.Plan), new PlanOf(building.Id.Value, building.Plan)).ToInvalid("place")
```

* **Load them from the stored record** (the camera's room, that room's building), not from what the request says. Otherwise a caller who names another building gets
  a camera there.
* **Leave out a plan this writer may not read.** It answers `Place.NotHere`, like one that isn't there.
* `null` takes something off the plan and is always allowed. Give that a command of its own, without a place, and the one that puts something down a `PlaceOnPlan` that must be
  there: an optional member that a request leaves out or misspells is `null` too.
* `kind` is there only when the things are of several kinds, e.g. a finding on a trailer or in a room. Give `PlanOf` the same word.

A stored place counts when the record still stands in the thing, its plan has the sheet and the point is on the picture. Otherwise it isn't drawn, and
`PlaceCheck.ToDo(place, plans)` says why: something to do, never a refusal. Somebody removed the sheet, or the camera moved to another room.
A thing that has several plans (the rooms of a building, and its network) is passed once for each: its place counts if one of them has it, in `Check` and in `ToDo`.

In `ToDo` pass **all** things with their plans, whoever asks. `ToDo` can't tell a plan that was left out because this reader may not read it from a camera that moved: both are
`Place.NotHere`. Show its answer only to who may read the plan. Anybody else sees the thing's name, without a sheet, a point or something to do.

## Sheets of a type

Forty trailers of one model share its drawings. A place names **the trailer** (`of`), and the server passes the trailer's id with the model's sheets:
`new PlanOf(trailer.Id.Value, model.Drawings)`. So the same sheet on two trailers is two places.

Read a picture at the view that shows the plan: load the trailer with the caller's rights, then open the file in the scope of the plan you found, the
model's. Who may read the trailer but not its model still sees the drawing.

## The history

`PlanChanges.Between(before, after)` gives one line for each thing that happened: `added`, `removed`, `renamed`, `drawing` (another picture), `small` (only the small one),
`order`. It is a view's member as it is. Show an old drawing alone, without today's entries: their places belong to today's sheet.

## Errors

| Code | Detail | |
|---|---|---|
| `Plan.TooManySheets` | `51/50` | the field's most, or 50 |
| `Plan.SheetTwice` | | two sheets with one id |
| `Plan.NameEmpty`, `Plan.NameTooLong`, `Plan.NameTwice` | `81/80` for the second | a name is there, at most 80 long, once in a plan whatever its capitals |
| `Plan.Character` | `U+200B` | a sign nobody can see, as in a formatted text: alone it is no name, and behind one it would make another name that looks the same |
| `Plan.PictureUnknown` | the file's id | not there, or not this writer's: the same answer |
| `Plan.NoPicture` | `application/pdf` | no JPEG, PNG or WebP, or a broken one |
| `Plan.PictureTooLarge`, `Plan.SmallTooLarge` | `bytes 1100000/1048576`, `pixels …/…`, `side 1700/1600` | |
| `Plan.SmallOther` | `1600x900/5826x4120` | the small picture shows something else: it has other proportions, or belongs to another drawing of the stored plan |
| `Plan.Proportions` | `5826x3000/5826x4120` | the new picture's size, then the old one's |
| `Plan.UnknownMember`, `Place.UnknownMember` | `sheets.picture.lies` | sent by a later page |
| `Place.NotHere` | `kind`, when only that is wrong | not there, without a plan, or not for this writer |
| `Place.SheetGone`, `Place.OffSheet` | `10000x7072` for the second | |

## Two versions at once

Neither type has a version number. A later version adds members that may be missing, and a missing one says something.

* **An older program reads a newer event** without the members it doesn't know. When somebody saves the plan with it, they are gone from the new event. So after going back to an
  older program, don't edit plans that use something new.
* **A newer program reads an older event**: nothing to do.
* **A newer page with an older server** gets a 400 that names the member, so nobody believes something was saved that wasn't.

## Limits and personal data

50 sheets; pictures of 10 MiB and 25 million pixels; small ones of 1 MiB and 1,600 pixels on the longer side. No SVG (it can hold scripts) and no PDF: the page
makes a picture of it, or asks for one.

**A sheet must not be a picture of a person.** Pictures are encrypted with the tenant's key and stay when a person's data is erased. A place may be personal data (where somebody
was hurt): mark the event's member like any other.
