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
    public string Story { get; private set; } = "";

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

    public Result Tell(string story, FileRef? photo) => Raise(new StoryTold(story, photo));

    public Result Describe(string text, IReadOnlyList<Id<IFile>> pictures) => Raise(new TourDescribed(text, pictures));

    public sealed record Registered(string Name, FileRef Photo, FileRef? Manual) : Event;
    public sealed record PhotoSet(FileRef Photo) : Event;
    public sealed record RetiredOn : Event;
    public sealed record StoryTold(string Story, FileRef? Photo) : Event;

    public sealed record TourDescribed(string Text, IReadOnlyList<Id<IFile>> Pictures) : Event;

    private void On(Registered e) => (Name, Photo, Manual) = (e.Name, e.Photo, e.Manual);
    private void On(TourDescribed e) => Story = e.Text;
    private void On(PhotoSet e) => Photo = e.Photo;
    private void On(RetiredOn e) => Retired = true;
    private void On(StoryTold e) => (Story, Photo) = (e.Story, e.Photo ?? Photo);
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

/// <summary>A long text: a limit of its own, above the application's 64 KiB.</summary>
[Endpoint("PUT /bikes/{bike}/story", MaxBody = 200_000)]
public sealed partial record TellStory(Id<Bike> Bike, string Story) : IChange<Bike>
{
    public Result Execute(Bike bike, ChangeContext context) => bike.Tell(Story, null);
}

/// <summary>The same limit for the input part of a request with a file.</summary>
[Endpoint("PUT /bikes/{bike}/page", MaxBody = 200_000)]
public sealed partial record TellPage(Id<Bike> Bike, string Story, [File(Types = [FileTypes.Jpeg])] FileRef Photo) : IChange<Bike>
{
    public Result Execute(Bike bike, ChangeContext context) => bike.Tell(Story, Photo);
}

/// <summary>A text that shows pictures uploaded before (<c>TourPictures</c>).</summary>
[Endpoint("PUT /bikes/{bike}/tour")]
public sealed partial record DescribeTour(Id<Bike> Bike, string Text, IReadOnlyList<Id<IFile>> Pictures) : IChange<Bike>
{
    public Result Execute(Bike bike, ChangeContext context) => bike.Describe(Text, Pictures);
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
[JsonSerializable(typeof(TellStory)), JsonSerializable(typeof(TellPage)), JsonSerializable(typeof(Bike.StoryTold))]
[JsonSerializable(typeof(DescribeTour)), JsonSerializable(typeof(Bike.TourDescribed)), JsonSerializable(typeof(StoredFile))]
[JsonSerializable(typeof(string))]
public sealed partial class BikeJson : JsonSerializerContext;
