using System.Text.Json;
using static Tarol.Plans.Tests.Draw;

namespace Tarol.Plans.Tests;

/// <summary>The lines of a plan's history.</summary>
public sealed class PlanChangesTests
{
    private static readonly PlanSheets Before = Plan(Sheet(1, "Ground floor", 11, small: 12), Sheet(2, "First floor", 21), Sheet(3, "Roof", 31));

    [Fact]
    public void Each_thing_that_happened_Should_be_a_line()
        => PlanChanges.Between(Before, Plan(Sheet(4, "Cellar", 41), Sheet(2, "Upper floor", 22), Sheet(1, "Ground floor", 11))).ShouldBe(
        [
            new() { What = PlanChangeKind.Added, Sheet = Id(4), Name = "Cellar", Picture = Id(41) },
            new() { What = PlanChangeKind.Renamed, Sheet = Id(2), Name = "Upper floor", Was = "First floor" },
            new() { What = PlanChangeKind.Drawing, Sheet = Id(2), Name = "Upper floor", Picture = Id(22), PictureWas = Id(21) },
            new() { What = PlanChangeKind.Small, Sheet = Id(1), Name = "Ground floor" },
            new() { What = PlanChangeKind.Removed, Sheet = Id(3), Name = "Roof", PictureWas = Id(31) },
            new() { What = PlanChangeKind.Order },
        ]);

    [Fact]
    public void Nothing_Should_be_said_when_nothing_happened_and_no_plan_be_an_empty_one()
    {
        PlanChanges.Between(Before, PlanSheets.Parse(Before.ToJson())).ShouldBeEmpty();
        PlanChanges.Between(null, PlanSheets.Empty).ShouldBeEmpty();
        PlanChanges.Between(null, Before).Select(static c => c.What).ShouldBe([PlanChangeKind.Added, PlanChangeKind.Added, PlanChangeKind.Added]);
        PlanChanges.Between(Before, null).Select(static c => c.Name).ShouldBe(["Ground floor", "First floor", "Roof"]);
        // one that is gone is no new order of the others
        PlanChanges.Between(Before, Plan(Before.Sheets[0], Before.Sheets[2])).ShouldHaveSingleItem().What.ShouldBe(PlanChangeKind.Removed);
    }

    [Fact]
    public void Its_JSON_Should_be_the_page_s_whatever_the_settings_are()
        => JsonSerializer.Serialize(PlanChanges.Between(Plan(Sheet(1, "a", 11)), Plan(Sheet(1, "b", 11))), OddJson.Default.IReadOnlyListPlanChange).Replace(" ", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal)
            .ShouldBe($$"""[{"what":"renamed","sheet":"{{Id(1)}}","name":"b","was":"a"}]""");
}
