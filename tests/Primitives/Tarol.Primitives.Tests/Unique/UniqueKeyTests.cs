using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Primitives.Tests.Unique;

[Lifecycle]
public enum ShelfState { [To(Retired)] Active, Retired }

/// <summary>A root with three unique keys: one member ignoring case, two members released in a state, and an id with a number.</summary>
[Unique(nameof(Name), Comparison = UniqueComparison.OrdinalIgnoreCase)]
[Unique(nameof(Aisle), nameof(Name), Error = "Shelf.NameTakenInAisle", ReleasedIn = [nameof(ShelfState.Retired)])]
[Unique(nameof(Store), nameof(Number), Name = "number")]
public partial class Shelf : AggregateRoot<Shelf>
{
    public string Name { get; private set; } = "";
    public string? Aisle { get; private set; }
    public Id<Shelf> Store { get; private set; }
    public int Number { get; private set; }
    public ShelfState State { get; private set; }

    public static Shelf Put(string name, string? aisle, Id<Shelf> store, int number)
    {
        var shelf = new Shelf(Id<Shelf>.New());
        shelf.Raise(new Placed(name, aisle, store, number));
        return shelf;
    }

    public Success Retire() => Raise(new Retired());

    public sealed record Placed(string Name, string? Aisle, Id<Shelf> Store, int Number) : Event;
    public sealed record Retired : Event;

    private void On(Placed e) { Name = e.Name; Aisle = e.Aisle; Store = e.Store; Number = e.Number; }
    private void On(Retired e) { _ = e; State = ShelfState.Retired; }
}

/// <summary>C-16: the generated <c>UniqueKeys</c> and the normalization the stores rely on.</summary>
public class UniqueKeyTests
{
    private static readonly Id<Shelf> Store = Id<Shelf>.From(Guid.Parse("01890000-0000-7000-8000-000000000001"));

    private static IReadOnlyList<UniqueKey<Shelf>> Keys => Shelf.UniqueKeys;

    private static string?[] KeysOf(Shelf shelf) => [.. Keys.Select(k => k.KeyOf(shelf))];

    [Fact]
    public void The_generator_declares_each_key_with_its_name_error_and_comparison()
    {
        Keys.Select(static k => (k.Name, k.Error, k.Comparison, k.Lookup)).ShouldBe([
            ("Name", "Shelf.NameTaken", UniqueComparison.OrdinalIgnoreCase, "unique:Name"),
            ("Aisle+Name", "Shelf.NameTakenInAisle", UniqueComparison.Ordinal, "unique:Aisle+Name"),
            ("number", "Shelf.StoreNumberTaken", UniqueComparison.Ordinal, "unique:number"),
        ]);
        ReadDefault().ShouldBeEmpty();

        static IReadOnlyList<UniqueKey<Orders.Order>> ReadDefault() => Read<Orders.Order>();
        static IReadOnlyList<UniqueKey<T>> Read<T>() where T : AggregateRoot<T>, IAggregateRoot<T> => T.UniqueKeys;
    }

    [Fact]
    public void Keys_are_read_after_the_events_normalized_and_joined()
        => KeysOf(Shelf.Put("Tools", "B", Store, 7)).ShouldBe([
            "TOOLS",
            "B\u001FTools",
            "01890000-0000-7000-8000-000000000001\u001F7",
        ]);

    [Fact]
    public void An_empty_member_claims_nothing()
        => KeysOf(Shelf.Put("Tools", null, Store, 7))[1].ShouldBeNull();

    [Fact]
    public void A_release_state_claims_nothing()
    {
        var shelf = Shelf.Put("Tools", "B", Store, 7);
        shelf.Retire();
        KeysOf(shelf).ShouldBe(["TOOLS", null, "01890000-0000-7000-8000-000000000001\u001F7"]);
    }

    [Fact]
    public void A_long_key_is_stored_as_its_hash()
    {
        var name = new string('x', 129);
        var key = Keys[0].Normalize(name);
        key.ShouldStartWith("sha256:");
        key.Length.ShouldBe(7 + 64);
        key.ShouldBe(Keys[0].Normalize(name.ToUpperInvariant()));            // ignoring case before hashing
        Keys[1].Normalize(new string('x', 128)).ShouldBe(new string('x', 128));
    }

    [Fact]
    public void A_taken_key_is_the_declared_conflict()
    {
        var error = Keys[1].Taken("B\u001FTools");
        error.Type.ShouldBe(ErrorType.Conflict);
        error.Code.ShouldBe("Shelf.NameTakenInAisle");
        error.Detail.ShouldBe("Aisle+Name: B / Tools");
    }

    [Theory]
    [InlineData(new[] { "a", "b" }, "a\u001Fb")]
    [InlineData(new[] { "a", "" }, null)]
    [InlineData(new string?[] { null, "b" }, null)]
    [InlineData(new string[0], null)]
    public void Compose_joins_or_claims_nothing(string?[] parts, string? expected) => UniqueKey.Compose(parts).ShouldBe(expected);
}

/// <summary>The skill's declaration (skills/tarol-primitives/SKILL.md, "Unique keys"), verbatim.</summary>
[Lifecycle]
public enum ComponentState { [To(Decommissioned)] Active, Decommissioned }

[Unique(nameof(Code), Error = "Component.CodeTaken", Comparison = UniqueComparison.OrdinalIgnoreCase)]
[Unique(nameof(System), nameof(Name), Error = "Component.NameTakenInSystem", ReleasedIn = [nameof(ComponentState.Decommissioned)])]
public partial class Component : AggregateRoot<Component>
{
    public string? Code { get; private set; }
    public Id<Shelf> System { get; private set; }
    public string Name { get; private set; } = "";
    public ComponentState State { get; private set; }

    public static Component Add(Id<Shelf> system, string name, string? code)
    {
        var component = new Component(Id<Component>.New());
        component.Raise(new Added(system, name, code));
        return component;
    }

    public Success Decommission() => Raise(new Decommissioned());

    public sealed record Added(Id<Shelf> System, string Name, string? Code) : Event;
    public sealed record Decommissioned : Event;

    private void On(Added e) { System = e.System; Name = e.Name; Code = e.Code; }
    private void On(Decommissioned e) { _ = e; State = ComponentState.Decommissioned; }
}

public class UniqueSkillTests
{
    [Fact]
    public void The_skills_declaration_generates_its_keys()
    {
        var component = Component.Add(Id<Shelf>.New(), "Billing", "b-1");
        Component.UniqueKeys.Select(k => (k.Name, k.Error, k.KeyOf(component))).ShouldBe([
            ("Code", "Component.CodeTaken", "B-1"),
            ("System+Name", "Component.NameTakenInSystem", $"{component.System}\u001FBilling"),
        ]);
        component.Decommission();
        Component.UniqueKeys[1].KeyOf(component).ShouldBeNull();
    }
}
