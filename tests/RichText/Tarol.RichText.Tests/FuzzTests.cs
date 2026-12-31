using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tarol.RichText.Tests;

/// <summary>
/// Texts nobody would write: the samples with members taken out, swapped, doubled and replaced by chance (always the same chance).
/// Reading answers with a text or a <see cref="JsonException"/>, and with a text nothing may ever throw: a stored one is there for good.
/// </summary>
public sealed class FuzzTests
{
    private const int Rounds = 6_000;

    private static readonly string[] Values = ["null", "true", "0", "-1", "7", "1e400", "1.5", "\"\"", "\"x\"", "\"\\u0000\"", "\"\\ud800\"", "\"paragraph\"", "\"table\"", "\"image\"", "\"demo.check\"", "\"demo.formula\"", "\"demo.assets\"", "[]", "{}", "[{}]", "[null]", "{\"a\":[1]}"];
    private static readonly string[] Members = ["id", "kind", "level", "start", "style", "runs", "image", "alt", "width", "columns", "head", "rows", "cells", "lines", "data", "text", "target", "inline", "bold", "italic", "link", "v", "parts", "new"];

    private static readonly List<string> Samples =
    [
        .. new[] { "check.json", "compare.json", "words.json" }
            .SelectMany(static f => JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "corpus", f))).EnumerateObject())
            .Where(static l => l.Value.ValueKind == JsonValueKind.Array)
            .SelectMany(static l => l.Value.EnumerateArray())
            .SelectMany(static c => new[] { "text", "before", "after" }.Where(m => c.TryGetProperty(m, out _)).Select(m => c.GetProperty(m)))
            .Select(static t => t.ValueKind == JsonValueKind.String ? t.GetString()! : t.GetRawText())
            .Where(static t => t.Length < 4_000),
    ];

    private static string Broken(Random random)
    {
        var node = JsonNode.Parse(Samples[random.Next(Samples.Count)])!;
        for (var times = random.Next(1, 4); times > 0; times--)
        {
            List<JsonNode> all = [];
            Collect(node, all);
            switch (all[random.Next(all.Count)])
            {
                case JsonObject o when random.Next(3) == 0 && o.Count > 0:
                    o.Remove(o.ElementAt(random.Next(o.Count)).Key);
                    break;
                case JsonObject o:
                    o[Members[random.Next(Members.Length)]] = random.Next(3) == 0 ? all[random.Next(all.Count)].DeepClone() : "$" + random.Next(Values.Length);
                    break;
                case JsonArray { Count: > 0 } a when random.Next(2) == 0:
                    a.Add(a[random.Next(a.Count)]?.DeepClone());
                    break;
                case JsonArray { Count: > 0 } a:
                    a.RemoveAt(random.Next(a.Count));
                    break;
            }
        }

        // values no JsonNode holds
        var json = node.ToJsonString();
        for (var i = Values.Length - 1; i >= 0; i--)
            json = json.Replace($"\"${i}\"", Values[i], StringComparison.Ordinal);
        return json;
    }

    private static void Collect(JsonNode node, List<JsonNode> all)
    {
        if (node is JsonValue)
            return;
        all.Add(node);
        foreach (var inner in node is JsonObject o ? o.Select(static m => m.Value) : (JsonArray)node)
            if (inner is not null)
                Collect(inner, all);
    }

    [Fact]
    public void Whatever_can_be_read_Should_be_checked_said_and_compared_without_an_exception()
    {
        var random = new Random(20261231);
        FormattedText? last = null;
        var read = 0;
        for (var i = 0; i < Rounds; i++)
        {
            var json = Broken(random);
            if (!FormattedText.TryParse(json, out var text))
                continue;
            read++;
            var normal = text.ToJson();
            FormattedText.Parse(normal).ToJson().ShouldBe(normal, json);
            _ = TextCheck.Check(Write.Full, text, last, Write.Known, Demo.Kinds);
            _ = TextCheck.ToDos(new TextRules(), text, Write.Known);
            TextCheck.Check(new TextRules(), text, text, new HashSet<TextTarget>()).ShouldBeEmpty();
            _ = TextWords.Plain(text) + TextWords.Search(text) + TextWords.Markdown(text) + TextWords.Length(text) + text.IsFilled;
            last ??= text;
            Explains(TextComparer.Compare(last, text), last, text);
            TextComparer.Compare(text, text).ShouldSatisfyAllConditions(c => c.Changed.ShouldBe(0, json), c => c.Rough.ShouldBeFalse());
            last = text;
        }

        read.ShouldBeGreaterThan(Rounds / 3);                                           // else this test would look at nothing
    }

    [Fact]
    public void A_text_the_check_accepts_Should_be_accepted_again_and_be_nothing_to_do()
    {
        var random = new Random(1);
        var accepted = 0;
        for (var i = 0; i < Rounds; i++)
        {
            if (!FormattedText.TryParse(Broken(random), out var text) || TextCheck.Check(Write.Full, text, null, Write.Known, Demo.Kinds).Count > 0)
                continue;
            accepted++;
            TextCheck.ToDos(Write.Full, FormattedText.Parse(text.ToJson()), Write.Known, Demo.Kinds).ShouldBeEmpty();
            TextCheck.Check(new TextRules(), text, text, new HashSet<TextTarget>()).ShouldBeEmpty();
        }

        accepted.ShouldBeGreaterThan(50);
    }

    /// <summary>The largest texts, all different: no limit of ours lets a request take a core for long. The bound is wide, for a busy machine.</summary>
    [Fact]
    public void The_largest_text_Should_be_checked_and_compared_in_no_time()
    {
        var manual = CorpusTests.Manual;
        var other = FormattedText.Parse(manual.ToJson().Replace("the", "a", StringComparison.Ordinal).Replace("\"id\":\"p", "\"id\":\"q", StringComparison.Ordinal));
        var watch = Stopwatch.StartNew();

        _ = TextCheck.Check(Write.Full, other, manual, Write.Known);
        Explains(TextComparer.Compare(manual, other), manual, other);

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3));
    }

    /// <summary>Two texts the check accepts whose parts share all their words and nothing else: each new part is compared with each old one.</summary>
    [Theory]
    [InlineData(200, 310, 200, 310)]                                                    // as many pairs as are looked at, as many words as fit
    [InlineData(1_500, 1, 17, 3_844)]                                                   // small ones against large ones
    [InlineData(17, 3_844, 1_500, 1)]
    public void Many_words_that_are_the_same_Should_be_paired_in_no_time(int before, int wordsBefore, int after, int wordsAfter)
    {
        const string letters = "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        string[] all = [.. letters.SelectMany(static a => letters.Select(b => $"{a}{b}"))];
        string Part(string id, int words, int from) => Write.P(id, string.Join(' ', Enumerable.Range(from, words).Select(i => all[i % all.Length])));
        FormattedText old = Write.Text([.. Enumerable.Range(0, before).Select(i => Part($"a{i:00000}", wordsBefore, i))]), now = Write.Text([.. Enumerable.Range(0, after).Select(i => Part($"b{i:00000}", wordsAfter, i * 5))]);
        TextCheck.Check(Write.Full, now, old, Write.Known).ShouldBeEmpty();
        TextCheck.Check(Write.Full, old, null, Write.Known).ShouldBeEmpty();
        TextComparer.Compare(old, now).Parts.Count.ShouldBeGreaterThan(0);                // compiled now

        var least = TimeSpan.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            var watch = Stopwatch.StartNew();
            _ = TextComparer.Compare(old, now);
            least = watch.Elapsed < least ? watch.Elapsed : least;
        }

        least.ShouldBeLessThan(TimeSpan.FromSeconds(1));
    }

    /// <summary>Taking the changes as they are said gives both texts back: nothing is left out, nothing invented.</summary>
    private static void Explains(TextComparison comparison, FormattedText before, FormattedText after)
    {
        comparison.Parts.Where(static p => p.After is not null).Select(static p => p.After!).ShouldBe(after.Parts);
        comparison.Parts.Where(static p => p.Op != TextChange.Added).Select(static p => Bare(p.Op == TextChange.Same ? p.After! : p.Before!)).Order(StringComparer.Ordinal)
            .ShouldBe(before.Parts.Select(Bare).Order(StringComparer.Ordinal));
        foreach (var part in comparison.Parts.Where(static p => p.Op == TextChange.Changed))
        {
            (part.What is { Count: > 0 } || (part.Words ?? []).Any(static w => w.Op != TextChange.Same) || (part.Rows ?? []).Any(static r => r.Op != TextChange.Same)).ShouldBeTrue();
            if (part.Words is null)
                continue;
            Said(part.Words, TextChange.Removed).ShouldBe(Said(part.After!.Runs!));
            Said(part.Words, TextChange.Added).ShouldBe(Said(part.Before!.Runs!));
        }

        static string Said(IEnumerable<object> all, TextChange? without = null)
            => string.Concat(all.Select(x => x is TextRunChange c ? c.Op == without ? "" : Word(c.Run) : Word((TextRun)x)));
        static string Word(TextRun run) => run.Text ?? $"{run.Target}{run.Id}{run.Inline}{run.Data}{run.Alt}";
        static string Bare(TextPart part) => TextJsonWriter.Of(part with
        {
            Id = "",
            Columns = part.Columns?.Select(static c => c with { Id = "" }).ToList(),
            Rows = part.Rows?.Select(static r => r with { Id = "" }).ToList(),
        });
    }
}
