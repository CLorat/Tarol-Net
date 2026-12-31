using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Tarol.RichText;
using Tarol.RichText.AotSmoke;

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

static FormattedText Text(JsonElement sample, string member) => FormattedText.Parse(sample.GetProperty(member).GetRawText());

Check("running as native code", !RuntimeFeature.IsDynamicCodeSupported);

var form = Samples("form");
Check($"the form of {form.GetArrayLength()} samples", form.GetArrayLength() > 30 && form.EnumerateArray().All(static s
    => FormattedText.TryParse(s.GetProperty("in").GetString(), out var text) ? text.ToJson() == s.GetProperty("out").GetString() : s.TryGetProperty("refused", out _)));

var compare = Samples("compare");
Check($"the comparison of {compare.GetArrayLength()} samples, in an application's JSON", compare.GetArrayLength() > 20 && compare.EnumerateArray().All(static s
    => JsonNode.DeepEquals(JsonNode.Parse(JsonSerializer.Serialize(TextComparer.Compare(Text(s, "before"), Text(s, "after")), SmokeJson.Default.TextComparison)), JsonNode.Parse(s.GetProperty("result").GetRawText()))));

var made = FormattedText.Create(
[
    new TextPart { Kind = TextPartKinds.Heading, Level = 1, Runs = [new TextRun { Text = "Goods\u00a0inwards \U0001f69a" }] },
    new TextPart { Kind = "smoke.tick", Level = 1, Runs = [new TextRun { Text = "sealed" }], Alt = "[x]", Data = JsonElement.Parse("""{"done":true}""") },
]);
var page = new Page(made, null, new TextRules { Headings = [1], Blocks = ["smoke.tick"] });
var json = JsonSerializer.Serialize(page, SmokeJson.Default.Page);
Check("a text in a view, with the application's settings around it", json.Contains($"\"TEXT\": {made.ToJson()}", StringComparison.Ordinal) && JsonSerializer.Deserialize(json, SmokeJson.Default.Page) == page);

var kinds = new TextKinds(new Tick());
var none = new HashSet<TextTarget>();
Check("a text its rules allow", TextCheck.Check(page.Rules, made, null, none, kinds).Count == 0);
Check("a kind nobody registered", TextCheck.Check(page.Rules, made, null, none) is [{ Code: TextErrors.UnknownKindCode }]);
Check("a refusal at its part", TextCheck.Check(new TextRules(), made, null, none, kinds).ToInvalid("text")!.Errors[0] is { Code: TextErrors.NotAllowedCode, Detail: "heading 1" } error && error.Field == $"text.{made.Parts[0].Id}");
Check("its words", TextWords.Plain(made) == "Goods\u00a0inwards \U0001f69a\n[x] sealed" && TextWords.Markdown(made).StartsWith("# Goods", StringComparison.Ordinal));

Console.WriteLine(failures == 0 ? "all checks passed" : $"{failures} checks failed");
return failures;

namespace Tarol.RichText.AotSmoke
{
    /// <summary>What an application would send to its page.</summary>
    internal sealed record Page(FormattedText Text, FormattedText? Note, TextRules Rules);

    internal sealed class Tick() : TextKind("smoke.tick", TextKindPlace.Line)
    {
        public override string? AltOf(JsonElement data) => data.TryGetProperty("done", out _) ? "[x]" : "[ ]";
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseUpper, WriteIndented = true)]
    [JsonSerializable(typeof(Page)), JsonSerializable(typeof(TextComparison))]
    internal sealed partial class SmokeJson : JsonSerializerContext;
}
