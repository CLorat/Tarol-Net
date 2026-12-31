using static Tarol.RichText.Tests.Write;

namespace Tarol.RichText.Tests;

/// <summary>What a text says in words, where the shared samples don't look.</summary>
public sealed class WordsTests
{
    private static readonly FormattedText Linked = Text($$"""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"see "},{"target":"asset","id":"{{Asset.Id}}"},{"text":" there"}]}""");

    [Fact]
    public void A_name_the_reader_may_not_know_Should_be_nowhere()
    {
        TextWords.Plain(Linked, static _ => null).ShouldBe("see [asset] there");
        TextWords.Plain(Linked).ShouldBe("see [asset] there");
        TextWords.Markdown(Linked, static _ => null).ShouldBe($"see [\\[asset\\]](asset:{Asset.Id}) there");
        TextWords.Plain(Linked, static t => t == Asset ? "Gate 3" : null).ShouldBe("see Gate 3 there");
        // the index is one for all readers: no name, not even as a hint
        TextWords.Search(Linked).ShouldBe("see there");
    }

    [Fact]
    public void Numbers_Should_go_on_over_what_belongs_to_a_step_and_two_lists_stay_two()
    {
        static string Step(string id, string more = "") => $$"""{"id":"{{id}}","kind":"number","level":1{{more}},"runs":[]}""";
        var text = Text(Step("aaaaa1"), """{"id":"aaaaa2","kind":"image","level":1,"image":"f"}""", Table("aaaaa3", "ccccc1", Row("rrrrr1", "x")).Replace("\"kind\":\"table\"", "\"kind\":\"table\",\"level\":1", StringComparison.Ordinal),
            Step("aaaaa4"), P("aaaaa5", "between"), Step("aaaaa6"), Step("aaaaa7", ",\"start\":7"), Step("aaaaa8"));

        TextWords.Numbers(text.Parts).ShouldBe([1, 0, 0, 2, 0, 1, 7, 8]);
    }

    [Fact]
    public void What_an_assistant_reads_Should_not_be_formatted_by_what_the_writer_typed()
        => TextWords.Markdown(Text(P("aaaaa1", "1. not a list"), P("aaaaa2", "- nor this"), P("aaaaa3", "# nor *that* [x](y) <b>")))
            .ShouldBe("1\\. not a list\n\n\\- nor this\n\n\\# nor \\*that\\* \\[x\\]\\(y) \\<b\\>");

    /// <summary>A picture in Markdown is loaded from where the writer says: nobody may put one into a text by an exclamation mark.</summary>
    [Fact]
    public void A_sign_before_a_name_Should_make_no_picture_of_it()
    {
        TextWords.Markdown(Text("""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"Stop!"},{"target":"asset","id":"x"}]}"""), static _ => "Gate! 3").ShouldBe("Stop\\![Gate! 3](asset:x)");
        TextWords.Markdown(Text("""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"Stop!","style":"term"},{"text":"","tone":1},{"inline":"demo.formula","alt":"a"}]}""")).ShouldBe("Stop\\![a](demo.formula)");
    }

    [Fact]
    public void A_run_without_words_Should_not_part_two_that_look_alike()
    {
        TextWords.Markdown(Text("""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"a","bold":true},{"text":"","tone":1},{"text":"b","bold":true}]}""")).ShouldBe("**ab**");
    }

    [Fact]
    public void Targets_Should_be_all_a_text_leads_to_each_once()
        => TextWords.Targets(Text(Image("aaaaa1", "f"), Image("aaaaa2", "f"), """{"id":"aaaaa3","kind":"demo.assets","data":{"near":"a-1"}}"""), Demo.Kinds).ShouldBe([new("image", "f"), new("asset", "a-1")], ignoreOrder: true);

    [Fact]
    public void What_a_newer_version_wrote_Should_never_be_left_out_without_a_word()
    {
        var text = Text("""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"see "},{"requirement":"iso"}]}""", """{"id":"aaaaa2","kind":"callout","tone":"stop"}""");

        TextWords.Plain(text).ShouldBe("see […]\n[callout]");
        TextWords.Markdown(text).ShouldBe("see \\[…\\]\n\n[callout]");
    }
}
