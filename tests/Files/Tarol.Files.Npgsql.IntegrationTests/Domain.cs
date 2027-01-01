using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Files.Npgsql.IntegrationTests;

/// <summary>A bike with a photo that can be replaced or cleared, and earlier photos in a list (FI-E sweep).</summary>
public partial class Bike : AggregateRoot<Bike>
{
    public FileRef? Photo { get; private set; }
    public List<FileRef> Gallery { get; private set; } = [];
    public Sheet? Spec { get; private set; }

    public static Bike Register(FileRef photo)
    {
        var bike = new Bike(Id<Bike>.New());
        bike.Raise(new PhotoSet(photo));
        return bike;
    }

    public static Bike Of(Id<Bike> id) => new(id);

    public Result SetPhoto(FileRef? photo) => Raise(new PhotoSet(photo));

    public Result Keep(FileRef photo) => Raise(new Kept(photo));

    public Result Describe(Sheet sheet) => Raise(new Described(sheet));

    public sealed record PhotoSet(FileRef? Photo) : Event;
    public sealed record Kept(FileRef Photo) : Event;
    public sealed record Described(Sheet Sheet) : Event;

    private void On(PhotoSet e) => Photo = e.Photo;
    private void On(Kept e) => Gallery.Add(e.Photo);
    private void On(Described e) => Spec = e.Sheet;
}

/// <summary>A poster whose event is in version 2: the upcast from version 1 puts another file in the place of the one it names (N-69).</summary>
public partial class Poster : AggregateRoot<Poster>
{
    public FileRef? Picture { get; private set; }

    public static Poster Print(FileRef picture)
    {
        var poster = new Poster(Id<Poster>.New());
        poster.Raise(new Printed(picture));
        return poster;
    }

    [EventType("poster.printed", 2)]
    public sealed record Printed(FileRef Picture) : Event;

    private void On(Printed e) => Picture = e.Picture;
}

/// <summary>A record that holds a file one level down.</summary>
public sealed record Sheet(string Title, Sheet.Pages Content)
{
    public sealed record Pages(FileRef Document, int Count);
}

/// <summary>An aggregate without a stored state: the sweep cannot see its references.</summary>
[LoadByReplay]
public partial class Ledger : AggregateRoot<Ledger>
{
    public static Ledger Open()
    {
        var ledger = new Ledger(Id<Ledger>.New());
        ledger.Raise(new Opened());
        return ledger;
    }

    public sealed record Opened : Event;

#pragma warning disable CA1822 // the ledger keeps nothing of the event; it still needs its On handler
    private void On(Opened e)
    {
    }
#pragma warning restore CA1822
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Bike.PhotoSet)), JsonSerializable(typeof(List<FileRef>)), JsonSerializable(typeof(Bike.Kept)), JsonSerializable(typeof(Bike.Described)), JsonSerializable(typeof(Sheet)), JsonSerializable(typeof(Ledger.Opened)), JsonSerializable(typeof(Poster.Printed))]
internal sealed partial class SweepJson : JsonSerializerContext;
