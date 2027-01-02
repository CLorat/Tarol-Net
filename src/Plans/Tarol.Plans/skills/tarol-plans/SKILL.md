---
name: tarol-plans
description: >-
  Use when a thing of a Tarol application has drawings (a floor plan, the sides of a vehicle) or something stands at a point on one: cameras in a
  building, damages on a trailer. Covers PlanSheets, PlanSheet, PlanPicture, PlaceOnPlan, PlanCheck (NewFiles, Check), PlaceCheck (Check, ToDo),
  PlanOf, PlanRules, PlanErrors.ToInvalid, PlanChanges, KeepFiles for the pictures. Do not store coordinates in pixels or percent, a picture in an
  event, or a width and height a page sent, and do not put the things that stand on a plan into the plan.
---
# Plans and places (Tarol.Plans)

## Rules

1. **The plan belongs to the thing that is drawn** (`PlanSheets? Plan` of a building), **the place to the record that says something is there**
   (`PlaceOnPlan? Place` of a camera, a damage). A part that stands in several assemblies has its place on the link "part 7 in assembly 3", not on the part.
2. **Store `check.Plan`, never the plan that was sent.** `PlanCheck.Check` gives each picture the size its file has; a request may say anything.
3. **Ask for the new files before the check**: `PlanCheck.NewFiles(plan, stored)`, then `IScopedFileStore.Usable` in the scope of this plan. Those that
   aren't there or aren't this writer's get one answer, `Plan.PictureUnknown`.
4. **Pass the stored plan and the stored place.** What is there may stay; `null` for them makes every save ask for everything again.
5. **Say which event keeps the files**: `services.KeepFiles<…>(… [new KeptFiles(scope, e.Plan.Files)])` and, once in the host, `AddScopedFiles()`. An event
   that isn't named loses its pictures after 7 days.
6. **Load the things a place may be on from the stored record**, never from the request: the damage's trailer, the camera's room and that room's building.
   Give all of them, each with the plan that counts there (`PlanOf(trailer, model.Drawings)`), a thing with two plans twice, and leave out a plan this writer may not read.
   Commands that Tarol-Language generates don't ask that: a check of a place tells only whether a sheet is there, of things that the record names anyway.
   `Kind` only when they are of several kinds.
7. **A stored place that no longer counts is something to do, never a refusal**: `PlaceCheck.ToDo(place, plans)`. Draw nothing there. Here give it all things and plans,
   whoever asks, and show the answer only to who may read the plan: with one left out it says `Place.NotHere`, as for a camera that moved.
8. **Read a picture at the view that shows the plan**: who may read the trailer sees its drawings, whether or not they may read the model.
9. **The command that puts something down has a `PlaceOnPlan`, not a `PlaceOnPlan?`**, and another one takes it off. A left-out optional member is `null`, so a misspelt
   name would take it off.
10. **Never a picture of a person** (an X-ray, a body chart filled in): a plan's pictures have the tenant's key and stay when a person is erased.

## Example

```csharp
public partial class TrailerModel : AggregateRoot<TrailerModel>
{
    private static readonly PlanRules Rules = new() { Max = 12 };
    public PlanSheets? Drawings { get; private set; }

    public Result Draw(PlanSheets drawings, IReadOnlyCollection<StoredFile> files)
    {
        var check = PlanCheck.Check(Rules, drawings, Drawings, files);
        if (check.Errors.ToInvalid("drawings") is { } invalid)
            return invalid;                                                   // 400: "drawings.0198…": ["Plan.Proportions"]
        return check.Plan == Drawings ? Result.Success() : Raise(new Drawn(check.Plan));
    }

    public sealed record Drawn(PlanSheets Drawings) : Event;
    private void On(Drawn e) => Drawings = e.Drawings;
}

// the new files are looked up before the decision, in the scope of this plan
[Endpoint("PUT /models/{model}/drawings")]
public sealed partial record DrawModel(Id<TrailerModel> Model, PlanSheets Drawings) : IReads<TrailerModel, PlanFiles, IReadOnlyList<StoredFile>>, IValidatable
{
    public ValueTask<Result<IReadOnlyList<StoredFile>>> Read(PlanFiles files, TrailerModel model, ChangeContext context, CancellationToken cancellationToken)
        => files.Usable($"model/{model.Id}/drawings", PlanCheck.NewFiles(Drawings, model.Drawings), context, cancellationToken);

    public Result Execute(TrailerModel model, IReadOnlyList<StoredFile> files, ChangeContext context) => model.Draw(Drawings, files);
}

public sealed class PlanFiles(IScopedFileStore files) : IChangeReader<PlanFiles>
{
    public static PlanFiles Create(IServiceProvider services, OperationContext operation) => new(services.GetRequiredService<IScopedFileStore>());

    public async ValueTask<Result<IReadOnlyList<StoredFile>>> Usable(string scope, IReadOnlyList<Id<IFile>> ids, ChangeContext context, CancellationToken cancellationToken)
        => Result.Success(await files.Usable(context.Operation, scope, ids, cancellationToken));
}

// the trailer comes from the damage, not from the request: a caller could name another one
[Endpoint("PUT /damages/{damage}/place")]
public sealed partial record PutDamage(Id<Damage> Damage, PlaceOnPlan Place) : ILoads<Damage, PlanOf>, IValidatable
{
    public async ValueTask<Result<Loaded<Damage, PlanOf>>> Load(IAggregateReader reader, ChangeContext context, CancellationToken cancellationToken)
    {
        if (!(await reader.Load(Damage, context.Operation, cancellationToken)).TryGetValue(out Damage? damage))
            return Error.NotFound("Damage.NotFound");
        var trailer = (await reader.Load(damage.Trailer, context.Operation, cancellationToken)).GetValueOrThrow();
        var model = (await reader.Load(trailer.Model, context.Operation, cancellationToken)).GetValueOrThrow();
        return new Loaded<Damage, PlanOf>(damage, new PlanOf(trailer.Id.Value, model.Drawings));
    }

    public Result Execute(Damage aggregate, PlanOf data, ChangeContext context) => aggregate.Put(Place, data);
}

// taking it off is a change of its own: were the member above optional, a request without it, or with a misspelt one, would do that
[Endpoint("DELETE /damages/{damage}/place")]
public sealed partial record TakeDamageOff(Id<Damage> Damage) : IChange<Damage>
{
    public Result Execute(Damage aggregate, ChangeContext context) => aggregate.TakeOff();
}

// in Damage
public Result Put(PlaceOnPlan place, PlanOf trailer)
{
    if (PlaceCheck.Check(place, Place, trailer).ToInvalid("place") is { } invalid)
        return invalid;                                                   // 400: "place": ["Place.NotHere"]
    return place == Place ? Result.Success() : Raise(new Placed(place));
}

public Result TakeOff() => Place is null ? Result.Success() : Raise(new Placed(null));

// registration, beside AddScopedFiles()
services.KeepFiles<TrailerModel, TrailerModel.Drawn>(static (model, e) => [new KeptFiles($"model/{model}/drawings", e.Drawings.Files)]);
```

Two uploads with `PlanLimits.Picture` and `PlanLimits.Small` as rules, and one route that reads (skill `tarol-file-endpoints`):

```csharp
// asked at the thing that shows the plan: who may read the trailer sees its drawings, whether or not they may read the model
app.MapGet("/trailers/{trailer}/drawings/{picture}", (RequestDelegate)(async http =>
{
    var web = ChangeEndpoints.Of(http);
    if (!Id<Trailer>.TryParse(http.Request.RouteValues["trailer"] as string, null, out var id) || !Id<IFile>.TryParse(http.Request.RouteValues["picture"] as string, null, out var picture))
        await web.Problem(http, FileErrors.NotFound());
    else if (await web.Load(http, id) is { } trailer)                  // it answers itself when this reader may not
        await web.WriteScopedFile(http, await http.RequestServices.GetRequiredService<IScopedFileStore>()
            .Open(web.Edge(http).Context, $"model/{trailer.Model}/drawings", picture, http.RequestAborted));
})).RequireAuthorization();
```

`PlanChanges.Between(before, after)` is a view's member as it is: `[{"what":"drawing","sheet":"…","name":"Ground floor","picture":"…","pictureWas":"…"}]`.

## Common mistakes

| Mistake | Result |
|---|---|
| `Raise(new Drawn(drawings))` with what was sent | the size a page invented is stored, and places are off the sheet |
| another picture with other edges for a sheet | `Plan.Proportions`, detail `5826x3000/5826x4120`: add it as a new sheet |
| a new drawing with the old one's `small` | `Plan.SmallOther`: the page makes a small picture of each drawing |
| `files` looked up in another scope, or not at all | `Plan.PictureUnknown` at the sheet |
| the trailer of a place from the request's `of` | a damage on somebody else's trailer; from the record it is `Place.NotHere` |
| removing a sheet refused because something stands on it | an old floor nobody can take out; its places say `Place.SheetGone` in `ToDo` |
| `Kind` in `PlanOf` and none in the place, or the other way round | `Place.NotHere`, detail `kind` |
| `null` or an empty id in `PlanSheets.Create` | `ArgumentException`; in JSON a `JsonException`, 400 at the member |

## AOT

No reflection, `IsAotCompatible`. `PlanSheets` and `PlaceOnPlan` have their own converters; list the record that holds them in your
`JsonSerializerContext`. OpenAPI says with `x-tarol-import` that a client takes their types from `@clorat/tarol-components/plans`.
