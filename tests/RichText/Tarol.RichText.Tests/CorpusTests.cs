using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tarol.RichText.Tests;

/// <summary>
/// The samples in <c>corpus/</c>: what the package on the page and this one must both do. The files are the same in Tarol-Svelte;
/// a change of one belongs into both.
/// </summary>
public sealed class CorpusTests
{
    private static readonly Dictionary<string, JsonElement> Files = Directory
        .GetFiles(Path.Combine(AppContext.BaseDirectory, "corpus"), "*.json", SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(Path.Combine(AppContext.BaseDirectory, "corpus"), f).Replace('\\', '/'), f => JsonElement.Parse(File.ReadAllText(f)));

    public static IEnumerable<TheoryDataRow<string, string>> Form => Cases("form");
    public static IEnumerable<TheoryDataRow<string, string>> Check => Cases("check");
    public static IEnumerable<TheoryDataRow<string, string>> Words => Cases("words");
    public static IEnumerable<TheoryDataRow<string, string>> Compare => Cases("compare");

    internal static FormattedText Manual => FormattedText.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "corpus", "large", "manual-1500.json")));

    private static IEnumerable<TheoryDataRow<string, string>> Cases(string list)
        => from file in Files
           where file.Value.ValueKind == JsonValueKind.Object && file.Value.TryGetProperty(list, out _)
           from sample in file.Value.GetProperty(list).EnumerateArray()
           select new TheoryDataRow<string, string>(file.Key, sample.GetProperty("name").GetString()!);

    private static JsonElement Case(string file, string list, string name) => Files[file].GetProperty(list).EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);

    private static string? Text(JsonElement sample, string member)
        => sample.TryGetProperty(member, out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText() : null;

    /// <summary>A list somebody forgets to copy must not look like one without a mistake.</summary>
    [Fact]
    public void Every_sample_Should_be_there()
        => (Form.Count(), Check.Count(), Words.Count(), Compare.Count()).ShouldBe((34, 64, 15, 26));

    [Theory, MemberData(nameof(Form))]
    public void The_form_Should_be_the_sample_s(string file, string name)
    {
        var sample = Case(file, "form", name);
        var json = Text(sample, "in")!;
        if (sample.TryGetProperty("refused", out _))
        {
            Should.Throw<JsonException>(() => FormattedText.Parse(json));
            FormattedText.TryParse(json, out _).ShouldBeFalse();
            return;
        }

        var text = FormattedText.Parse(json);
        text.ToJson().ShouldBe(Text(sample, "out"));
        text.Mark().ShouldBe(Text(sample, "mark") ?? text.Mark());
        FormattedText.Parse(text.ToJson()).ToJson().ShouldBe(text.ToJson());           // normal stays normal
    }

    [Theory, MemberData(nameof(Check))]
    public void The_check_Should_find_what_the_sample_says(string file, string name)
    {
        var sample = Case(file, "check", name);
        var rules = JsonSerializer.Deserialize(Text(sample, "rules")!, OddJson.Default.TextRules)!;
        var stored = Text(sample, "stored") is { } json ? FormattedText.Parse(json) : null;
        var known = sample.TryGetProperty("known", out var ids) ? ids.EnumerateArray().Select(static t => Target(t.GetString()!)).ToHashSet() : [];
        var kinds = Text(sample, "kinds") == "none" ? TextKinds.None : Demo.Kinds;

        var errors = TextCheck.Check(rules, FormattedText.Parse(Text(sample, "text")!), stored, known, kinds);

        if (sample.TryGetProperty("count", out var count))
            errors.Count.ShouldBe(count.GetInt32());
        else
            errors.Select(static e => $"{e.Path} {e.Code} {e.Detail}").Order(StringComparer.Ordinal).ShouldBe(sample.GetProperty("errors").EnumerateArray()
                .Select(static e => $"{Text(e, "path")} {Text(e, "code")} {Text(e, "detail")}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_check_s_samples_Should_know_every_code()
        => Files.Values.Where(static f => f.ValueKind == JsonValueKind.Object && f.TryGetProperty("check", out _)).SelectMany(static f => f.GetProperty("check").EnumerateArray())
            .Where(static c => c.TryGetProperty("errors", out _)).SelectMany(static c => c.GetProperty("errors").EnumerateArray()).Select(static e => Text(e, "code")!).Distinct().Order(StringComparer.Ordinal)
            .ShouldBe(typeof(TextErrors).GetFields().Select(static f => (string)f.GetRawConstantValue()!).Order(StringComparer.Ordinal));

    [Theory, MemberData(nameof(Words))]
    public void The_words_Should_be_the_sample_s(string file, string name)
    {
        var sample = Case(file, "words", name);
        var text = FormattedText.Parse(Text(sample, "text")!);
        string? Name(TextTarget target) => sample.TryGetProperty("names", out var names) && names.TryGetProperty(target.Kind, out var kind) && kind.TryGetProperty(target.Id, out var known) ? known.GetString() : null;

        TextWords.Plain(text, Name).ShouldBe(Text(sample, "plain"));
        TextWords.Search(text).ShouldBe(Text(sample, "search"));
        TextWords.Markdown(text, Name).ShouldBe(Text(sample, "markdown"));
        TextWords.Numbers(text.Parts).ShouldBe(sample.GetProperty("numbers").EnumerateArray().Select(static n => n.GetInt32()));
        text.IsFilled.ShouldBe(sample.GetProperty("filled").GetBoolean());
        TextWords.Length(text).ShouldBe(sample.GetProperty("length").GetInt32());
    }

    [Theory, MemberData(nameof(Compare))]
    public void The_comparison_Should_be_the_sample_s_whatever_the_settings_are(string file, string name)
    {
        var sample = Case(file, "compare", name);
        var result = TextComparer.Compare(FormattedText.Parse(Text(sample, "before")!), FormattedText.Parse(Text(sample, "after")!));

        var json = JsonSerializer.Serialize(result, OddJson.Default.TextComparison);

        JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(Text(sample, "result")!)).ShouldBeTrue($"{json}\n{Text(sample, "result")}");
    }

    private static TextTarget Target(string written) => new(written[..written.IndexOf(':', StringComparison.Ordinal)], written[(written.IndexOf(':', StringComparison.Ordinal) + 1)..]);
}
