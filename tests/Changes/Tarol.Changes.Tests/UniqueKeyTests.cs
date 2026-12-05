using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Changes.Tests;

/// <summary>A shelf's name is unique in the tenant (C-16).</summary>
[Unique(nameof(Name), Error = "Shelf.NameTaken")]
public partial class Shelf : AggregateRoot<Shelf>
{
    public string Name { get; private set; } = "";

    public static Shelf Put(string name)
    {
        var shelf = new Shelf(Id<Shelf>.New());
        shelf.Raise(new Placed(name));
        return shelf;
    }

    public Success Rename(string name) => Raise(new Renamed(name));

    public sealed record Placed(string Name) : Event;
    public sealed record Renamed(string Name) : Event;

    private void On(Placed e) => Name = e.Name;
    private void On(Renamed e) => Name = e.Name;
}

public sealed partial record PutShelf(string Name) : ICreation<Shelf>
{
    public Result<Shelf> Execute(ChangeContext context) => Shelf.Put(Name);
}

public sealed partial record RenameShelf(Id<Shelf> Shelf, string Name) : IChange<Shelf>
{
    public Result Execute(Shelf shelf, ChangeContext context) => shelf.Rename(Name);
}

/// <summary>C-16: the pipeline answers a taken unique key with the key's declared conflict (409), for a creation and a change.</summary>
public sealed class UniqueKeyTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_creation_or_change_to_a_taken_key_is_the_declared_conflict()
    {
        var test = ChangeTest.At(Start, TestJson.Default.Options);
        var tools = (Id<Shelf>)(await test.When(new PutShelf("Tools"))).Result.GetValueOrThrow().StreamId;
        var garden = (Id<Shelf>)(await test.When(new PutShelf("Garden"))).Result.GetValueOrThrow().StreamId;

        (await test.When(new PutShelf("Tools"))).Result.ToResult().ShouldBe(Result.Failure(Error.Conflict("Shelf.NameTaken", "Name: Tools")));
        (await test.When(new RenameShelf(garden, "Tools"))).Result.ToResult().ShouldBe(Result.Failure(Error.Conflict("Shelf.NameTaken", "Name: Tools")));

        (await test.When(new RenameShelf(tools, "Hardware"))).Result.IsSuccess.ShouldBeTrue();
        (await test.When(new RenameShelf(garden, "Tools"))).Result.IsSuccess.ShouldBeTrue();      // the old name is free
        test.Load(garden).Name.ShouldBe("Tools");
    }
}
