using System.Text.Json;
using System.Text.Json.Nodes;
using Tarol.Files;

namespace Tarol.Plans.Tests;

/// <summary>
/// Plans and places nobody would send: the samples with members taken out, swapped, doubled and replaced by chance (always the same chance). Reading answers with a
/// value or a <see cref="JsonException"/>, and with a value nothing may ever throw.
/// </summary>
public sealed class FuzzTests
{
    private static readonly string[] Values = ["null", "true", "0", "-1", "2147483647", "-2147483648", "1e400", "1.5", "7.0", "\"\"", "\"x\"", "\"\\u0000\"", "\"\\ud800\"", "[]", "{}", "[{}]", "[null]", $"\"{Draw.Id(2)}\"", $"\"{Guid.Empty}\""];
    private static readonly string[] Members = ["id", "name", "picture", "width", "height", "small", "sheets", "of", "kind", "sheet", "x", "y", "lies"];

    private static List<string> Samples(string type) => [.. JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "corpus", "form.json"))).GetProperty("form").EnumerateArray()
        .Where(s => s.GetProperty("type").GetString() == type && s.TryGetProperty("out", out _)).Select(static s => s.GetProperty("in").GetString()!)];

    private static string Broken(List<string> samples, Random random)
    {
        var root = JsonNode.Parse(samples[random.Next(samples.Count)])!;
        for (var times = random.Next(1, 4); times > 0; times--)
        {
            List<JsonNode> all = [];
            Collect(root, all);
            switch (all[random.Next(all.Count)])
            {
                case JsonObject o when random.Next(4) == 0 && o.Count > 0:
                    o.Remove(o.ElementAt(random.Next(o.Count)).Key);
                    break;
                case JsonObject o:
                    o[Members[random.Next(Members.Length)]] = random.Next(4) == 0 ? all[random.Next(all.Count)].DeepClone() : "$" + random.Next(Values.Length);
                    break;
                case JsonArray { Count: > 0 } a:
                    a.Add(a[random.Next(a.Count)]?.DeepClone());
                    break;
            }
        }

        // values no JsonNode holds
        var json = root.ToJsonString();
        for (var i = Values.Length - 1; i >= 0; i--)
            json = json.Replace($"\"${i}\"", Values[i], StringComparison.Ordinal);
        return json;
    }

    private static void Collect(JsonNode? node, List<JsonNode> all)
    {
        if (node is JsonObject or JsonArray)
            all.Add(node);
        foreach (var child in node switch { JsonObject o => o.Select(static m => m.Value), JsonArray a => a, _ => [] })
            Collect(child, all);
    }

    [Fact]
    public void Nothing_that_can_be_read_Should_make_a_check_throw()
    {
        var random = new Random(20261231);
        List<string> plans = Samples("plan"), places = Samples("place");
        List<PlanSheets> read = [PlanSheets.Empty];
        var placed = 0;
        for (var round = 0; round < 6_000; round++)
        {
            var before = read[random.Next(read.Count)];
            if (PlanSheets.TryParse(Broken(plans, random), out var plan))
            {
                read.Add(plan);
                PlanSheets.Parse(plan.ToJson()).ShouldBe(plan);
                StoredFile[] files = [.. PlanCheck.NewFiles(plan, before).Select(id => new StoredFile(new FileRef(id, FileTypes.Png, random.Next(), ""), random.Next(4) == 0 ? null : new PictureSize(random.Next(1, int.MaxValue), random.Next(1, int.MaxValue))))];
                var check = PlanCheck.Check(new PlanRules(), plan, before, files);
                if (check.Errors.Count == 0)
                    PlanCheck.Check(new PlanRules(), check.Plan, check.Plan, []).ShouldSatisfyAllConditions(c => c.Errors.ShouldBeEmpty(), c => c.Plan.ShouldBe(check.Plan));
                _ = PlanChanges.Between(before, plan);
            }

            try
            {
                var place = PlaceOnPlan.Parse(Broken(places, random));
                placed++;
                PlaceOnPlan.Parse(place.ToJson()).ShouldBe(place);
                _ = PlaceCheck.Check(place, null, new PlanOf(Draw.Id(1), plan));
            }
            catch (JsonException)
            {
                // no place: said
            }
        }

        // or the test would say nothing
        read.Count.ShouldBeGreaterThan(1_500);
        placed.ShouldBeGreaterThan(1_500);
    }
}
