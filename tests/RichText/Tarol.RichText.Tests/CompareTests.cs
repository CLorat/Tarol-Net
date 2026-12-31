using System.Diagnostics;
using System.Text.Json;
using static Tarol.RichText.Tests.Write;

namespace Tarol.RichText.Tests;

/// <summary>The comparison, said in short: <c>{-gone}</c>, <c>{+new}</c>, <c>{~another look}</c>.</summary>
public sealed class CompareTests
{
    private static string Runs(IReadOnlyList<TextRunChange>? words) => string.Concat((words ?? []).Select(static w => w.Op switch
    {
        TextChange.Added => $"{{+{Say(w.Run)}}}",
        TextChange.Removed => $"{{-{Say(w.Run)}}}",
        TextChange.Look => $"{{~{Say(w.Run)}}}",
        _ => Say(w.Run),
    }));

    private static string Say(TextRun run) => run.Text ?? $"@{run.Id}{run.Alt}";

    private static string What(IReadOnlyList<string>? what) => what is null ? "" : $" ({string.Join(',', what)})";

    private static string[] Diff(FormattedText before, FormattedText after) => [.. TextComparer.Compare(before, after).Parts.Select(static p =>
        $"{p.Op}{(p.Moved ? " moved" : "")} {(p.After ?? p.Before)!.Id}{What(p.What)}{(p.Words is null ? "" : " " + Runs(p.Words))}"
        + (p.Columns is null ? "" : " [" + string.Join(' ', p.Columns.Select(static c => $"{c.Op} {c.Id}{(c.Was is null ? "" : "=" + c.Was)}")) + "]")
        + (p.Rows is null ? "" : " " + string.Join(" / ", p.Rows.Select(static r => $"{r.Op}{(r.Moved ? " moved" : "")}: {string.Join(" ; ", r.Cells.Select(static c => $"{c.Op}{What(c.What)}{(c.Words is null ? "" : " " + Runs(c.Words))}"))}"))))];

    /// <summary>Under new ids: both parts' words count, and what one part has in common with an old one says nothing about the next.</summary>
    [Fact]
    public void A_rewritten_part_Should_be_paired_by_what_both_say()
    {
        Diff(Text(P("aaaaa1", "one two three four five six seven eight")), Text(P("bbbbb1", "one two"))).ShouldBe(["Added bbbbb1", "Removed aaaaa1"], ignoreOrder: true);
        Diff(Text(P("aaaaa1", "one two three four"), P("aaaaa2", "x")), Text(P("bbbbb1", "one nine ten eleven"), P("bbbbb2", "one twelve ten eleven"))).ShouldNotContain(static d => d.StartsWith("Changed", StringComparison.Ordinal));
        // as alike as the first one, and nearer
        Diff(Text(P("aaaaa1", "one two three four"), P("aaaaa2", "one two three five")), Text(P("bbbbb1", "alpha"), P("bbbbb2", "one two three six"))).ShouldContain("Changed bbbbb2 one two three {-five}{+six}");
    }

    [Fact]
    public void Words_a_look_and_a_target_Should_be_named()
    {
        Diff(Text(P("aaaaa1", "The clerk checks the goods.")), Text(P("aaaaa1", "The driver checks the goods first."))).ShouldBe(["Changed aaaaa1 The {-clerk}{+driver} checks the goods{+ first}."]);
        Diff(Text(P("aaaaa1", "an old thing at the end")), Text(P("aaaaa1", "two new words at the end"))).ShouldBe(["Changed aaaaa1 {-an old thing}{+two new words} at the end"]);
        Diff(Text(P("aaaaa1", "a b c")), Text("""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"a "},{"text":"b","bold":true},{"text":" c"}]}""")).ShouldBe(["Changed aaaaa1 a {~b} c"]);
        Diff(Text("""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"see "},{"target":"asset","id":"one"}]}"""), Text("""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"see "},{"target":"asset","id":"two"}]}"""))
            .ShouldBe(["Changed aaaaa1 see {-@one}{+@two}"]);
        Diff(Text("""{"id":"aaaaa1","kind":"paragraph","runs":[{"target":"asset","id":"one"}]}"""), Text("""{"id":"aaaaa1","kind":"paragraph","runs":[{"target":"asset","id":"one","bold":true}]}"""))
            .ShouldBe(["Changed aaaaa1 {~@one}"]);
        Diff(Text(P("aaaaa1", "x")), Text("""{"id":"aaaaa1","kind":"heading","level":2,"runs":[{"text":"x"}]}""")).ShouldBe(["Changed aaaaa1 (kind,level) x"]);
    }

    [Fact]
    public void Another_web_address_Should_be_another_word()
    {
        static FormattedText Link(string? to) => Text(to is null ? P("aaaaa1", "Our payments") : $$"""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"Our "},{"text":"payments","link":"{{to}}"}]}""");

        Diff(Link("https://bank.example/a"), Link("https://evil.example/b")).ShouldBe(["Changed aaaaa1 Our {-payments}{+payments}"]);
        Diff(Link(null), Link("https://evil.example/b")).ShouldBe(["Changed aaaaa1 Our {-payments}{+payments}"]);
    }

    [Fact]
    public void Added_removed_and_the_fewest_moves_Should_be_named()
    {
        string a = P("aaaaa1", "one"), b = P("aaaaa2", "two"), c = P("aaaaa3", "three"), d = P("aaaaa4", "four");

        Diff(Text(a, b, c), Text(a, d, b, c)).ShouldBe(["Same aaaaa1", "Added aaaaa4", "Same aaaaa2", "Same aaaaa3"]);
        Diff(Text(a, b, c), Text(a, c)).ShouldBe(["Same aaaaa1", "Removed aaaaa2", "Same aaaaa3"]);
        Diff(Text(a, b, c), Text(c, a, b)).ShouldBe(["Same moved aaaaa3", "Same aaaaa1", "Same aaaaa2"]);
        Diff(Text(a, b, c, d), Text(d, a, c)).ShouldBe(["Same moved aaaaa4", "Same aaaaa1", "Removed aaaaa2", "Same aaaaa3"]);
        Diff(Text(a), Text()).ShouldBe(["Removed aaaaa1"]);
        TextComparer.Compare(Text(a, b, c), Text(c, a, b)).Changed.ShouldBe(1);
    }

    [Fact]
    public void New_ids_Should_not_make_a_text_new()
    {
        Diff(Text(P("aaaaa1", "one"), P("aaaaa2", "two")), Text(P("bbbbb1", "one"), P("bbbbb2", "two"))).ShouldBe(["Same bbbbb1", "Same bbbbb2"]);
        Diff(Text(Image("aaaaa1", "f")), Text(Image("bbbbb1", "f"))).ShouldBe(["Same bbbbb1"]);
        Diff(Text(Image("aaaaa1", "f")), Text(Image("aaaaa1", "g"))).ShouldBe(["Changed aaaaa1 (image)"]);
        Diff(Text(Empty("aaaaa1"), P("aaaaa2", "one")), Text(Empty("bbbbb1"), P("bbbbb2", "one"))).ShouldBe(["Same bbbbb1", "Same bbbbb2"]);
        Diff(Text(P("aaaaa1", "The old way to the store")), Text(P("bbbbb1", "The new way to the store"))).ShouldBe(["Changed bbbbb1 The {-old}{+new} way to the store"]);
        Diff(Text(P("aaaaa1", "The old way to the store")), Text(P("bbbbb1", "Something else stands here"))).ShouldBe(["Removed aaaaa1", "Added bbbbb1"]);
    }

    [Fact]
    public void Equal_content_Should_come_before_the_id()
    {
        string a = P("aaaaa1", "The driver reports"), b = P("aaaaa2", "The goods are weighed"), c = P("aaaaa3", "End");

        // cut and pasted by hand: the text has a new id, the empty line it left has the old one
        Diff(Text(a, b, c), Text(a, Empty("aaaaa2"), c, P("bbbbb2", "The goods are weighed"))).ShouldBe(["Same aaaaa1", "Added aaaaa2", "Same aaaaa3", "Same moved bbbbb2"]);
        Diff(Text(P("aaaaa1", "First check"), P("aaaaa2", "Then pay")), Text(P("aaaaa2", "First check"), P("aaaaa1", "Then pay"))).ShouldBe(["Same aaaaa2", "Same aaaaa1"]);
        // Enter before a text that is then changed: the empty line has its id
        Diff(Text(P("aaaaa1", "one two three four")), Text(Empty("aaaaa1"), P("bbbbb1", "one two three five"))).ShouldBe(["Added aaaaa1", "Changed bbbbb1 one two three {-four}{+five}"]);
        // of two orders that are as likely, what kept its id stayed; but the fewest moves come first
        Diff(Text(a, b), Text(P("bbbbb2", "The goods are weighed"), a)).ShouldBe(["Same moved bbbbb2", "Same aaaaa1"]);
        Diff(Text(a, b, c, P("aaaaa4", "four"), P("aaaaa5", "five")), Text(P("aaaaa4", "four"), P("aaaaa5", "five"), P("bbbbb1", "The driver reports"), P("bbbbb2", "The goods are weighed"), P("bbbbb3", "End")))
            .ShouldBe(["Same moved aaaaa4", "Same moved aaaaa5", "Same bbbbb1", "Same bbbbb2", "Same bbbbb3"]);
        // what stands there several times goes by its id
        Diff(Text(P("aaaaa1", "yes"), P("aaaaa2", "yes"), P("aaaaa3", "yes")), Text(P("aaaaa1", "yes"), P("aaaaa3", "yes"))).ShouldBe(["Same aaaaa1", "Removed aaaaa2", "Same aaaaa3"]);
        Diff(Text(P("aaaaa1", "gone"), c), Text(Empty("aaaaa1"), c)).ShouldBe(["Changed aaaaa1 {-gone}", "Same aaaaa3"]);
    }

    [Fact]
    public void Another_family_Should_be_another_part_and_the_old_one_be_shown()
    {
        var table = Table("aaaaa1", "ccccc1", Row("rrrrr1", "Four eyes"));

        Diff(Text(table), Text(P("aaaaa1", "Note"))).ShouldBe(["Removed aaaaa1", "Added aaaaa1"]);
        Diff(Text(P("aaaaa1", "Never lift alone")), Text(Image("aaaaa1", "f"))).ShouldBe(["Removed aaaaa1", "Added aaaaa1"]);
        Diff(Text("""{"id":"aaaaa1","kind":"callout","tone":"stop"}"""), Text("""{"id":"aaaaa1","kind":"callout","tone":"info"}""")).ShouldBe(["Changed aaaaa1 (other)"]);
        Diff(Text("""{"id":"aaaaa1","kind":"paragraph","align":"left","runs":[{"text":"x"}]}"""), Text("""{"id":"aaaaa1","kind":"paragraph","align":"right","runs":[{"text":"x"}]}""")).ShouldBe(["Changed aaaaa1 (other) x"]);
    }

    [Fact]
    public void A_table_Should_be_compared_by_its_rows_and_columns()
    {
        Diff(Text(Table("aaaaa1", "ccccc1 ccccc2", Row("rrrrr1", "a", "b"), Row("rrrrr2", "c", "d"))), Text(Table("aaaaa1", "ccccc1 ccccc2", Row("rrrrr1", "a", "b"), Row("rrrrr3", "x", "y"), Row("rrrrr2", "c", "e"))))
            .ShouldBe(["Changed aaaaa1 (rows) [Same ccccc1 Same ccccc2] Same: Same ; Same / Added: Added ; Added / Changed: Same ; Changed {-d}{+e}"]);
        // a new column isn't a change of every cell
        Diff(Text(Table("aaaaa1", "ccccc1 ccccc2", Row("rrrrr1", "a", "b"))), Text(Table("aaaaa1", "ccccc1 ccccc3 ccccc2", Row("rrrrr1", "a", "new", "b"))))
            .ShouldBe(["Changed aaaaa1 (columns) [Same ccccc1 Added ccccc3 Same ccccc2] Changed: Same ; Added ; Same"]);
        Diff(Text(Table("aaaaa1", "ccccc1 ccccc2", Row("rrrrr1", "a", "b"))), Text(Table("aaaaa1", "ccccc2", Row("rrrrr1", "b")))).ShouldBe(["Changed aaaaa1 (columns) [Removed ccccc1 Same ccccc2] Changed: Removed ; Same"]);
        Diff(Text(Table("aaaaa1", "ccccc1 ccccc2", Row("rrrrr1", "Due", "30 days"))), Text(Table("aaaaa1", "ccccc2 ccccc1", Row("rrrrr1", "30 days", "Due")))).ShouldBe(["Changed aaaaa1 (columns) [Same ccccc2 Moved ccccc1] Same: Same ; Same"]);
        Diff(Text(Table("aaaaa1", "ccccc1", Row("rrrrr1", "a"), Row("rrrrr2", "b"), Row("rrrrr3", "c"))), Text(Table("aaaaa1", "ccccc1", Row("rrrrr3", "c"), Row("rrrrr1", "a"), Row("rrrrr2", "b"))))
            .ShouldBe(["Changed aaaaa1 (rows) [Same ccccc1] Same moved: Same / Same: Same / Same: Same"]);
    }

    [Fact]
    public void A_table_pasted_again_Should_be_the_same_one()
    {
        var old = Text(Table("aaaaa1", "ccccc1 ccccc2", Row("rrrrr1", "Due", "30 days")));

        Diff(old, Text(Table("bbbbb1", "ddddd1 ddddd2", Row("sssss1", "Due", "30 days")))).ShouldBe(["Same bbbbb1"]);
        Diff(old, Text(Table("bbbbb1", "ddddd1 ddddd2", Row("sssss1", "Due", "90 days")))).ShouldBe(["Changed bbbbb1 [Same ddddd1=ccccc1 Same ddddd2=ccccc2] Changed: Same ; Changed {-30}{+90} days"]);
        // a column whose words are all new: its place says which it was
        Diff(Text(Table("aaaaa1", "ccccc1 ccccc2", Row("rrrrr1", "Due at customs", "30"))), Text(Table("bbbbb1", "ddddd1 ddddd2", Row("sssss1", "Due at customs", "90"))))
            .ShouldBe(["Changed bbbbb1 [Same ddddd1=ccccc1 Same ddddd2=ccccc2] Changed: Same ; Changed {-30}{+90}"]);
    }

    [Fact]
    public void A_cell_s_lines_Should_say_what_is_different_besides_their_words()
    {
        static FormattedText Cell(params string[] lines) => Text(Table("aaaaa1", "ccccc1", Row("rrrrr1", string.Join(',', lines))));
        static string Item(string text, int level) => Line(text, $",\"level\":{level}", "bullet");

        Diff(Cell(Line("30 days", ",\"style\":\"note\"")), Cell(Line("30 days"))).ShouldBe(["Changed aaaaa1 (style) [Same ccccc1] Changed: Changed (style) 30 days"]);
        Diff(Cell(Item("a", 1), Item("b", 1)), Cell(Item("a", 1), Item("b", 2))).ShouldBe(["Changed aaaaa1 (level) [Same ccccc1] Changed: Changed (level) • a\n• b"]);
        Diff(Cell(Line("a")), Cell(Item("a", 1))).ShouldBe(["Changed aaaaa1 (kind,level) [Same ccccc1] Changed: Changed (kind,level) {+• }a"]);
        Diff(Cell(Line("a")), Cell(Line("a"), Line("b"))).ShouldBe(["Changed aaaaa1 [Same ccccc1] Changed: Changed a{+\nb}"]);
    }

    [Fact]
    public void What_a_newer_version_wrote_into_a_table_Should_never_change_unseen()
    {
        const string table = """{"id":"aaaaa1","kind":"table","columns":[{"id":"ccccc1"}],"rows":[{"id":"rrrrr1","cells":[{"lines":[{"kind":"paragraph","runs":[{"text":"x"}]}]}]}]}""";

        string[] Now(string before, string after) => Diff(Text(table), Text(table.Replace(before, after, StringComparison.Ordinal)));

        Now("\"kind\":\"table\"", "\"kind\":\"table\",\"head\":true").ShouldBe(["Changed aaaaa1 (head) [Same ccccc1] Same: Same"]);
        Now("\"lines\"", "\"tone\":\"stop\",\"lines\"").ShouldBe(["Changed aaaaa1 (other) [Same ccccc1] Changed: Changed (other) x"]);
        Now("\"id\":\"rrrrr1\"", "\"id\":\"rrrrr1\",\"tone\":\"stop\"").ShouldBe(["Changed aaaaa1 (other) [Same ccccc1] Changed: Same"]);
    }

    [Fact]
    public void A_text_of_another_version_Should_never_look_unchanged()
    {
        FormattedText one = FormattedText.Parse("""{"v":2,"x":1}"""), two = FormattedText.Parse("""{"v":2,"x":2}""");

        TextComparer.Compare(one, two).ShouldSatisfyAllConditions(c => c.Rough.ShouldBeTrue(), c => c.Parts.ShouldBeEmpty());
        TextComparer.Compare(one, one).Rough.ShouldBeFalse();
        TextComparer.Compare(one, Text(P("aaaaa1", "x"))).Rough.ShouldBeTrue();
    }

    [Fact]
    public void What_is_too_long_Should_be_shown_as_replaced_and_say_so()
    {
        static string Words(char with) => string.Join(' ', Enumerable.Range(0, 4_000).Select(i => $"{with}{i}"));
        var result = TextComparer.Compare(Text(P("aaaaa1", Words('a'))), Text(P("aaaaa1", Words('b'))));

        result.Rough.ShouldBeTrue();
        result.Parts[0].Words!.Select(static w => w.Op).ShouldBe([TextChange.Removed, TextChange.Added]);
        // the budget is one for the whole comparison: many long parts can't take a core either
        static string Part(string id, char with) => P(id, string.Join(' ', Enumerable.Range(0, 900).Select(i => $"{with}{i}")));
        TextComparer.Compare(Text(Part("aaaaa1", 'a')), Text(Part("aaaaa1", 'b'))).Rough.ShouldBeFalse();
        TextComparer.Compare(Text(Part("aaaaa1", 'a'), Part("aaaaa2", 'a')), Text(Part("aaaaa1", 'b'), Part("aaaaa2", 'b'))).Rough.ShouldBeTrue();
    }

    /// <summary>What nobody here can read is written into the text again for each of its words: once a line's worth of it is enough to know.</summary>
    [Theory]
    [InlineData("note", 1_000)]
    [InlineData("note", 100_000)]
    [InlineData("link", 100_000)]
    public void A_long_member_beside_many_words_Should_not_be_read_for_each_of_them(string member, int length)
    {
        var words = string.Join(' ', Enumerable.Repeat("a", 20_000));
        FormattedText One(char with) => Text($$"""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"{{words}}","{{member}}":"{{new string(with, length)}}"}]}""");
        var (before, after) = (One('x'), One('y'));
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();

        var part = TextComparer.Compare(before, after).Parts.ShouldHaveSingleItem();

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        (GC.GetAllocatedBytesForCurrentThread() - allocated).ShouldBeLessThan(100_000_000);
        part.Words!.Select(static w => w.Op).ShouldBe(member == "link" ? [TextChange.Removed, TextChange.Added] : [TextChange.Look]);
    }

    /// <summary>Each piece of a line is said with its look: with a long one, many pieces would be an answer of gigabytes.</summary>
    [Fact]
    public void A_long_member_beside_many_changes_Should_not_be_said_for_each_of_them()
    {
        static FormattedText One(int every) => Text($$"""{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"{{string.Join(' ', Enumerable.Range(0, 1_000).Select(i => i % 2 == 0 ? "same" : $"w{i * every}"))}}","note":"{{new string('x', 100_000)}}"}]}""");

        var result = TextComparer.Compare(One(1), One(7));

        result.Rough.ShouldBeTrue();
        result.Parts[0].Words!.Select(static w => w.Op).ShouldBe([TextChange.Removed, TextChange.Added]);
        JsonSerializer.Serialize(result, OddJson.Default.TextComparison).Length.ShouldBeLessThan(1_000_000);
    }

    /// <summary>The check knows no such table. An import that stores one unchecked must not cost the reader of a comparison a gigabyte.</summary>
    [Fact]
    public void A_table_of_more_cells_than_any_text_has_Should_be_shown_as_replaced()
    {
        static FormattedText Grid(char with, int rows) => Text(Table("aaaaa1", string.Join(' ', Enumerable.Range(0, 3_000).Select(i => $"{with}{i}")), [.. Enumerable.Range(0, rows).Select(i => $$"""{"id":"{{with}}{{i}}","cells":[]}""")]));
        var allocated = GC.GetAllocatedBytesForCurrentThread();

        var result = TextComparer.Compare(Grid('a', 3_000), Grid('a', 3_001));

        (GC.GetAllocatedBytesForCurrentThread() - allocated).ShouldBeLessThan(100_000_000);
        result.Rough.ShouldBeTrue();
        result.Parts.Select(static p => p.Op).ShouldBe([TextChange.Removed, TextChange.Added]);
        TextComparer.Compare(Grid('a', 3_000), Grid('b', 3_000)).ShouldSatisfyAllConditions(static c => c.Changed.ShouldBe(0), static c => c.Rough.ShouldBeFalse());
    }

    [Fact]
    public void Too_many_parts_with_new_ids_Should_not_be_compared_by_their_words()
    {
        // one more than 200 × 200: then everything is another text anyway
        static FormattedText Lines(char id, string last, int count) => Text([.. Enumerable.Range(0, count).Select(i => P($"{id}{i:00000}", $"this is line w{i} {last}"))]);

        TextComparer.Compare(Lines('a', "old", 200), Lines('b', "new", 200)).Parts.ShouldAllBe(static p => p.Op == TextChange.Changed);
        TextComparer.Compare(Lines('a', "old", 200), Lines('b', "new", 201)).Parts.ShouldAllBe(static p => p.Op == TextChange.Added || p.Op == TextChange.Removed);
    }

    [Fact]
    public void A_change_beside_the_parts_Should_never_look_like_none()
    {
        FormattedText none = FormattedText.Parse("""{"v":1,"parts":[]}"""), one = FormattedText.Parse("""{"v":1,"parts":[],"x":1}"""), two = FormattedText.Parse("""{"v":1,"parts":[],"x":2}""");

        TextComparer.Compare(one, two).Rough.ShouldBeTrue();
        TextComparer.Compare(none, one).Rough.ShouldBeTrue();
        TextComparer.Compare(one, none).Rough.ShouldBeTrue();
        TextComparer.Compare(one, FormattedText.Parse("""{"x":1.0,"parts":[],"v":1}""")).Rough.ShouldBeFalse();
    }
}
