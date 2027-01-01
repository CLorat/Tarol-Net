using System.Text.Json;
using Tarol.Results;
using static Tarol.RichText.Tests.Write;

namespace Tarol.RichText.Tests;

/// <summary>What there is may stay, and what a new part may not: the cases of the design's list that concern the server.</summary>
public sealed class CheckTests
{
    private static readonly TextRules Plain = new();
    private static readonly IReadOnlySet<TextTarget> Nothing = new HashSet<TextTarget>();

    [Fact]
    public void An_unchanged_part_that_is_not_allowed_any_more_Should_be_saved_and_a_new_one_refused()
    {
        const string heading = """{"id":"aaaaa1","kind":"heading","level":3,"runs":[{"text":"Old"}]}""";

        TextCheck.Check(Plain, Text(heading, P("aaaaa2", "new")), Text(heading), Nothing).ShouldBeEmpty();
        TextCheck.Check(Plain, Text(heading.Replace("Old", "Changed", StringComparison.Ordinal)), Text(heading), Nothing).ShouldBeEmpty();
        TextCheck.Check(Plain, Text(heading), null, Nothing).Said().ShouldBe(["aaaaa1 Text.NotAllowed heading 3"]);
        TextCheck.Check(Plain, Text(heading, heading.Replace("aaaaa1", "aaaaa2", StringComparison.Ordinal)), Text(heading), Nothing).Said().ShouldBe(["aaaaa2 Text.NotAllowed heading 3"]);
        TextCheck.ToDos(Plain, Text(heading), Nothing).Said().ShouldBe(["aaaaa1 Text.NotAllowed heading 3"]);
    }

    [Fact]
    public void A_changed_table_Should_keep_its_rows_and_a_second_one_be_refused()
    {
        var table = Table("aaaaa1", "ccccc1", Row("rrrrr1", "a"), Row("rrrrr2", Line("b", ""","level":1""", "bullet")));
        var stored = Text(table);
        var larger = Table("aaaaa1", "ccccc1", Row("rrrrr1", "a"), Row("rrrrr2", Line("b", ""","level":1""", "bullet")), Row("rrrrr3", Line("c", ""","level":1""", "number")));

        TextCheck.Check(Plain, Text(larger), stored, Nothing).ShouldBeEmpty();
        TextCheck.Check(Plain, Text(table, Table("aaaaa2", "ccccc1", Row("rrrrr1", "a"))), stored, Nothing).Said().ShouldBe(["aaaaa2 Text.NotAllowed table"]);
        // the same table without a list of its own gets none
        TextCheck.Check(Plain, Text(Table("aaaaa1", "ccccc1", Row("rrrrr1", Line("a", ""","level":1""", "bullet")))), Text(Table("aaaaa1", "ccccc1", Row("rrrrr1", "a"))), Nothing)
            .Said().ShouldBe(["aaaaa1/rrrrr1/ccccc1 Text.NotAllowed bullet"]);
    }

    [Fact]
    public void A_target_and_a_picture_the_writer_may_not_see_Should_be_refused_like_ones_that_are_not_there()
    {
        static FormattedText To(TextTarget target) => Text(target.Kind == TextTarget.Image
            ? Image("aaaaa1", target.Id)
            : $$"""{"id":"aaaaa1","kind":"paragraph","runs":[{"target":"{{target.Kind}}","id":"{{target.Id}}"}]}""");

        TextCheck.Check(Full, To(Asset), null, Known).ShouldBeEmpty();
        TextCheck.Check(Full, To(Gone), null, Known).Said().ShouldBe([$"aaaaa1 Text.TargetUnknown {Gone}"]);
        TextCheck.Check(Full, To(Picture), null, Known).ShouldBeEmpty();
        TextCheck.Check(Full, To(Picture), null, Nothing).Said().ShouldBe([$"aaaaa1 Text.ImageUnknown {Picture.Id}"]);
        // what the stored text leads to is asked by nobody, and stays, wherever it goes in the text
        TextCheck.NewTargets(To(Gone), To(Gone)).ShouldBeEmpty();
        TextCheck.Check(Full, Text(P("aaaaa1", "x"), $$"""{"id":"aaaaa2","kind":"paragraph","runs":[{"target":"asset","id":"{{Gone.Id}}"}]}"""), To(Gone), Nothing).ShouldBeEmpty();
    }

    /// <summary>A list of what is to do is shown to a writer who may not see everything: it must not say which of two hidden things still exists.</summary>
    [Fact]
    public void What_is_to_do_Should_say_the_same_of_a_target_that_is_gone_and_of_one_that_is_hidden()
    {
        var stored = Text($$"""{"id":"aaaaa1","kind":"paragraph","runs":[{"target":"asset","id":"hidden"},{"target":"asset","id":"gone"},{"target":"asset","id":"{{Asset.Id}}"}]}""");

        TextCheck.ToDos(Full, stored, Known).Said().ShouldBe(["aaaaa1 Text.TargetUnknown asset:hidden", "aaaaa1 Text.TargetUnknown asset:gone"]);
    }

    [Fact]
    public void A_wrong_level_nobody_checked_Should_stay_until_something_above_it_changes()
    {
        // an import stored it: who corrects another part isn't stopped by it
        static string Item(string id, int level) => $$"""{"id":"{{id}}","kind":"bullet","level":{{level}},"runs":[{"text":"x"}]}""";
        var stored = Text(Item("aaaaa1", 3), P("aaaaa2", "old"), Item("aaaaa3", 2));

        TextCheck.Check(Full, Text(Item("aaaaa1", 3), P("aaaaa2", "new"), Item("aaaaa3", 2)), stored, Known).ShouldBeEmpty();
        TextCheck.Check(Full, Text(P("aaaaa2", "old"), Item("aaaaa3", 2)), stored, Known).ShouldBeEmpty();
        TextCheck.Check(Full, Text(Item("aaaaa1", 3), Item("aaaaa3", 2)), stored, Known).ShouldBeEmpty();      // fits now
        TextCheck.Check(Full, Text(Item("aaaaa3", 2), Item("aaaaa1", 3), P("aaaaa2", "old")), stored, Known).ShouldBeEmpty();
        TextCheck.Check(Full, Text(P("bbbbb1", "new"), Item("aaaaa1", 3)), stored, Known).ShouldBeEmpty();
        TextCheck.Check(Full, Text(Item("bbbbb1", 1), Item("aaaaa1", 3)), stored, Known).Said().ShouldBe(["aaaaa1 Text.Level 1..2"]);
        TextCheck.ToDos(Full, stored, Known).Said().ShouldBe(["aaaaa1 Text.Level 1..1", "aaaaa3 Text.Level 1..1"]);
    }

    [Fact]
    public void A_part_nobody_here_knows_Should_keep_its_level_under_another_part()
    {
        const string newer = """{"id":"aaaaa2","kind":"callout","level":9,"tone":"stop"}""";

        TextCheck.Check(Full, Text("""{"id":"aaaaa1","kind":"bullet","level":1,"runs":[{"text":"x"}]}""", newer), Text(P("aaaaa1", "x"), newer), Known).ShouldBeEmpty();
    }

    [Fact]
    public void New_targets_Should_be_those_of_runs_pictures_cells_and_own_kinds()
    {
        var text = Text(
            Image("aaaaa1", "file-1"),
            Table("aaaaa2", "ccccc1", Row("rrrrr1", """{"kind":"paragraph","runs":[{"target":"person","id":"p-1"}]}""")),
            """{"id":"aaaaa3","kind":"demo.assets","alt":"x","data":{"type":"t","near":"a-1"}}""",
            """{"id":"aaaaa4","kind":"demo.assets","alt":"x","data":{"near":7}}""");

        TextCheck.NewTargets(text, null, Demo.Kinds).ShouldBe([new("image", "file-1"), new("person", "p-1"), new("asset", "a-1")], ignoreOrder: true);
        TextCheck.NewTargets(text, null).ShouldBe([new("image", "file-1"), new("person", "p-1")], ignoreOrder: true);
        TextCheck.NewTargets(text, Text(Image("bbbbb1", "file-1")), Demo.Kinds).ShouldBe([new("person", "p-1"), new("asset", "a-1")], ignoreOrder: true);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("data:text/html,x")]
    [InlineData("https://bank.example@evil.example")]
    [InlineData("//evil.example")]
    [InlineData("https://exa mple.com")]
    [InlineData("https://example.com\\n")]
    [InlineData("https://example.com/<b>")]
    [InlineData("https://example.com/\\u202e")]
    [InlineData("https://")]
    [InlineData("mailto:nobody")]
    public void A_page_that_lies_Should_not_get_its_address_into_a_text(string address)
        => TextCheck.Check(Full, Text($$"""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"x","link":"{{address}}"}]}"""), null, Known).ShouldHaveSingleItem().Code.ShouldBe(TextErrors.AddressCode);

    [Theory]
    [InlineData("\\u0000", "U+0000")]
    [InlineData("\\u202e", "U+202E")]
    [InlineData("\\u2066", "U+2066")]
    [InlineData("\\u200b", "U+200B")]
    [InlineData("\\u00ad", "U+00AD")]
    [InlineData("\\ufeff", "U+FEFF")]
    [InlineData("\\u2028", "U+2028")]
    [InlineData("\\udb40\\udc41", "U+E0041")]
    [InlineData("\\udb40\\udd00", "U+E0100")]
    [InlineData("\\u115f", "U+115F")]
    [InlineData("\\u3164", "U+3164")]
    [InlineData("\\u2800", "U+2800")]
    [InlineData("\\uffff", "U+FFFF")]
    [InlineData("\\ud83f\\udffe", "U+1FFFE")]
    [InlineData("e\\u200de", "U+200D")]
    [InlineData("\\ufe0f", "U+FE0F")]
    public void What_nobody_can_see_Should_be_refused(string character, string said)
        => TextCheck.Check(Full, Text(P("aaaaa1", $"a{character}b")), null, Known).Said().ShouldBe([$"aaaaa1 Text.Character {said}"]);

    [Theory]
    [InlineData("\\n\\t")]
    [InlineData("\\u00a0\\u202f")]
    [InlineData("\\ud83d\\udc69\\u200d\\ud83d\\udd27")]                                      // a mechanic: joined
    [InlineData("1\\ufe0f\\u20e3")]
    [InlineData("\\u2764\\ufe0f")]
    [InlineData("\\u0646\\u0645\\u06cc\\u200c\\u062e\\u0648\\u0627\\u0647\\u0645")]          // Persian: a joiner between letters says something
    public void What_languages_and_pictures_need_Should_stay(string characters)
        => TextCheck.Check(Full, Text(P("aaaaa1", $"a {characters} b")), null, Known).ShouldBeEmpty();

    [Fact]
    public void An_address_Should_be_no_longer_than_its_limit()
    {
        static FormattedText To(int length) => Text($$"""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"x","link":"{{"https://example.com/".PadRight(length, 'a')}}"}]}""");

        TextCheck.Check(Full, To(TextLimits.MaxAddress), null, Known).ShouldBeEmpty();
        TextCheck.Check(Full, To(TextLimits.MaxAddress + 1), null, Known).ShouldHaveSingleItem().Code.ShouldBe(TextErrors.AddressCode);
    }

    [Theory]
    [InlineData("""{"id":"aaaaa1","kind":"image","image":"../secret"}""", "Text.Shape image")]
    [InlineData("""{"id":"aaaaa1","kind":"demo.assets","alt":"x","data":{"type":"t"},"runs":[]}""", "Text.Shape demo.assets")]
    [InlineData("""{"id":"aaaaa1","kind":"image","image":"0197a000-0000-7000-8000-0000000000aa","alt":"a\nb"}""", "Text.Character U+000A")]
    [InlineData("""{"id":"aaaaa1","kind":"demo.assets","alt":"x","data":{"type":"t","a\u200bb":1}}""", "Text.Data text")]
    [InlineData("""{"id":"aaaaa1","kind":"demo.assets","alt":"x","data":{"type":1e-7}}""", "Text.Data number")]
    [InlineData("""{"id":"aaaaa1","kind":"paragraph","runs":[{"target":"image","id":"0197a000-0000-7000-8000-0000000000aa"}]}""", "Text.Shape run")]
    [InlineData("""{"id":"aaaaa1","kind":"paragraph","runs":[{"bold":true}]}""", "Text.Shape run")]
    public void A_part_of_another_shape_Should_be_refused(string part, string said)
        => TextCheck.Check(Full with { Targets = ["asset", "image"] }, Text(part), null, Known, Demo.Kinds).Said().ShouldBe([$"aaaaa1 {said}"]);

    [Fact]
    public void A_cell_s_styles_Should_be_the_field_s()
    {
        var text = Text(Table("aaaaa1", "ccccc1", Row("rrrrr1", Line("a", ",\"style\":\"loud\""))));

        TextCheck.Check(Full, text, null, Known).Said().ShouldBe(["aaaaa1/rrrrr1/ccccc1 Text.StyleNotAllowed loud"]);
        TextCheck.Check(Full, Text(Table("aaaaa1", "ccccc1", Row("rrrrr1", Line("b", ",\"style\":\"loud\"")))), text, Known).ShouldBeEmpty();
    }

    [Fact]
    public void Everything_a_changed_part_had_Should_stay_when_the_rules_allow_nothing_any_more()
    {
        const string before = """
            {"id":"aaaaa1","kind":"paragraph","style":"note","runs":[{"text":"a","bold":true},{"text":"b","italic":true,"link":"https://example.com"},{"text":"c","style":"term"},
             {"target":"asset","id":"0197a000-0000-7000-8000-000000000001"},{"inline":"demo.formula","data":{"source":"a+b"},"alt":"a+b"}]}
            """;
        var stored = Text(before);
        TextCheck.Check(Full, stored, null, Known, Demo.Kinds).ShouldBeEmpty();

        TextCheck.Check(new TextRules(), Text(before.Replace("\"a\"", "\"changed\"", StringComparison.Ordinal)), stored, Nothing, Demo.Kinds).ShouldBeEmpty();
        TextCheck.ToDos(new TextRules(), stored, Known, Demo.Kinds).Said().ShouldBe(
        [
            "aaaaa1 Text.StyleNotAllowed note", "aaaaa1 Text.NotAllowed bold", "aaaaa1 Text.NotAllowed italic", "aaaaa1 Text.NotAllowed link", "aaaaa1 Text.StyleNotAllowed term",
            "aaaaa1 Text.NotAllowed asset", "aaaaa1 Text.NotAllowed demo.formula",
        ]);
    }

    [Fact]
    public void A_text_with_more_pictures_than_the_limit_Should_get_no_more_and_may_get_fewer()
    {
        static FormattedText Pictures(int count) => Text([.. Enumerable.Range(0, count).Select(static i => Image($"aaaa{i:00}", Picture.Id))]);

        TextCheck.Check(Full, Pictures(51), Pictures(52), Known).ShouldBeEmpty();
        TextCheck.Check(Full, Pictures(53), Pictures(52), Known).Said().ShouldBe([" Text.TooManyImages 53/50"]);
    }

    [Fact]
    public void An_unknown_member_on_any_level_Should_stay_and_its_part_never_be_changed()
    {
        string[] parts =
        [
            """{"id":"aaaaa1","kind":"paragraph","align":"left","runs":[{"text":"x"}]}""",
            """{"id":"aaaaa2","kind":"paragraph","runs":[{"text":"x","shade":1}]}""",
            """{"id":"aaaaa3","kind":"table","columns":[{"id":"ccccc1","width":3}],"rows":[{"id":"rrrrr1","cells":[{"lines":[{"kind":"paragraph","runs":[{"text":"x"}]}]}]}]}""",
            """{"id":"aaaaa4","kind":"table","columns":[{"id":"ccccc1"}],"rows":[{"id":"rrrrr1","tall":true,"cells":[{"lines":[{"kind":"paragraph","runs":[{"text":"x"}]}]}]}]}""",
            """{"id":"aaaaa5","kind":"table","columns":[{"id":"ccccc1"}],"rows":[{"id":"rrrrr1","cells":[{"span":2,"lines":[{"kind":"paragraph","runs":[{"text":"x"}]}]}]}]}""",
            """{"id":"aaaaa6","kind":"table","columns":[{"id":"ccccc1"}],"rows":[{"id":"rrrrr1","cells":[{"lines":[{"kind":"paragraph","mark":0,"runs":[{"text":"x"}]}]}]}]}""",
            """{"id":"aaaaa7","kind":"callout","tone":"stop"}""",
            """{"id":"aaaaa8","kind":"paragraph","runs":[{"text":"x"},{"requirement":"iso"}]}""",
            """{"id":"aaaaa9","kind":"paragraph","runs":[{"text":"x"},{"bold":true}]}""",
        ];
        var stored = Text(parts);

        for (var i = 0; i < parts.Length; i++)
        {
            string[] moved = [parts[i], .. parts.Where((_, at) => at != i)];
            TextCheck.Check(Full, Text([.. moved, P("bbbbb1", "new")]), stored, Known).ShouldBeEmpty(parts[i]);
            var changed = parts.ToArray();
            changed[i] = i == 6 ? changed[i].Replace("stop", "go", StringComparison.Ordinal) : changed[i].Replace("\"x\"", "\"y\"", StringComparison.Ordinal);
            TextCheck.Check(Full, Text(changed), stored, Known).Said().ShouldBe([$"aaaaa{i + 1} Text.NewerPart"], parts[i]);
            TextCheck.Check(Full, Text(parts[i]), null, Known).ShouldNotBeEmpty(parts[i]);
        }
    }

    [Fact]
    public void A_stored_text_of_another_version_Should_never_be_overwritten()
    {
        var newer = FormattedText.Parse("""{"v":2,"parts":[]}""");

        TextCheck.Check(Full, Text(P("aaaaa1", "x")), newer, Known).Said().ShouldBe([" Text.Version 2"]);
        TextCheck.Check(Full, newer, null, Known).Said().ShouldBe([" Text.Version 2"]);
        TextCheck.Check(Full, newer, newer, Known).ShouldBeEmpty();
    }

    [Fact]
    public void An_own_kind_nobody_registers_any_more_Should_stay_and_not_be_written_anew()
    {
        const string check = """{"id":"aaaaa1","kind":"demo.check","runs":[{"text":"a"}],"alt":"[ ]"}""";

        TextCheck.Check(Full, Text(check), null, Known, Demo.Kinds).ShouldBeEmpty();
        TextCheck.Check(Full, Text(P("aaaaa2", "x"), check), Text(check), Known).ShouldBeEmpty();
        TextCheck.Check(Full, Text(check), null, Known).Said().ShouldBe(["aaaaa1 Text.UnknownKind demo.check"]);
        TextCheck.Check(Full, Text(check.Replace("[ ]", "[x]", StringComparison.Ordinal)), Text(check), Known).Said().ShouldBe(["aaaaa1 Text.NewerPart"]);
    }

    [Fact]
    public void The_order_of_an_own_kind_s_data_Should_change_nothing()
    {
        const string a = """{"id":"aaaaa1","kind":"demo.assets","alt":"x","data":{"near":"a-1","type":"t"}}""", b = """{"id":"aaaaa1","kind":"demo.assets","alt":"x","data":{"type":"t","near":"a-1"}}""";

        TextCheck.Check(Plain, Text(b), Text(a), Nothing, Demo.Kinds).ShouldBeEmpty();
    }

    [Fact]
    public void Errors_Should_stand_at_their_part_in_the_member()
    {
        var errors = TextCheck.Check(Full, Text(P("aaaaa1", "\\u0007"), Table("aaaaa2", "ccccc1", Row("rrrrr1", "\\u0007"))), null, Known);

        errors.ToInvalid("text")!.Errors.ShouldBe([new FieldError("text.aaaaa1", "Text.Character", "U+0007"), new FieldError("text.aaaaa2/rrrrr1/ccccc1", "Text.Character", "U+0007")]);
        TextCheck.Check(Full, FormattedText.Parse("""{"v":3}"""), null, Known).ToInvalid("text")!.Errors[0].Field.ShouldBe("text");
        TextCheck.Check(Full, FormattedText.Empty, null, Known).ToInvalid("text").ShouldBeNull();
    }

    [Fact]
    public void An_error_Should_be_named_once_and_no_more_than_the_limit()
    {
        var one = Text("""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"a\u0007"},{"text":"b\u0007","bold":true}]}""");
        var many = Text([.. Enumerable.Range(0, 50).Select(static i => P($"aaaa{i:00}", "\\u0007"))]);

        TextCheck.Check(Full, one, null, Known).Said().ShouldBe(["aaaaa1 Text.Character U+0007"]);
        TextCheck.Check(Full, many, null, Known).Count.ShouldBe(TextLimits.MaxErrors);
    }

    [Theory]
    [InlineData("check")]
    [InlineData("Demo.check")]
    [InlineData("demo.check.x")]
    [InlineData("demo.")]
    [InlineData("demo.check\n")]
    public void A_kind_with_a_name_no_text_could_hold_Should_not_be_made(string name) => Should.Throw<ArgumentException>(() => new Named(name));

    [Fact]
    public void Two_kinds_of_one_name_Should_not_be_registered()
    {
        Should.Throw<ArgumentException>(() => new TextKinds(new Named("demo.x"), new Named("demo.x"))).Message.ShouldContain("demo.x");
        _ = new TextKinds(new Named("demo.x"), new Named("demo.x", TextKindPlace.Inline));      // a block and an inline are two things
    }

    [Fact]
    public void Rules_Should_be_read_with_what_is_missing_and_compared_by_what_they_say()
    {
        var rules = JsonSerializer.Deserialize("""{"headings":[1],"max":null,"targets":null}""", OddJson.Default.TextRules)!;

        rules.ShouldBe(new TextRules { Headings = [1] });
        rules.GetHashCode().ShouldBe(new TextRules { Headings = [1] }.GetHashCode());
        TextRules[] others =
        [
            new(), new() { Headings = [2] }, new() { Lists = true }, new() { Tables = true }, new() { Images = true }, new() { Bold = true }, new() { Italic = true }, new() { WebLinks = true }, new() { Max = 1 },
            new() { Targets = ["a"] }, new() { ParagraphStyles = ["a"] }, new() { TextStyles = ["a"] }, new() { Blocks = ["a"] }, new() { Inlines = ["a"] }, new() { TextStyles = ["b"] },
        ];
        others.ShouldAllBe(o => o != rules);
        // each member counts. Pair by pair: Distinct would ask for the mark first, and it differs by how many there are
        others.SelectMany((_, i) => others.Skip(i + 1), static (one, other) => (one, other)).ShouldAllBe(x => !x.one.Equals(x.other));
        JsonSerializer.Serialize(new TextRules { Headings = [1], Max = 5 }, OddJson.Default.TextRules).Replace("\n", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal)
            .ShouldBe("""{"headings":[1],"lists":false,"tables":false,"images":false,"bold":false,"italic":false,"webLinks":false,"targets":[],"paragraphStyles":[],"textStyles":[],"blocks":[],"inlines":[],"max":5}""");
        JsonSerializer.Serialize(new TextStyle("note", "Note", "paragraph", Size: 90, Bar: "#1a2b3c", Bold: true), OddJson.Default.TextStyle).Replace("\n", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal)
            .ShouldBe("""{"key":"note","label":"Note","for":"paragraph","size":90,"bar":"#1a2b3c","bold":true}""");
    }

    private sealed class Named(string name, TextKindPlace place = TextKindPlace.Line) : TextKind(name, place);
}
