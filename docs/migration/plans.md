# Plans: step PL-A (`Tarol.Plans`) and the mark for rich types

A new family, not a migration: `CLorat/Tarol` has no plans. An application that shows where its things are (cameras on a floor plan, damages on a trailer, entries
on a master plan) needs the same three things each time: the sheets of a thing, a point on one, and the rule by which a point still counts. This is the server's
half. The page's half is `@clorat/tarol-components/plans` in Tarol-Svelte, which draws a sheet with its pins already. Labels as in the
[conventions](../architecture/conventions.md).

## 1. Scope

* `PlanSheets` and `PlaceOnPlan`: members of an event, a command, a state or a view, one JSON whatever the application's settings are.
* `PlanCheck`: a new plan against the rules of its field, the stored plan **and the files**. `PlaceCheck`: whether a place counts. `PlanChanges`: what happened.
* `Tarol.Kernel`: `[ClientType]`, the mark of a type the client has in an npm package. The OpenAPI generator's fixed list of `Tarol.RichText`'s types is gone (§5).

## 2. Design decisions

| Decision | Why |
|---|---|
| The place belongs to the record that says something is there, never to the plan | a plan isn't saved because a camera moves; rights and filters of the cameras hold on the plan too; one part may stand in several assemblies |
| 10,000 is the width of a sheet's **first** picture, the same unit counts down, whole numbers | a place stays where it is when the drawing comes in more pixels; an area or a direction added later has one unit in both directions |
| `of` is always there | the sheets may be those of a type: forty trailers share them, and only the trailer is nearer than the sheet |
| `kind` only where the things are of several kinds | with one kind it says nothing, and two forms of one input are one too many. The check refuses it where it isn't expected |
| A picture's size comes from `StoredFile` | a width from a page may be anything, and every place on the sheet hangs on it. `PlanCheck.Check` gives back the plan to store; the one that was sent isn't it |
| Another picture needs the same proportions: within 0.5 % | every place would move unnoticed. No allowance for whole pixels: a tiny picture is within a pixel of any shape. The comparison is with the picture before, so many small steps could add up; the page's question "is this the same drawing?" stays the answer to that |
| A place beyond the new lower edge is something to do, also within the 0.5 % | the point isn't on the picture any more, and the page doesn't draw it either. Counting it all the same would leave a place that is "on the plan" and nowhere to be seen |
| A small picture belongs to one picture | a page that forgets to make a new one would show the old drawing in the list and the new one when zoomed |
| Removing a sheet is never refused, and a place that no longer counts is something to do | the writer of a plan can't clear a stranger's entries first, and may not even be allowed to see them |
| No version number; unknown members are left out when read and refused when sent | the types grow by optional members whose absence says something. Keeping them, as a text does, would mean that a server saves what it can't check |
| The reader remembers the first unknown member, and `IValidatable` and the checks refuse it | reading can't know whether the JSON comes from a store or a request. What it remembers isn't part of the value: not written, not compared, and not in a copy made with `with`, so an older server can move a place that a later version stored |
| A name has the characters a formatted text may have (`TextLetters`, one file in both packages) | a name of a joiner alone is no name, and "Roof" with one behind it would be another "Roof" |
| One answer for a picture or a thing that isn't there and one that isn't this writer's | else the check would be a way to ask |
| `PlanSheets.Files` | what an event keeps is the one thing nobody notices when it is forgotten: after seven days the drawings are gone |
| The converters stand on `PlanSheets` and `PlaceOnPlan` and write raw JSON | an application's naming, null handling or number handling can't change a stored plan |
| A sheet and a picture are records with `init` members, a place has a constructor | both can get a member later without breaking code that builds one: a place's later members are `init` too |
| A reference to `Tarol.Files` | unlike a text, the check needs a file's size and type |
| Not part of the meta-package `Tarol` | like `Tarol.Files` and `Tarol.RichText` |

The samples in `tests/Plans/Tarol.Plans.Tests/corpus` (`form.json`, `place.json`) say what both halves mean: the JSON and its refusals, and when a place counts. The page can run
the same files.

## 3. API (all in `PublicAPI.Unshipped.txt`)

| Type | Role |
|---|---|
| `PlanSheets` | `Empty`, `Sheets`, `Files`, `Find`, `Create`, `Parse`, `TryParse`, `ToJson`, `Validate`, `==` |
| `PlanSheet` (`Id`, `Name`, `Picture`), `PlanPicture` (`Id`, `Width`, `Height`, `Small`, `Depth`) | one sheet |
| `PlaceOnPlan(Of, Sheet, X, Y, Kind)` | the place; `Parse`, `ToJson`, `Validate` |
| `PlanRules` (`Max`), `PlanLimits` | what a field allows; 50 sheets, names of 80, `Picture` and `Small` as rules of the uploads, `Unit` |
| `PlanCheck` (`NewFiles`, `Check`), `CheckedPlan(Plan, Errors)` | the check of a plan |
| `PlaceCheck` (`Check`, `ToDo`), `PlanOf(Of, Plan, Kind)` | the check of a place |
| `PlanError`, `PlanErrors` (17 codes, `ToInvalid`) | refusals |
| `PlanChanges.Between`, `PlanChange`, `PlanChangeKind` | the history |
| `PlanSheetsJsonConverter`, `PlaceOnPlanJsonConverter` | public because source-generated contexts of applications create them |
| `Tarol.Kernel`: `ClientTypeAttribute(name, package)` | §5 |

## 4. Behaviour

* **Normal form**: members in a fixed order, names trimmed, `small` and a size left out when there is none, half a size is none. What a page sends before anybody measured
  has no width.
* **No plan at all** is a `JsonException`, a 400 at the member over HTTP: no `sheets`, a sheet without an id, a name or a picture, an empty id, a member of another type
  or twice, half a character. `1.0` is 1.
* **Errors stand at their sheet**: `plan.0198…`. Too many sheets and an unknown member stand alone; at most 20.
* **What is stored may stay**: a name, a picture with its small one, a number of sheets, a place. A plan saved again without sizes is equal to the stored one, so it writes no event.
* **Names** are compared whatever their capitals are. Of two equal ones the new one is told, wherever it stands; two sheets may swap their names.
* **Small pictures** are at most 1,600 pixels long and show what the picture shows: the same proportions, or within a pixel of the shorter side when the longer one has at least 200
  (20,000 × 1,006 made small is 1600 × 80, 0.6 % away). One that belongs to another picture of the stored plan is refused, also when its proportions fit.
* `PlaceCheck` says the most it may: the sheet is gone, or the point is beside it, only for a thing that was passed to it. `Check` gets the plans the writer may read, `ToDo` all of them:
  who may read a place but not its plan isn't told what `ToDo` says, and the application decides that, because a missing plan and a camera that moved look the same.
* **A command's member**: `PlaceOnPlan Place` and another command that takes it off. With `PlaceOnPlan? Place` a request without the member takes it off, as for every nullable member
  ([rest.md](rest.md) §34). So should a Tarol-Language type generate it.
* `PlanSheets.ToString()` gives the number of sheets: a logged command doesn't say what they are called.

## 5. Changes outside the new package: the mark

Until now `Tarol.Changes.AspNetCore.Generators` had a list of the three types of `Tarol.RichText`, and `tarol-codegen` has the same list with the name of the npm package. A third
type would have changed both.

* **`[ClientType("Part", "@clorat/tarol-richtext")]`** (`Tarol.Kernel`) on a class or a record that a converter of its own writes: the type's name in the npm package, and the
  package, or one of its entry points.
* **The generator** takes the marked types of the application and of its references. It runs on every edit, so it looks only through assemblies whose metadata
  names the attribute. Generic types, and those nothing public can hold (internal in another assembly, private, `file`), are left out.
* **The generated code compares names** (the assembly's and `Type.FullName`) and has no `typeof`. Every marked type of every reference is in it, so a library that makes one of them
  obsolete or experimental, or two libraries with one name, would else break the build of an application that uses none of them.
* **The binder** takes what such a type's converter says. It looked for the record's C# members in the JSON, by the application's naming, and answered `Required`: with names as in
  C# no place could be saved, and a marked record with other names in its JSON never. Now a record with a `[JsonConverter]` or `[ClientType]`, or a property with a converter, ends
  the search. **A change for applications with such a record of their own**: a missing member is no longer `Required` at its path but what the converter makes of it, `Json` at the
  input's member when it throws. A converter that only stands in the application's options can't be seen by the generator; `[ClientType]` says it.
* **JSON names belong to an application.** The generated code kept them in static fields, filled by the first application of the process; GitHub's run showed it, where another test came
  first. They are kept for each `ChangeEndpoints` now, in a `ConditionalWeakTable`: one lookup a request, and nothing stays when an application is gone.
  **[verified]** `JsonNameTests` (a command, an operation, a list's filter and its counts; it fails with either of the old fields).
* **The document**: a marked type's schema is

  ```json
  {"type":"object","x-tarol-type":"TextPart","x-tarol-import":{"name":"Part","from":"@clorat/tarol-richtext"}}
  ```

  `x-tarol-type` is the name of the .NET type, as before; `x-tarol-import` is new.
* **Who sees a difference**: in an application without a marked type nobody: the mark changed no snapshot, and not the code generated for the application of
  `Tarol.Changes.AspNetCore.Files.Tests` **[verified]**. The one change to everybody's generated code is where the JSON names are kept (above). One with `Tarol.RichText` gets `x-tarol-import` at three schemas and nothing else **[verified]**;
  today's `tarol-codegen` writes the same TypeScript from both documents **[verified]**. From an application with plans it writes `type PlanSheets = object`, until it reads the mark **[verified]**.
* `Tarol.RichText` references `Tarol.Kernel`, which came with `Tarol.Validations` before.

**What `tarol-codegen` must read** (Tarol-Svelte's step): for a schema in `components.schemas` with `x-tarol-import`, `import type { <name> as <schema> } from '<from>'`, one import for each
`from`, exported again, and no type of its own; `name` must be an identifier and `from` a module specifier, because both go into source. Its table of names stays only for a
document without `x-tarol-import`, from an older server. **Which field a form shows is decided by `x-tarol-import` too**, both members together: `FormattedText` of
`@clorat/tarol-richtext`, `PlanSheets` and `PlaceOnPlan` of `@clorat/tarol-components/plans`. `x-tarol-type` is only the .NET name, and an application may have a `PlaceOnPlan` of its own
(the schema is then called otherwise, `x-tarol-type` isn't); it decides only where `x-tarol-import` is missing.
`@clorat/tarol-components/plans` has to export the types `PlanSheets` and `PlaceOnPlan` in their stored form. Its `PlanSheet` is what the page draws, with an address of the
picture; so nothing of this package is marked with that name.

## 6. Not in PL-A

* **The two routes** that upload and read pictures as generated endpoints. An application writes them, as for a text (`tests/Plans/Tarol.Plans.Changes.Tests/Pictures.cs`).
* **More in the types**: where a new drawing lies on the old one, an area, a direction. All fit beside what is there.
* **A plan on a past day, sheets from PDF pages, two points for a drawing with other edges**: the page's, or later.
* **Deleting a whole scope**: an erased building's drawings stay until then. And so a sheet must not be a picture of a person; the package can't check that, the skill says it.
* **A removed sheet's id for another drawing**: the check compares with the stored plan only, so it doesn't see that an id was used before. A page gives each new sheet a new id.
* **An `Id<X>?` in a view has an empty schema** when the document has no other `Id<X>`, and `tarol-codegen` refuses it: "a schema without a type" **[verified]**. Older than this
  step, and the code generated for every application would change, so it is a step of its own. `PlanChange` has plain ids (`Guid?`), a page reads nothing else.
* A type of Tarol-Language.

## 7. Suppressions

None. No `NoWarn`, no `.editorconfig` change.

## 8. Skill evaluation checklist (`tarol-plans`)

| Task | Expected | Mistakes to avoid |
|---|---|---|
| "Give a building a floor plan" | `PlanSheets? Plan` in event and state, `NewFiles`, `Usable`, `PlanCheck.Check(…, Plan, files)`, `Raise` with `check.Plan`, `KeepFiles` with `e.Plan.Files` | storing the plan that was sent; no `KeepFiles`; the picture as base64 in the event |
| "Show where the cameras are" | `PlaceOnPlan? Place` in the camera's event, `PlaceCheck.Check` with the camera's own room and building | a list of cameras in the plan; the building from the request's `of`; percent or pixels |
| "All trailers of a model share the drawings" | sheets at the model, `new PlanOf(trailer.Id.Value, model.Drawings)`, reading through the trailer | copying the sheets to each trailer; `of` = the model |
| "Delete the old basement plan" | the plan without the sheet; `PlaceCheck.ToDo` at the cameras | refusing it while something stands there; deleting the places or the files |
| "The architect sent a new drawing" | another `Picture.Id` at the same sheet; `Plan.Proportions` means a new sheet | a new sheet id for the same drawing; scaling the places |
| "Tell what changed in the plan" | `PlanChanges.Between` as a view's member | a diff of the JSON |

## 9. Tests that were seen failing

88 lines of the new package, of the generator and of the test application were broken one at a time, and the tests run after each **[verified]**: every break is seen by at least one
test. The breaks are the author's own choice. Two found something: a check of the generator that could never matter went, and marked types nobody else can name in the
application itself (private, `file`) had no test and, for `file`, no code.

The cases of the design that concern the server:

| Case | Test (`Tarol.Plans.Changes.Tests` unless named) |
|---|---|
| a place on another trailer with the same sheets | `A_place_Should_be_on_the_trailer_of_its_damage_…`; `PlaceCheckTests.The_same_sheet_on_another_thing_…` |
| a reader without rights on the model sees the drawing on the trailer | `Who_reads_the_trailer_…` |
| a host with plans and no registration doesn't start | `A_host_with_half_of_the_registration_…` |
| an old drawing is still there after the clean-up, an upload nobody saved is gone | `An_old_drawing_…` |
| a picture with other proportions is refused, and is fine as a new sheet | `Another_picture_…`; `PlanCheckTests.Another_picture_of_a_sheet_…` |
| a sheet removed and put back, with its places | `PlanCheckTests.A_sheet_Should_go_and_come_back`; over HTTP `An_old_drawing_…` |
| a width in the request | `Drawings_Should_come_back_with_the_size_of_their_files_…` |
| stored by a later version, sent by a later page | `An_event_of_a_later_version_…`; `What_a_later_page_sends_…`; `corpus/form.json` |
| a plan saved again writes no event | `PipelineTests.The_state_…` |

A review by somebody else tried other things. What it found, each with a test that fails on the code before, or in a break of the line that settles it **[verified]**:

| Found | Settled by | Test |
|---|---|---|
| no place could be saved over HTTP with names as in C#; a marked record with a converter was refused | the binder leaves it to the converter (§5) | `HttpTests.Both_Should_be_saved_…`; `EdgeTests.A_type_with_a_converter_of_its_own_…` and the generator's `A_record_with_a_converter_…` |
| a marked type nobody uses broke the build (obsolete, experimental, twice) | names instead of `typeof` (§5) | the generator's `Marked_types_nobody_uses_…`; natively in `Tarol.Changes.AspNetCore.AotSmoke` |
| a picture of 1 × 1 passed as the new drawing of any sheet | no allowance for whole pixels, and a smaller one for small pictures | `Another_picture_of_a_sheet_…`, `A_long_and_narrow_…`, `A_small_picture_…` |
| a new drawing with the old one's small picture | `Plan.SmallOther` | `A_new_drawing_Should_not_keep_…` |
| names of signs that show nothing | `TextLetters` of `Tarol.RichText` | `A_character_that_shows_nothing_…` |
| the example took something off when the member was missing | two commands | `A_place_Should_be_on_the_trailer_…` |
| an older server couldn't move a place a later version stored | the copy forgets the member | `PlaceCheckTests.A_member_of_a_later_version_…` |
| places at the lower edge after a drawing within 0.5 % | meant so, and now said (§2) | `A_drawing_within_the_tolerance_…` |
| five breaks no test saw: two drawings swapped, a new drawing in a plan of 60, names compared by the server's language, two things of one id, U+2029 | a test each | `Two_sheets_…`, `What_is_there_…`, `Names_Should_be_compared_alike_…`, `corpus/place.json`, `Names_Should_be_there_…` |

`FuzzTests` found a mistake nobody had thought of: an id with half a surrogate pair threw `InvalidOperationException`, a 500 instead of a 400. It is a sample now.

## 10. Verification (SDK 11.0.101, 2027-01-01)

| Command | Result |
|---|---|
| `dotnet build Tarol.slnx` | 0 warnings, 0 errors |
| `dotnet format Tarol.slnx --verify-no-changes` | exit 0 |
| `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration"` | 3553 total, 0 failed; of them 133 in `Tarol.Plans.Tests` and 19 in `Tarol.Plans.Changes.Tests`; built as Release, as CI does |
| `Tarol.Changes.AspNetCore.IntegrationTests` (PostgreSQL in a container) | 14 total, 0 failed: the only ones on a package this step changes. The others are CI's |
| `eng/verify-packages.sh` | OK; `Tarol.Plans` holds `lib/`, `README.md`, `skills/tarol-plans/SKILL.md`; its consumer passes |
| Native AOT, every `*.AotSmoke` as `eng/aot-smoke.sh` does it, one after the other | 36 apps, 0 IL warnings, all checks pass natively; the checks that need a database, a broker or a search server were skipped by the apps themselves |
| `eng/public-api.py update` | nothing to change |
| Plans in PostgreSQL | by hand only, in the review: saved, read, replaced and put back over HTTP; no test does it |
| A browser | not run: the page is Tarol-Svelte's step |

## 11. Several plans of one thing

A thing can have more than one plan: a building with the drawing of its rooms and the one of its network. Passed as two `PlanOf` with one `Of`, the first decided, and a place on a
sheet of the second was `Place.SheetGone`: something to do that nobody could do.

| Changed | Before | Now |
|---|---|---|
| `PlaceCheck.ToDo`, and `PlaceCheck.Check`, which asks it | the first plan of the thing decides | the place counts if **one** of the thing's plans (of the place's kind) has the sheet and the point on its picture |
| what is said if none has it | what the first says | the most that can be said of all: `Place.OffSheet` (of the first plan that has the sheet), then `Place.SheetGone`, then `Place.NotHere` with `kind`, then `Place.NotHere` |

No public API changed (`eng/public-api.py update` has nothing to change), no code is new, nothing stored is another. Who passes each thing once sees no difference. An application that put the
sheets of both plans into one `PlanOf` can pass two now; it doesn't have to.

The page's `placeToDo` (Tarol-Svelte) changes with it: the seven new samples in `corpus/place.json` are in both repositories. Three of them failed on the code before **[verified]**. Two of
these and one more fail when the order of the answers is turned round **[verified]**; the one with the sheet in neither plan says what was said before, and the one with a point
beside the pictures of both plans fails when the last of them answers instead of the first **[verified]**.

`Tarol.Plans.Tests` (140), `Tarol.Plans.Changes.Tests` (19) and the native smoke app, which asks all 29 samples, pass **[verified]**; the packages and a database were not run for this step.

For the skill: "The building has a plan of its rooms and one of its network; where is the switch?" → `new PlanOf(building, rooms), new PlanOf(building, network)`. Mistakes to avoid: one `PlanSheets` made of both; asking
twice and taking the better answer.
