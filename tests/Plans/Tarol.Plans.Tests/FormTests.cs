using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Files;
using Tarol.Validations;

namespace Tarol.Plans.Tests;

/// <summary>The stored form of both types, and what a later or an earlier version of it does here.</summary>
public sealed class FormTests
{
    private static readonly Dictionary<string, JsonElement> Samples = JsonElement
        .Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "corpus", "form.json"))).GetProperty("form").EnumerateArray().ToDictionary(static s => s.GetProperty("name").GetString()!);

    public static TheoryData<string> Names => [.. Samples.Keys];

    [Fact]
    public void Every_sample_Should_be_there() => Samples.Count.ShouldBe(41);

    /// <summary>A plan or a place behind one way to read, write, validate and compare.</summary>
    private static (string Json, string? Unknown, object Value) Read(string type, string json)
    {
        object value = type == "plan" ? PlanSheets.Parse(json) : PlaceOnPlan.Parse(json);
        var errors = default(ValidationErrors);
        ((IValidatable)value).Validate(ref errors);
        var error = errors.ToInvalid()?.Errors.Single();
        error?.Code.ShouldBe(type == "plan" ? "Plan.UnknownMember" : "Place.UnknownMember");
        return (value is PlanSheets plan ? plan.ToJson() : ((PlaceOnPlan)value).ToJson(), error?.Detail, value);
    }

    [Theory, MemberData(nameof(Names))]
    public void The_form_Should_be_the_sample_s(string name)
    {
        var sample = Samples[name];
        var (type, json) = (sample.GetProperty("type").GetString()!, sample.GetProperty("in").GetString()!);
        if (sample.TryGetProperty("refused", out _))
        {
            Should.Throw<JsonException>(() => Read(type, json));
            if (type == "plan")
                PlanSheets.TryParse(json, out _).ShouldBeFalse();
            return;
        }

        var (written, unknown, value) = Read(type, json);

        written.ShouldBe(sample.GetProperty("out").GetString());
        unknown.ShouldBe(sample.TryGetProperty("unknown", out var path) ? path.GetString() : null);
        // what it reads from its own form is the same value: nothing of the later version is in it
        var again = Read(type, written);
        again.ShouldBe((written, null, value));
        again.Value.GetHashCode().ShouldBe(value.GetHashCode());
    }

    [Fact]
    public void The_application_s_settings_Should_change_nothing()
    {
        var page = new Page(Draw.Plan(Draw.Sheet(2, "Erdgeschoß", 3, 5826, 4120)), new PlaceOnPlan(Draw.Id(1), Draw.SheetId(2), 2310, 4120), null);

        var json = JsonSerializer.Serialize(page, OddJson.Default.Page);

        json.ShouldContain($"\"PLAN\": {page.Plan.ToJson()}");
        json.ShouldContain($"\"PLACE\": {page.Place!.ToJson()}");
        json.ShouldContain("\"OLD\": null");
        JsonSerializer.Deserialize(json, OddJson.Default.Page).ShouldBe(page);
        // these two names are the page's too, whatever the settings are
        JsonSerializer.Serialize(new PlanRules { Max = 12 }, OddJson.Default.PlanRules).Split().ShouldContain("\"max\":");
        JsonSerializer.Serialize(new PlanError("", "Place.SheetGone"), OddJson.Default.PlanError).Split().ShouldContain("\"code\":");
    }

    [Fact]
    public void Two_plans_Should_be_equal_when_their_form_is()
    {
        PlanSheets one = Draw.Plan(Draw.Sheet(2, " Ground floor", 3)), same = Draw.Plan(Draw.Sheet(2, "Ground floor ", 3)), other = Draw.Plan(Draw.Sheet(2, "Ground floor", 4));

        (one == same, one != other, one.Equals((object)same), one.GetHashCode() == same.GetHashCode()).ShouldBe((true, true, true, true));
        (one == null, null == one, (PlanSheets?)null == null).ShouldBe((false, false, true));
        one!.ToString().ShouldBe("PlanSheets { 1 }");                                      // a log doesn't say what a sheet is called
        PlanSheets.Empty.ShouldBe(Draw.Plan());
        var place = new PlaceOnPlan(Draw.Id(1), Draw.SheetId(2), 1, 2, "Trailer");
        PlaceOnPlan[] others = [place with { Of = Draw.Id(9) }, place with { Sheet = Draw.SheetId(9) }, place with { X = 9 }, place with { Y = 9 }, place with { Kind = null }];
        others.ShouldAllBe(p => p != place);
    }

    [Fact]
    public void A_plan_Should_name_its_files_once()
    {
        var plan = Draw.Plan(Draw.Sheet(1, "a", 11, small: 12), Draw.Sheet(2, "b", 11, small: 13), Draw.Sheet(3, "c", 14));

        plan.Files.ShouldBe([Draw.FileId(11), Draw.FileId(12), Draw.FileId(13), Draw.FileId(14)]);
        plan.Find(Draw.SheetId(2))!.Name.ShouldBe("b");
        plan.Find(Draw.SheetId(9)).ShouldBeNull();
    }

    [Fact]
    public void Code_that_makes_half_a_plan_Should_be_told()
    {
        PlanSheet[] wrong = [Draw.Sheet(1, "a", 2) with { Id = default }, Draw.Sheet(1, "a", 2) with { Name = null! }, Draw.Sheet(1, "a\ud800", 2), Draw.Sheet(1, "a", 2) with { Picture = null! },
            Draw.Sheet(1, "a", 2) with { Picture = new PlanPicture { Id = default } }, Draw.Sheet(1, "a", 2) with { Picture = new PlanPicture { Id = Draw.FileId(2), Small = default(Tarol.StronglyTypedId.Id<IFile>) } }, null!];
        foreach (var sheet in wrong)
            Should.Throw<ArgumentException>(() => PlanSheets.Create([sheet]));

        Should.Throw<JsonException>(() => PlanSheets.Parse("{\"sheets\":[],\"\ud800\":1}"));
        PlanSheets.TryParse(null, out _).ShouldBeFalse();
    }

    [Fact]
    public void A_later_member_s_name_Should_be_a_hint_and_never_half_a_character()
    {
        var errors = default(ValidationErrors);
        PlanSheets.Parse($$"""{"sheets":[],"{{new string('a', 59)}}\ud83d\ude9a{{new string('b', 5000)}}":1}""").Validate(ref errors);

        errors.ToInvalid()!.Errors.Single().Detail.ShouldBe(new string('a', 59));
    }
}

internal sealed record Page(PlanSheets Plan, PlaceOnPlan? Place, PlanSheets? Old);

/// <summary>An application that chose otherwise wherever System.Text.Json lets it choose.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseUpper, DefaultIgnoreCondition = JsonIgnoreCondition.Never, WriteIndented = true,
    NumberHandling = JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(Page)), JsonSerializable(typeof(PlanRules)), JsonSerializable(typeof(PlanError)), JsonSerializable(typeof(IReadOnlyList<PlanChange>))]
internal sealed partial class OddJson : JsonSerializerContext;
