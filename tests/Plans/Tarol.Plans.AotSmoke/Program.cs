using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Files;
using Tarol.Plans;
using Tarol.Plans.AotSmoke;
using Tarol.StronglyTypedId;

var failures = 0;

void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    if (!ok)
        failures++;
}

static JsonElement Samples(string list)
{
    using var stream = typeof(Page).Assembly.GetManifestResourceStream($"{list}.json")!;
    using var document = JsonDocument.Parse(stream);
    return document.RootElement.GetProperty(list).Clone();
}

static string? Form(JsonElement sample)
{
    try
    {
        var json = sample.GetProperty("in").GetString()!;
        return sample.GetProperty("type").GetString() == "plan" ? PlanSheets.Parse(json).ToJson() : PlaceOnPlan.Parse(json).ToJson();
    }
    catch (JsonException)
    {
        return null;
    }
}

static string? Member(JsonElement element, string name) => element.TryGetProperty(name, out var value) ? value.ToString() : null;

Check("running as native code", !RuntimeFeature.IsDynamicCodeSupported);

var form = Samples("form");
Check($"the form of {form.GetArrayLength()} samples", form.GetArrayLength() > 30 && form.EnumerateArray().All(static s => Form(s) == Member(s, "out")));

var places = Samples("place");
Check($"whether {places.GetArrayLength()} places count", places.GetArrayLength() > 15 && places.EnumerateArray().All(static s
    => PlaceCheck.ToDo(PlaceOnPlan.Parse(s.GetProperty("place").GetRawText()), [.. s.GetProperty("on").EnumerateArray().Select(static o
        => new PlanOf(o.GetProperty("of").GetGuid(), Member(o, "plan") is { } plan ? PlanSheets.Parse(plan) : null, Member(o, "kind")))])?.Code == Member(s, "says")));

var file = Id<IFile>.New();
var sent = PlanSheets.Create([new PlanSheet { Id = Id<PlanSheet>.New(), Name = "Ground floor", Picture = new PlanPicture { Id = file, Width = 1, Height = 1 } }]);
var check = PlanCheck.Check(new PlanRules(), sent, null, [new StoredFile(new FileRef(file, FileTypes.Png, 1_000, new string('0', 64)), new PictureSize(4_000, 3_000))]);
Check("a plan with the size of its file", check.Errors.Count == 0 && check.Plan.Sheets[0].Picture is { Width: 4_000, Height: 3_000, Depth: 7_500 });
Check("a refusal at its sheet", PlanCheck.Check(new PlanRules(), sent, null, []).Errors.ToInvalid("plan")!.Errors[0] is { Code: PlanErrors.PictureUnknownCode } error && error.Field == $"plan.{sent.Sheets[0].Id}");

var page = new Page(check.Plan, new PlaceOnPlan(Guid.CreateVersion7(), sent.Sheets[0].Id, 10, 20), PlanChanges.Between(null, check.Plan));
var json = JsonSerializer.Serialize(page, SmokeJson.Default.Page);
var read = JsonSerializer.Deserialize(json, SmokeJson.Default.Page)!;
Check("both in a view, with the application's settings around them", json.Contains($"\"PLAN\": {check.Plan.ToJson()}", StringComparison.Ordinal) && read.Plan == page.Plan && read.Place == page.Place);
Check("its history", read.Changes is [{ What: PlanChangeKind.Added, Name: "Ground floor" }] && json.Contains("\"what\": \"added\"", StringComparison.Ordinal));

Console.WriteLine(failures == 0 ? "all checks passed" : $"{failures} checks failed");
return failures;

namespace Tarol.Plans.AotSmoke
{
    /// <summary>What an application would send to its page.</summary>
    internal sealed record Page(PlanSheets Plan, PlaceOnPlan? Place, IReadOnlyList<PlanChange> Changes);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseUpper, WriteIndented = true)]
    [JsonSerializable(typeof(Page))]
    internal sealed partial class SmokeJson : JsonSerializerContext;
}
