using System.Text.Json;

namespace Tarol.Plans.Tests;

/// <summary>When a place counts.</summary>
public sealed class PlaceCheckTests
{
    private static readonly Dictionary<string, JsonElement> Samples = JsonElement
        .Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "corpus", "place.json"))).GetProperty("place").EnumerateArray().ToDictionary(static s => s.GetProperty("name").GetString()!);

    public static TheoryData<string> Names => [.. Samples.Keys];

    [Fact]
    public void Every_sample_Should_be_there() => Samples.Count.ShouldBe(28);

    private static string? Text(JsonElement sample, string member) => sample.TryGetProperty(member, out var value) ? value.ToString() : null;

    [Theory, MemberData(nameof(Names))]
    public void A_place_Should_count_when_the_sample_says_so(string name)
    {
        var sample = Samples[name];
        var place = PlaceOnPlan.Parse(sample.GetProperty("place").GetRawText());
        PlanOf[] on = [.. sample.GetProperty("on").EnumerateArray().Select(static o => new PlanOf(o.GetProperty("of").GetGuid(), Text(o, "plan") is { } plan ? PlanSheets.Parse(plan) : null, Text(o, "kind")))];

        var todo = PlaceCheck.ToDo(place, on);

        (todo?.Code, todo?.Detail).ShouldBe((Text(sample, "says"), Text(sample, "detail")));
        PlaceCheck.Check(place, null, on).ShouldBe(todo);
        PlaceCheck.Check(place, place with { X = place.X + 1 }, on).ShouldBe(todo);
        PlaceCheck.Check(place, place with { }, on).ShouldBeNull();                       // what is there may stay
        PlaceCheck.Check(null, place, on).ShouldBeNull();                                 // and may go
    }

    [Fact]
    public void The_same_sheet_on_another_thing_Should_be_another_place()
    {
        // two trailers with the sheets of their model
        var sheets = Draw.Plan(Draw.Sheet(2, "Left", 3, 4000, 1000));
        var stored = new PlaceOnPlan(Draw.Id(1), Draw.SheetId(2), 10, 10);

        PlaceCheck.Check(stored with { Of = Draw.Id(8) }, stored, new PlanOf(Draw.Id(1), sheets)).ToInvalid("place")!.Errors.ShouldHaveSingleItem()
            .ShouldSatisfyAllConditions(e => e.Field.ShouldBe("place"), e => e.Code.ShouldBe("Place.NotHere"));
        PlaceCheck.Check(stored, null, new PlanOf(Draw.Id(1), sheets)).ToInvalid("place").ShouldBeNull();
    }

    [Fact]
    public void A_member_of_a_later_version_Should_be_refused_when_sent_and_not_when_stored()
    {
        var later = PlaceOnPlan.Parse($$"""{"of":"{{Draw.Id(1)}}","sheet":"{{Draw.Id(2)}}","x":1,"y":2,"area":[]}""");
        var on = new PlanOf(Draw.Id(1), Draw.Plan(Draw.Sheet(2, "Left", 3, 4000, 1000)));

        PlaceCheck.Check(later, null, on).ShouldBe(new PlanError("", "Place.UnknownMember", "area"));
        PlaceCheck.ToDo(later, on).ShouldBeNull();
        PlaceCheck.Check(PlaceOnPlan.Parse(later.ToJson()), later).ShouldBeNull();        // the page sends back what it was given
        PlaceCheck.Check(later with { X = 5 }, later, on).ShouldBeNull();                 // the server moves it: nobody sent the member
    }
}
