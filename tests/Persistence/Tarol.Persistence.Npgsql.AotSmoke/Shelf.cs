using System.Text.Json.Serialization;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql.AotSmoke;

[Lifecycle]
public enum ShelfState { [To(Retired)] Active, Retired }

/// <summary>C-16: a name unique in its aisle (ignoring case) until the shelf is retired; the generator writes the key extraction.</summary>
[Unique(nameof(Aisle), nameof(Name), Error = "Shelf.NameTaken", Comparison = UniqueComparison.OrdinalIgnoreCase, ReleasedIn = [nameof(ShelfState.Retired)])]
public partial class Shelf : AggregateRoot<Shelf>
{
    public int Aisle { get; private set; }
    public string Name { get; private set; } = "";
    public ShelfState State { get; private set; }

    public static Shelf Put(int aisle, string name) { var s = new Shelf(Id<Shelf>.New()); s.Raise(new Placed(aisle, name)); return s; }
    public Success Retire() => Raise(new Retired());

    public sealed record Placed(int Aisle, string Name) : Event;
    [Transition<ShelfState>(ShelfState.Active, ShelfState.Retired)]
    public sealed record Retired : Event;

    private void On(Placed e) { Aisle = e.Aisle; Name = e.Name; }
    private void On(Retired e) { _ = e; State = ShelfState.Retired; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Shelf.Placed))]
[JsonSerializable(typeof(Shelf.Retired))]
internal sealed partial class ShelfJson : JsonSerializerContext;
