using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Files;
using Tarol.Options;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Changes.AspNetCore.Files.Tests;

/// <summary>A rental bike with a photo and an optional manual (step FI-B).</summary>
public partial class Bike : AggregateRoot<Bike>
{
    public string Name { get; private set; } = "";
    public FileRef? Photo { get; private set; }
    public FileRef? Manual { get; private set; }
    public bool Retired { get; private set; }

    public static Result<Bike> Register(string name, FileRef photo, FileRef? manual)
    {
        if (name == "refused")
            return Error.Conflict("Bike.Refused");
        var bike = new Bike(Id<Bike>.New());
        bike.Raise(new Registered(name, photo, manual));
        return bike;
    }

    public Result SetPhoto(FileRef photo) => Retired ? Error.Conflict("Bike.Retired") : Raise(new PhotoSet(photo));

    public Result Retire() => Raise(new RetiredOn());

    public sealed record Registered(string Name, FileRef Photo, FileRef? Manual) : Event;
    public sealed record PhotoSet(FileRef Photo) : Event;
    public sealed record RetiredOn : Event;

    private void On(Registered e) => (Name, Photo, Manual) = (e.Name, e.Photo, e.Manual);
    private void On(PhotoSet e) => Photo = e.Photo;
    private void On(RetiredOn e) => Retired = true;
}

[Endpoint("POST /bikes")]
public sealed partial record RegisterBike(
    string Name,
    [File(Types = [FileTypes.Jpeg, FileTypes.Png], MaxBytes = 4096)] FileRef Photo,
    [File(Types = [FileTypes.Pdf])] FileRef? Manual) : ICreation<Bike>
{
    public Result<Bike> Execute(ChangeContext context) => Bike.Register(Name, Photo, Manual);
}

/// <summary>Only a file: no JSON member at all.</summary>
[Endpoint("PUT /bikes/{bike}/photo")]
public sealed partial record SetBikePhoto(Id<Bike> Bike, [File(Types = [FileTypes.Jpeg, FileTypes.Png, FileTypes.WebP])] FileRef Photo) : IChange<Bike>
{
    public Result Execute(Bike bike, ChangeContext context) => bike.SetPhoto(Photo);
}

[Endpoint("POST /bikes/{bike}/retire")]
public sealed partial record RetireBike(Id<Bike> Bike) : IChange<Bike>
{
    public Result Execute(Bike bike, ChangeContext context) => bike.Retire();
}

[Endpoint("GET /bikes/{bike}/photo")]
public sealed record BikePhoto : IFileView<Bike, BikePhoto>
{
    public static Option<FileRef> From(Bike bike) => bike.Photo.ToOption();
}

/// <summary>The manual, for mechanics only (a restricted view, VA-2), built for its reader.</summary>
[Endpoint("GET /bikes/{bike}/manual", Restricted = true)]
public sealed record BikeManual : IFileView<Bike, BikeManual>
{
    public static Option<FileRef> From(Bike bike, ViewContext context) => bike.Manual.ToOption();
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RegisterBike)), JsonSerializable(typeof(SetBikePhoto)), JsonSerializable(typeof(RetireBike))]
[JsonSerializable(typeof(Bike.Registered)), JsonSerializable(typeof(Bike.PhotoSet)), JsonSerializable(typeof(Bike.RetiredOn))]
[JsonSerializable(typeof(string))]
public sealed partial class BikeJson : JsonSerializerContext;
