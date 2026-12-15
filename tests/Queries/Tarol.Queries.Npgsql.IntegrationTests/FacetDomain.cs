using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Queries.Npgsql.IntegrationTests;

// Facets in PostgreSQL (queries.md §27): the in-memory tests' plants. A plant has a state (an enum, int4), categories (uuid[]), an
// optional owner (uuid), a staffed flag, labels (text[] COLLATE "C"), a code (int2) and an area (not a facet).

public enum PlantState
{
    Open,
    Closed,
}

public partial class Plant : AggregateRoot<Plant>
{
    public PlantState State { get; private set; }

    public static Plant Open(string name, Guid[] categories, Guid? owner, bool staffed, string[] labels, short code, DateTimeOffset now)
    {
        var plant = new Plant(Id<Plant>.New(now));
        plant.Raise(new Opened(name, categories, owner, staffed, labels, code));
        return plant;
    }

    public Result Close() => State == PlantState.Closed ? Error.Conflict("Plant.Closed") : Raise(new Closed());

    public sealed record Opened(string Name, Guid[] Categories, Guid? Owner, bool Staffed, string[] Labels, short Code) : Event;

    public sealed record Closed : Event;

    private void On(Opened e) => State = PlantState.Open;

    private void On(Closed e) => State = PlantState.Closed;
}

[Projection("plant-list")]
public sealed partial record PlantRow(Guid Id, [Sort] string Name, Guid[] Categories, Guid? Owner, PlantState State, bool Staffed, string[] Labels, short Code)
{
    public static PlantRow When(Plant.Opened e, RecordedEvent r) => new(r.StreamId, e.Name, e.Categories, e.Owner, PlantState.Open, e.Staffed, e.Labels, e.Code);

    public PlantRow When(Plant.Closed e) => this with { State = PlantState.Closed };
}
