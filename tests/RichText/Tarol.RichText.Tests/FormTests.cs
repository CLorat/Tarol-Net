using System.Text.Json;
using Tarol.Validations;
using static Tarol.RichText.Tests.Write;

namespace Tarol.RichText.Tests;

/// <summary>What the shared samples can't say: the type in .NET, and its JSON among an application's.</summary>
public sealed class FormTests
{
    private const string NoBreak = "\u00a0";

    [Fact]
    public void A_text_Should_be_written_the_same_whatever_the_application_s_settings_are()
    {
        var text = Text(P("aaaaa1", $"a{NoBreak}b \U0001f6d2 <c> & 'd' ä"));
        var json = JsonSerializer.Serialize(new Holder(text, null, text.Parts[0], text.Parts[0].Runs![0]), OddJson.Default.Holder);

        json.ShouldContain($"\"TEXT\": {text.ToJson()}");
        json.ShouldContain($"{NoBreak}b \U0001f6d2 <c> & 'd' ä");                         // as JSON.stringify: no escape an encoder likes
        json.ShouldContain("\"NOTE\": null");
        var read = JsonSerializer.Deserialize(json, OddJson.Default.Holder)!;
        read.Text.ShouldBe(text);
        read.Note.ShouldBeNull();
        read.Part.ShouldBe(text.Parts[0]);
        read.Run.ShouldBe(text.Parts[0].Runs![0]);
    }

    [Theory]
    [InlineData("""{"TEXT":7}""")]
    [InlineData("""{"TEXT":{"v":1}}""")]
    [InlineData("""{"TEXT":{"v":1,"parts":[{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"\ud800"}]}]}}""")]
    [InlineData("""{"TEXT":{"v":1,"parts":[{"id":"aaaaa1","id":"aaaaa2","kind":"paragraph"}]}}""")]
    [InlineData("""{"TEXT":{"v":1,"parts":[{"id":"aaaaa1","kind":"paragraph","tone":1,"tone":2}]}}""")]
    [InlineData("""{"TEXT":{"v":99999999999,"parts":[]}}""")]
    public void What_is_no_text_Should_be_a_JsonException_and_nothing_else(string json)
        => Should.Throw<JsonException>(() => JsonSerializer.Deserialize(json, OddJson.Default.Holder));

    /// <summary>What <c>JSON.stringify</c> writes for the same value, so that page and server get one mark.</summary>
    [Theory]
    [InlineData("""{"B":1,"a":2,"Ä":3}""", """{"B":1,"a":2,"Ä":3}""")]
    [InlineData("""{"t":"\u0008\u000c\u0001\u007f\u2028\/"}""", "{\"t\":\"\\b\\f\\u0001\u007f\u2028/\"}")]
    [InlineData("""{"n":[0.00001,1E1,0.10,-0.0,-2.50]}""", """{"n":[0.00001,10,0.1,0,-2.5]}""")]
    [InlineData("""{"n":[1e-7,1e21]}""", """{"n":[1e-7,1e21]}""")]                       // no number both write the same: kept, and refused by the check
    public void Data_Should_be_written_as_the_page_writes_it(string data, string written)
        => Text($$"""{"id":"aaaaa1","kind":"demo.assets","alt":"x","data":{{data}}}""").ToJson().ShouldBe($$"""{"v":1,"parts":[{"id":"aaaaa1","kind":"demo.assets","alt":"x","data":{{written}}}]}""");

    [Theory]
    [InlineData("""{"v":1,"parts":[]} {}""")]
    [InlineData("""{"v":1,"parts":[]}]""")]
    [InlineData("")]
    [InlineData("null")]
    public void What_is_more_or_less_than_one_text_Should_not_be_read(string json) => FormattedText.TryParse(json, out _).ShouldBeFalse();

    [Fact]
    public void Another_order_other_blanks_and_empty_members_Should_be_the_same_text()
    {
        var a = FormattedText.Parse("""{"v":1,"parts":[{"id":"aaaaa1","kind":"demo.assets","alt":"x","data":{"b":1.50,"a":1e1}}]}""");
        var b = FormattedText.Parse("""{ "parts": [ { "data": { "a": 10, "b": 1.5 }, "style": null, "alt": "x", "kind": "demo.assets", "id": "aaaaa1" } ], "v": 1.0 }""");

        (a == b).ShouldBeTrue();
        a.GetHashCode().ShouldBe(b.GetHashCode());
        a.Parts[0].ShouldBe(b.Parts[0]);
        a.Parts[0].GetHashCode().ShouldBe(b.Parts[0].GetHashCode());
        a.Mark().ShouldBe(b.Mark());
        (a != Text(P("aaaaa1", "x"))).ShouldBeTrue();
        a.Equals(null).ShouldBeFalse();
    }

    [Fact]
    public void Two_records_in_the_same_look_Should_be_equal_part_by_part()
    {
        var one = Text(Table("aaaaa1", "ccccc1 ccccc2", Row("rrrrr1", "a", "b"))).Parts[0];
        var two = Text(Table("aaaaa1", "ccccc1 ccccc2", Row("rrrrr1", "a", "b"))).Parts[0];

        one.Columns![0].ShouldBe(two.Columns![0]);
        one.Rows![0].ShouldBe(two.Rows![0]);
        one.Rows[0].Cells[1].ShouldBe(two.Rows[0].Cells[1]);
        one.Rows[0].Cells[1].Lines[0].ShouldBe(two.Rows[0].Cells[1].Lines[0]);
        one.Rows[0].Cells[0].ShouldNotBe(two.Rows[0].Cells[1]);
        new[] { one.Columns[0], two.Columns[0] }.Distinct().Count().ShouldBe(1);
        new[] { one.Rows[0], two.Rows[0] }.Distinct().Count().ShouldBe(1);
        new[] { one.Rows[0].Cells[1], two.Rows[0].Cells[1] }.Distinct().Count().ShouldBe(1);
        new[] { one.Rows[0].Cells[1].Lines[0], two.Rows[0].Cells[1].Lines[0] }.Distinct().Count().ShouldBe(1);
        new[] { one.Rows[0].Cells[1].Lines[0].Runs[0], two.Rows[0].Cells[1].Lines[0].Runs[0] }.Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public void A_text_made_in_code_Should_get_the_ids_nobody_gave()
    {
        var text = FormattedText.Create(
        [
            new TextPart { Kind = TextPartKinds.Heading, Level = 1, Runs = [new TextRun { Text = "Goods " }, new TextRun { Text = "inwards" }] },
            new TextPart { Id = "mine01", Kind = TextPartKinds.Paragraph, Runs = [] },
            new TextPart
            {
                Kind = TextPartKinds.Table,
                Columns = [new TextColumn(), new TextColumn { Id = "ccccc2" }],
                Rows = [new TextRow { Cells = [new TextCell { Lines = [] }, new TextCell { Lines = [] }] }],
            },
        ]);

        TextCheck.Check(Full, text, null, Known).ShouldBeEmpty();
        text.Parts[0].Runs!.Count.ShouldBe(1);                                          // normal: neighbours that look alike are one
        text.Parts[1].Id.ShouldBe("mine01");
        text.Parts[2].Columns![1].Id.ShouldBe("ccccc2");
        text.Parts[2].Rows![0].Cells[0].Lines[0].Kind.ShouldBe(TextPartKinds.Paragraph);
        FormattedText.Parse(text.ToJson()).ShouldBe(text);
    }

    [Fact]
    public void The_caller_s_lists_Should_not_reach_into_a_text()
    {
        List<TextRun> runs = [new TextRun { Text = "a" }];
        List<TextPart> parts = [new TextPart { Id = "aaaaa1", Kind = TextPartKinds.Paragraph, Runs = runs }];
        var text = FormattedText.Create(parts);
        var json = text.ToJson();

        runs.Add(new TextRun { Text = "b", Bold = true });
        parts.Clear();

        text.Parts[0].Runs!.Count.ShouldBe(1);
        text.ToJson().ShouldBe(json);
        Should.Throw<NotSupportedException>(() => ((IList<TextPart>)text.Parts).Clear());
        Should.Throw<NotSupportedException>(() => ((IList<TextRun>)text.Parts[0].Runs!)[0] = new TextRun());
    }

    [Fact]
    public void The_lists_of_a_text_that_was_read_Should_not_be_changed_either()
    {
        var text = Text(Table("aaaaa1", "ccccc1", Row("rrrrr1", "a")));

        Should.Throw<NotSupportedException>(() => ((IList<TextPart>)text.Parts).Clear());
        Should.Throw<NotSupportedException>(() => ((IList<TextRow>)text.Parts[0].Rows!).Clear());
        Should.Throw<NotSupportedException>(() => ((IList<TextColumn>)text.Parts[0].Columns!).Clear());
        Should.Throw<NotSupportedException>(() => ((IList<TextCell>)text.Parts[0].Rows![0].Cells).Clear());
        Should.Throw<NotSupportedException>(() => ((IList<TextLine>)text.Parts[0].Rows![0].Cells[0].Lines).Clear());
    }

    [Fact]
    public void Other_parts_Should_keep_what_stands_beside_them()
    {
        var text = FormattedText.Parse("""{"v":1,"parts":[],"language":"de"}""").With([new TextPart { Id = "aaaaa1", Kind = TextPartKinds.Paragraph, Runs = [] }, new TextPart { Id = "aaaaa2", Kind = TextPartKinds.Paragraph, Runs = [new TextRun { Text = "x" }] }]);

        text.ToJson().ShouldBe("""{"v":1,"parts":[{"id":"aaaaa1","kind":"paragraph","runs":[]},{"id":"aaaaa2","kind":"paragraph","runs":[{"text":"x"}]}],"language":"de"}""");
    }

    [Fact]
    public void Wrong_parts_in_code_Should_be_an_ArgumentException()
    {
        Should.Throw<ArgumentException>(() => FormattedText.Create([null!]));
        Should.Throw<ArgumentException>(() => FormattedText.Create([new TextPart { Kind = TextPartKinds.Paragraph, Runs = [null!] }]));
        Should.Throw<ArgumentException>(() => FormattedText.Create([new TextPart { Kind = "demo.check", Runs = [], Data = JsonElement.Parse("7") }]));
        Should.Throw<ArgumentException>(() => FormattedText.Create([new TextPart { Kind = TextPartKinds.Paragraph, Runs = [], Unknown = new Dictionary<string, JsonElement> { ["kind"] = JsonElement.Parse("7") } }]));
    }

    /// <summary>JSON can't hold it, so the text that is stored would be another one than the text that was made.</summary>
    [Fact]
    public void Half_a_character_Should_not_get_into_a_text()
    {
        static TextPart Part(string text) => new() { Id = "aaaaa1", Kind = TextPartKinds.Paragraph, Runs = [new TextRun { Text = text }] };

        Should.Throw<ArgumentException>(() => FormattedText.Create([Part("a\ud800")])).Message.ShouldContain("half a character");
        Should.Throw<ArgumentException>(() => FormattedText.Empty.With([Part("\udc00b")]));
        Should.Throw<ArgumentException>(() => FormattedText.Create([Part("a") with { Alt = "\ud800" }]));
        Should.Throw<ArgumentException>(() => FormattedText.Create([Part("a") with { Unknown = new Dictionary<string, JsonElement> { ["\ud800"] = JsonElement.Parse("1") } }]));
        FormattedText.TryParse("{\"v\":1,\"parts\":[],\"x\":\"\ud800\"}", out _).ShouldBeFalse();       // as when it is written \ud800
        FormattedText.Create([Part("\ud83d\ude00")]).Parts[0].Runs![0].Text.ShouldBe("\ud83d\ude00");
    }

    /// <summary>Deeper, and a reader somewhere refuses what was stored. The limit is one for the whole text, wherever a value stands in it.</summary>
    [Theory]
    [InlineData("""{"v":1,"parts":[],"new":?}""", 2)]
    [InlineData("""{"v":2,"new":?}""", 2)]
    [InlineData("""{"v":1,"parts":[{"id":"aaaaa1","kind":"paragraph","runs":[],"new":?}]}""", 4)]
    [InlineData("""{"v":1,"parts":[{"id":"aaaaa1","kind":"demo.assets","data":{"new":?}}]}""", 5)]
    [InlineData("""{"v":1,"parts":[{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"a","new":?}]}]}""", 6)]
    [InlineData("""{"v":1,"parts":[{"id":"aaaaa1","kind":"table","columns":[{"id":"ccccc1","new":?}],"rows":[]}]}""", 6)]
    [InlineData("""{"v":1,"parts":[{"id":"aaaaa1","kind":"table","columns":[],"rows":[{"id":"rrrrr1","cells":[],"new":?}]}]}""", 6)]
    [InlineData("""{"v":1,"parts":[{"id":"aaaaa1","kind":"table","columns":[],"rows":[{"id":"rrrrr1","cells":[{"lines":[],"new":?}]}]}]}""", 8)]
    [InlineData("""{"v":1,"parts":[{"id":"aaaaa1","kind":"table","columns":[],"rows":[{"id":"rrrrr1","cells":[{"lines":[{"kind":"paragraph","runs":[],"new":?}]}]}]}]}""", 10)]
    [InlineData("""{"v":1,"parts":[{"id":"aaaaa1","kind":"table","columns":[],"rows":[{"id":"rrrrr1","cells":[{"lines":[{"kind":"paragraph","runs":[{"text":"a","new":?}]}]}]}]}]}""", 12)]
    public void A_text_Should_be_nested_24_deep_at_most(string json, int first)
    {
        string With(int lists) => json.Replace("?", new string('[', lists) + new string(']', lists), StringComparison.Ordinal);

        FormattedText.TryParse(With(24 - first + 1), out _).ShouldBeTrue();
        FormattedText.TryParse(With(24 - first + 2), out _).ShouldBeFalse();
    }

    [Fact]
    public void A_text_of_another_version_Should_be_kept_whole_and_never_be_changed()
    {
        const string json = """{"v":2,"parts":[{"id":7}],"blocks":[1.50,"x"]}""";
        var text = FormattedText.Parse(json);

        text.Version.ShouldBe(2);
        text.Parts.ShouldBeEmpty();
        text.IsFilled.ShouldBeTrue();                                                   // nobody may take it for an empty one
        FormattedText.Parse(text.ToJson()).ShouldBe(text);
        text.ToJson().ShouldContain("\"id\":7");
        Should.Throw<InvalidOperationException>(() => text.With([]));
        Errors(text).ShouldBe(["Text.Version 2"]);
    }

    [Fact]
    public void A_command_Should_refuse_only_what_no_stored_text_could_excuse()
    {
        Errors(FormattedText.Empty).ShouldBeEmpty();
        Errors(Text(P("aaaaa1", "bell \\u0007", ",\"color\":\"red\""))).ShouldBeEmpty();    // the check says it, with the part
        Errors(Text(P("aaaaa1", new string('x', TextLimits.MaxBytes + 1)))).ShouldBeEmpty();
        Errors(Text(P("aaaaa1", new string('x', TextLimits.MaxReadBytes - 73)))).ShouldBeEmpty();
        Errors(Text(P("aaaaa1", new string('x', TextLimits.MaxReadBytes)))).ShouldBe([$"Text.TooLarge {TextLimits.MaxReadBytes + 73}/400000"]);
    }

    [Fact]
    public void A_log_Should_not_hold_what_a_text_says()
    {
        var said = Text(P("aaaaa1", "confidential")).ToString();

        said.ShouldNotContain("confidential");
        said.ShouldStartWith("FormattedText { 1 parts, ");
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":" \n\u00a0\t"}]}""", false)]
    [InlineData("""{"id":"aaaaa1","kind":"table","columns":[{"id":"ccccc1"}],"rows":[{"id":"rrrrr1","cells":[{"lines":[]}]}]}""", false)]
    [InlineData("""{"id":"aaaaa1","kind":"image","image":"x"}""", true)]
    [InlineData("""{"id":"aaaaa1","kind":"paragraph","runs":[{"target":"asset","id":"x"}]}""", true)]
    [InlineData("""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"."}]}""", true)]
    public void A_text_of_blanks_Should_not_be_filled(string part, bool filled) => Text(part.Length == 0 ? [] : [part]).IsFilled.ShouldBe(filled);

    private static string[] Errors(FormattedText text)
    {
        var errors = default(ValidationErrors);
        text.Validate(ref errors);
        return [.. (errors.ToInvalid()?.Errors ?? []).Select(static e => $"{e.Code} {e.Detail}")];
    }
}
