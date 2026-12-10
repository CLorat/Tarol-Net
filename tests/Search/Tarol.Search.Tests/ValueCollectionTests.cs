using System.Collections.Immutable;
using Tarol.Kernel;
using Tarol.Primitives;
using Tarol.StronglyTypedId;
using Tarol.Validations;

namespace Tarol.Search.Tests;

/// <summary>A member that is a collection of values is indexed by each value's text, as a collection of strings is (N-35).</summary>
public sealed class ValueCollectionTests
{
    private static readonly Id<ITenant> Tenant = Id<ITenant>.New();

    [Fact]
    public async Task Every_value_of_a_collection_is_found_by_its_text()
    {
        var test = SearchTest.Create(static s => s.Add<Shipment>());
        var shipment = Shipment.Create("Frozen peas", ["T-17", "T-42"], [Ref("PL-0815"), Ref("PL-4711")],
            [Grade.Chilled], [new Seal("S-9")], [21, 22]);
        test.Given(shipment, Tenant).Given(Shipment.Create("Ice cream", [], [Ref("PL-0001")], [], [], []), Tenant);
        await test.CatchUp();

        foreach (var text in new[] { "T-42", "PL-4711", "PL-0815", "chilled", "S-9", "22" })
            (await test.Find(text, Tenant)).GetValueOrThrow().Items.ShouldHaveSingleItem(text).Aggregate.ShouldBe(shipment.Id.Value);
        (await test.Find("PL-0001", Tenant)).GetValueOrThrow().Items.ShouldHaveSingleItem().Aggregate.ShouldNotBe(shipment.Id.Value);
    }

    private static PlacementReference Ref(string value) => PlacementReference.Create(value).GetValueOrThrow();

    [Fact]
    public void A_collection_of_values_reads_as_its_values_texts_joined()
    {
        SearchDocuments.TextOf<PlacementReference>([Ref("PL-1"), Ref("PL-2")]).ShouldBe("PL-1 PL-2");
        SearchDocuments.TextOf<Seal?>([null, new Seal(" "), new Seal("S-1")]).ShouldBe("S-1");
        SearchDocuments.TextOf<int>([]).ShouldBeNull();
        SearchDocuments.TextOf<Grade>(null).ShouldBeNull();
    }
}

/// <summary>ThermoSphere's shape: a value object of Tarol.Validations, a string wrapper.</summary>
public readonly partial record struct PlacementReference([Length(1, 80)] string Value);

public enum Grade { Frozen, Chilled }

/// <summary>A record class with a text of its own.</summary>
public sealed record Seal(string Number)
{
    public override string ToString() => Number;
}

[Searchable]
public partial class Shipment : AggregateRoot<Shipment>
{
    [SearchTitle, Searchable(SearchWeight.A)] public string Goods { get; private set; } = "";
    [Searchable(SearchWeight.B)] public IReadOnlyList<string> Vehicles { get; private set; } = [];
    [Searchable(SearchWeight.C)] public List<PlacementReference> Placements { get; } = [];
    [Searchable(SearchWeight.D)] public IReadOnlyList<Grade> Grades { get; private set; } = [];
    [Searchable(SearchWeight.D)] public ImmutableArray<Seal> Seals { get; private set; } = [];
    [Searchable(SearchWeight.D)] public int[] Bays { get; private set; } = [];

    public static Shipment Create(string goods, string[] vehicles, PlacementReference[] placements, Grade[] grades, Seal[] seals, int[] bays)
    {
        var s = new Shipment(Id<Shipment>.New());
        s.Raise(new Created(goods, vehicles, placements, grades, seals, bays));
        return s;
    }

    public sealed record Created(string Goods, string[] Vehicles, PlacementReference[] Placements, Grade[] Grades, Seal[] Seals, int[] Bays) : Event;

    private void On(Created e)
    {
        (Goods, Vehicles, Grades, Seals, Bays) = (e.Goods, e.Vehicles, e.Grades, [.. e.Seals], e.Bays);
        Placements.AddRange(e.Placements);
    }
}
