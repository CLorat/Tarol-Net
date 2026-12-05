namespace Tarol.Primitives.Generators.Tests;

/// <summary>C-16: <c>[Unique]</c> declarations the generator cannot turn into a key extraction (TPRM037).</summary>
public class UniqueDiagnosticTests
{
    private const string Source = """
        using Tarol.Options;
        using Tarol.Primitives;
        using Tarol.StronglyTypedId;

        [Lifecycle] public enum State { [To(Retired)] Active, Retired }
        [Lifecycle] public enum Other { [To(Retired)] Draft, Retired }

        ATTRIBUTE
        public partial class Shop : AggregateRoot<Shop>
        {
            public string Name { get; private set; } = "";
            public State State { get; private set; }
            public Other Other { get; private set; }
            public Option<string> Alias { get; private set; }
            public EntitySet<Shelf> Shelves { get; } = [];
            [PersonalData] public string? Owner { get; private set; }
            public static string Shared { get; set; } = "";
            public sealed record Opened(string Name) : Event;
            private void On(Opened e) => Name = e.Name;
        }

        public partial class Shelf : Entity<Shop, Shelf>
        {
            public sealed record Added : Created;
            private void On(Added e) { _ = e; }
        }
        """;

    // TPRM022 (the Retired states are never entered) is the lifecycle analyzer's, not ours
    private static string[] Ids(string attribute, string? source = null)
        => [.. GeneratorTestHost.Diagnose((source ?? Source).Replace("ATTRIBUTE", attribute, StringComparison.Ordinal)).Ids()
            .Where(static id => id.StartsWith("TPRM", StringComparison.Ordinal) && id != "TPRM022")];

    [Theory]
    [InlineData("[Unique(nameof(Name))]")]
    [InlineData("[Unique(nameof(Name), nameof(State), Error = \"Shop.Taken\", Comparison = UniqueComparison.OrdinalIgnoreCase)]")]
    [InlineData("[Unique(nameof(Name), ReleasedIn = [nameof(State.Active)])]")]
    [InlineData("[Unique(nameof(Name))] [Unique(nameof(Name), Name = \"again\")]")]
    [InlineData("[Unique(\"Id\")]")]                                                 // a member of the base class
    public void A_Valid_Declaration_Reports_Nothing(string attribute) => Ids(attribute).ShouldBeEmpty();

    [Theory]
    [InlineData("[Unique]")]                                                         // no member
    [InlineData("[Unique(\"Nobody\")]")]                                             // no such member
    [InlineData("[Unique(nameof(Shared))]")]                                         // static
    [InlineData("[Unique(nameof(Alias))]")]                                          // Option<T>
    [InlineData("[Unique(nameof(Shelves))]")]                                        // a container
    [InlineData("[Unique(nameof(Owner))]")]                                          // personal data
    [InlineData("[Unique(nameof(Name), ReleasedIn = [\"Closed\"])]")]                // no such state
    [InlineData("[Unique(nameof(Name), ReleasedIn = [nameof(State.Retired)])]")]     // a state of two lifecycle members
    [InlineData("[Unique(nameof(Name))] [Unique(nameof(Name))]")]                    // the same name twice
    [InlineData("[Unique(nameof(Name), Error = \" \")]")]
    [InlineData("[Unique(nameof(Name), Name = \"\")]")]
    public void TPRM037_An_Invalid_Declaration(string attribute) => Ids(attribute).ShouldBe(["TPRM037"]);

    [Fact]
    public void TPRM037_Unique_Belongs_On_The_Root()
        => Ids("", Source.Replace("public partial class Shelf", "[Unique(\"Id\")] public partial class Shelf", StringComparison.Ordinal)).ShouldBe(["TPRM037"]);

    [Fact]
    public void An_Invalid_Declaration_Generates_No_Key()
    {
        var driver = GeneratorTestHost.Run(GeneratorTestHost.Compile(Source.Replace("ATTRIBUTE", "[Unique(\"Nobody\")] [Unique(nameof(Name))]", StringComparison.Ordinal)));
        var generated = driver.Generated("Shop.Aggregate.g.cs");
        generated.ShouldContain("new(\"Name\", \"Shop.NameTaken\"");
        generated.ShouldNotContain("Nobody");
    }
}
