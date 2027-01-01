using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Files;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using Tarol.Validations;

namespace Tarol.Plans.Changes.Tests;

/// <summary>A kind of trailer: its drawings are those of every trailer of this kind.</summary>
public partial class TrailerModel : AggregateRoot<TrailerModel>
{
    private static readonly PlanRules Rules = new() { Max = 12 };

    public string Name { get; private set; } = "";
    public PlanSheets? Drawings { get; private set; }

    public static Result<TrailerModel> Offer(string name)
    {
        var model = new TrailerModel(Id<TrailerModel>.New());
        model.Raise(new Offered(name));
        return model;
    }

    public Result Draw(PlanSheets drawings, IReadOnlyCollection<StoredFile> files)
    {
        var check = PlanCheck.Check(Rules, drawings, Drawings, files);
        if (check.Errors.ToInvalid("drawings") is { } invalid)
            return invalid;                                                   // 400: "drawings.0198…": ["Plan.Proportions"]
        return check.Plan == Drawings ? Result.Success() : Raise(new Drawn(check.Plan));
    }

    public sealed record Offered(string Name) : Event;
    public sealed record Drawn(PlanSheets Drawings) : Event;

    private void On(Offered e) => Name = e.Name;
    private void On(Drawn e) => Drawings = e.Drawings;
}

public partial class Trailer : AggregateRoot<Trailer>
{
    public Id<TrailerModel> Model { get; private set; }

    public static Result<Trailer> Buy(Id<TrailerModel> model)
    {
        var trailer = new Trailer(Id<Trailer>.New());
        trailer.Raise(new Bought(model));
        return trailer;
    }

    public sealed record Bought(Id<TrailerModel> Model) : Event;

    private void On(Bought e) => Model = e.Model;
}

/// <summary>The record that says something is there: it has the place.</summary>
public partial class Damage : AggregateRoot<Damage>
{
    public Id<Trailer> Trailer { get; private set; }
    public PlaceOnPlan? Place { get; private set; }

    public static Result<Damage> Report(Id<Trailer> trailer)
    {
        var damage = new Damage(Id<Damage>.New());
        damage.Raise(new Reported(trailer));
        return damage;
    }

    public Result Put(PlaceOnPlan place, PlanOf trailer)
    {
        if (PlaceCheck.Check(place, Place, trailer).ToInvalid("place") is { } invalid)
            return invalid;                                                   // 400: "place": ["Place.NotHere"]
        return place == Place ? Result.Success() : Raise(new Placed(place));
    }

    public Result TakeOff() => Place is null ? Result.Success() : Raise(new Placed(null));

    public sealed record Reported(Id<Trailer> Trailer) : Event;
    public sealed record Placed(PlaceOnPlan? Place) : Event;

    private void On(Reported e) => Trailer = e.Trailer;
    private void On(Placed e) => Place = e.Place;
}

[Endpoint("POST /models")]
public sealed partial record OfferModel(string Name) : ICreation<TrailerModel>
{
    public Result<TrailerModel> Execute(ChangeContext context) => TrailerModel.Offer(Name);
}

[Endpoint("POST /trailers")]
public sealed partial record BuyTrailer(Id<TrailerModel> Model) : ICreation<Trailer>
{
    public Result<Trailer> Execute(ChangeContext context) => Trailer.Buy(Model);
}

[Endpoint("POST /damages")]
public sealed partial record ReportDamage(Id<Trailer> Trailer) : ICreation<Damage>
{
    public Result<Damage> Execute(ChangeContext context) => Damage.Report(Trailer);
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

[Endpoint("GET /models/{model}")]
public sealed record ModelView(string Name, PlanSheets? Drawings) : IView<TrailerModel, ModelView>
{
    public static ModelView From(TrailerModel model) => new(model.Name, model.Drawings);
}

[Endpoint("GET /damages/{damage}")]
public sealed record DamageView(PlaceOnPlan? Place) : IView<Damage, DamageView>
{
    public static DamageView From(Damage damage) => new(damage.Place);
}

/// <summary>What a history says of a plan.</summary>
[Endpoint("GET /models/{model}/first-drawings")]
public sealed record FirstDrawings(IReadOnlyList<PlanChange> Changes) : IView<TrailerModel, FirstDrawings>
{
    public static FirstDrawings From(TrailerModel model) => new(PlanChanges.Between(null, model.Drawings));
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(OfferModel)), JsonSerializable(typeof(BuyTrailer)), JsonSerializable(typeof(ReportDamage)), JsonSerializable(typeof(DrawModel)), JsonSerializable(typeof(PutDamage)), JsonSerializable(typeof(TakeDamageOff))]
[JsonSerializable(typeof(ModelView)), JsonSerializable(typeof(DamageView)), JsonSerializable(typeof(FirstDrawings)), JsonSerializable(typeof(StoredFile))]
[JsonSerializable(typeof(TrailerModel.Offered)), JsonSerializable(typeof(TrailerModel.Drawn)), JsonSerializable(typeof(Trailer.Bought)), JsonSerializable(typeof(Damage.Reported)), JsonSerializable(typeof(Damage.Placed))]
public sealed partial class TrailerJson : JsonSerializerContext;

/// <summary>System.Text.Json's own settings: names as in C#, capitals and all.</summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(OfferModel)), JsonSerializable(typeof(BuyTrailer)), JsonSerializable(typeof(ReportDamage)), JsonSerializable(typeof(DrawModel)), JsonSerializable(typeof(PutDamage)), JsonSerializable(typeof(TakeDamageOff))]
[JsonSerializable(typeof(ModelView)), JsonSerializable(typeof(DamageView)), JsonSerializable(typeof(FirstDrawings)), JsonSerializable(typeof(StoredFile))]
[JsonSerializable(typeof(TrailerModel.Offered)), JsonSerializable(typeof(TrailerModel.Drawn)), JsonSerializable(typeof(Trailer.Bought)), JsonSerializable(typeof(Damage.Reported)), JsonSerializable(typeof(Damage.Placed))]
public sealed partial class PlainJson : JsonSerializerContext;

/// <summary>The same types in an application that chose otherwise, wherever System.Text.Json lets it choose.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseUpper, DefaultIgnoreCondition = JsonIgnoreCondition.Never, WriteIndented = true,
    NumberHandling = JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(TrailerModel.Offered)), JsonSerializable(typeof(TrailerModel.Drawn)), JsonSerializable(typeof(Damage.Reported)), JsonSerializable(typeof(Damage.Placed))]
public sealed partial class OtherJson : JsonSerializerContext;
