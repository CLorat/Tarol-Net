using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Tarol.RichText;

/// <summary>The name of a target for this reader; <see langword="null"/> when they may not know it or it is gone.</summary>
/// <param name="target">The target.</param>
/// <returns>The name.</returns>
public delegate string? TextNames(TextTarget target);

/// <summary>What a text says without its looks: for the clipboard and an export, for a search, for an assistant, and the numbers of its lists.</summary>
public static partial class TextWords
{
    /// <summary>
    /// The text in plain words, one line for each part: <c>1. </c>, <c>- </c> or an own line's words before an item, three blanks for each
    /// level, <c>[…]</c> for what is no text, tabs between the cells of a row.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="names">The names this reader may see. One that is missing is said as <c>[asset]</c>, with the target's kind.</param>
    /// <returns>The words, without a line break at the end.</returns>
    public static string Plain(FormattedText text, TextNames? names = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var numbers = Numbers(text.Parts);
        return string.Join('\n', text.Parts.Select((p, i) => Line(p, numbers[i]))).TrimEnd('\n');

        string Line(TextPart part, int number)
        {
            var level = TextForm.LevelOf(part.Kind, part.Level);
            if (part.Rows is { } rows)
                return string.Join('\n', rows.Select(r => string.Join('\t', r.Cells.Select(c => string.Join(' ', c.Lines.Select(l => Words(l.Runs, names))).Replace('\n', ' ')))));
            if (part.Runs is null)
                return $"{Blanks(3 * level)}[{part.Alt ?? part.Kind}]";
            var own = part.Alt is { } alt && TextForm.IsOwn(part.Kind) ? alt + " " : "";
            var before = !TextForm.IsItem(part) ? Blanks(3 * level) + own
                : Blanks(3 * (level - 1)) + (part.Kind == TextPartKinds.Number ? string.Create(CultureInfo.InvariantCulture, $"{number}. ") : own.Length > 0 ? own : "- ");
            return before + Words(part.Runs, names);
        }
    }

    /// <summary>
    /// The text for a search index: words only, one line for each part. <b>Names of targets are left out</b>: a hit would tell a reader of
    /// something they may not see.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The words.</returns>
    public static string Search(FormattedText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return string.Join('\n', text.Parts.SelectMany(Lines).Select(l => Gaps().Replace(l, " ").Trim(' ')).Where(l => l.Length > 0));

        static IEnumerable<string> Lines(TextPart part)
            => part.Rows is { } rows ? rows.Select(r => string.Join(' ', r.Cells.SelectMany(c => c.Lines).Select(l => Of(l.Runs))))
             : [part.Runs is { } runs ? Of(runs) : part.Alt ?? ""];

        static string Of(IReadOnlyList<TextRun> runs) => string.Concat(runs.Select(r => r.Text ?? (r.Target is null ? r.Alt : null)));
    }

    /// <summary>
    /// The text as Markdown, for an assistant to read: targets as <c>[Name](asset:id)</c>, pictures as <c>![words](image:id)</c>, a paragraph
    /// style as <c>[note] </c> before it. It is made to be read, not to be turned back into a text. What the writer typed is escaped: it makes no
    /// picture, no code and no list. Bold and italic are <c>&lt;b&gt;</c> and <c>&lt;i&gt;</c> where stars would say nothing (<c>**Stop.**Then</c>).
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="names">The names this reader may see. One that is missing is said as <c>[asset]</c>, with the target's kind.</param>
    /// <returns>The Markdown.</returns>
    public static string Markdown(FormattedText text, TextNames? names = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var numbers = Numbers(text.Parts);
        var lines = new List<string>();
        for (var i = 0; i < text.Parts.Count; i++)
        {
            var part = text.Parts[i];
            var item = TextForm.IsItem(part);
            if (i > 0 && !(item && TextForm.IsItem(text.Parts[i - 1])))
                lines.Add("");
            // under step 10 three blanks aren't enough
            var level = TextForm.LevelOf(part.Kind, part.Level);
            var indent = Blanks(4 * (item ? level - 1 : level));
            lines.AddRange(Marked(part, numbers[i], item, names).Select(l => indent + l));
        }

        return string.Join('\n', lines);
    }

    /// <summary>The number of each part: 0 for all but <see cref="TextPartKinds.Number"/>. Page, comparison, Markdown and print must say the same.</summary>
    /// <param name="parts">All parts of a text: what stands between two items decides whether the second counts on.</param>
    /// <returns>One number for each part.</returns>
    public static IReadOnlyList<int> Numbers(IReadOnlyList<TextPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        return Numbers(parts, static p => (p.Kind, p.Level, p.Start, TextForm.IsItem(p)));
    }

    /// <summary>The number of each line of a cell, as for the parts of a text.</summary>
    /// <param name="lines">All lines of a cell.</param>
    /// <returns>One number for each line.</returns>
    public static IReadOnlyList<int> Numbers(IReadOnlyList<TextLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        return Numbers(lines, static l => (l.Kind, l.Level, l.Start, l.Kind != TextPartKinds.Paragraph));
    }

    /// <summary>Everything a text leads to: its targets, its pictures as <c>("image", id)</c>, and what the application's kinds name.</summary>
    /// <param name="text">The text.</param>
    /// <param name="kinds">The application's kinds; <see langword="null"/>: none, and what their data leads to is missing.</param>
    /// <returns>The targets, each once.</returns>
    public static IReadOnlySet<TextTarget> Targets(FormattedText text, TextKinds? kinds = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        return All(text, kinds ?? TextKinds.None);
    }

    /// <summary>The characters <see cref="TextRules.Max"/> counts: code points of the text, and one for each target and own inline.</summary>
    /// <param name="text">The text.</param>
    /// <returns>Their number.</returns>
    public static int Length(FormattedText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Parts.SelectMany(TextForm.RunsOf).Sum(r => r.Text is { } words ? words.EnumerateRunes().Count() : 1);
    }

    internal static HashSet<TextTarget> All(FormattedText? text, TextKinds kinds)
    {
        var all = new HashSet<TextTarget>();
        foreach (var part in text?.Parts ?? [])
        {
            if (part.Image is { } image)
                all.Add(new TextTarget(TextTarget.Image, image));
            if (kinds.Block(part.Kind, out var block))
                all.UnionWith(block.Targets(TextKinds.DataOf(part.Data)));
            foreach (var run in TextForm.RunsOf(part))
            {
                if (run is { Target: not null, Id: not null })
                    all.Add(new TextTarget(run.Target, run.Id));
                if (run.Inline is not null && kinds.Inline(run.Inline, out var inline))
                    all.UnionWith(inline.Targets(TextKinds.DataOf(run.Data)));
            }
        }

        return all;
    }

    private static int[] Numbers<T>(IReadOnlyList<T> lines, Func<T, (string Kind, int Level, int? Start, bool Item)> of)
    {
        var counts = new int[TextForm.MaxLevel + 1];
        var numbers = new int[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            var (kind, own, start, item) = of(lines[i]);
            var level = TextForm.LevelOf(kind, own);
            Array.Clear(counts, level + 1, counts.Length - level - 1);
            if (kind == TextPartKinds.Number)
                numbers[i] = counts[level] = start ?? counts[level] + 1;
            else if (item || level == 0)
                counts[level] = 0;                                             // what belongs to an item changes nothing
        }

        return numbers;
    }

    private static string Blanks(int count) => new(' ', Math.Max(0, count));

    private static string NameOf(TextRun run, TextNames? names) => names?.Invoke(new TextTarget(run.Target!, run.Id ?? "")) ?? $"[{run.Target}]";

    private static string Words(IReadOnlyList<TextRun> runs, TextNames? names)
        => string.Concat(runs.Select(r => r.Text ?? (r.Target is not null ? NameOf(r, names) : r.Alt ?? "[…]")));

    private static List<string> Marked(TextPart part, int number, bool item, TextNames? names)
    {
        var styled = (part.Style is { } style ? $"[{style}] " : "") + Marked(part.Runs, names);
        switch (part.Kind)
        {
            case TextPartKinds.Heading:
                return [$"{new string('#', Math.Clamp(part.Level, 1, 6))} {Marked(part.Runs, names)}"];
            case TextPartKinds.Bullet:
                return [$"- {styled}"];
            case TextPartKinds.Number:
                return [string.Create(CultureInfo.InvariantCulture, $"{number}. {styled}")];
            case TextPartKinds.Paragraph:
                return [styled];
            case TextPartKinds.Image:
                return [$"![{Escape(part.Alt ?? "")}](image:{part.Image})"];
            case TextPartKinds.Table when part is { Columns: { } columns, Rows: { } rows }:
                // Markdown has no table without a head
                var all = rows.Select(r => $"| {string.Join(" | ", r.Cells.Select(c => Marked(c, names)))} |").ToList();
                if (!part.Head)
                    all.Insert(0, "|" + string.Concat(Enumerable.Repeat("  |", columns.Count)));
                all.Insert(Math.Min(1, all.Count), "|" + string.Concat(Enumerable.Repeat(" --- |", columns.Count)));
                return all;
            default:
                if (part.Runs is null && TextForm.IsOwn(part.Kind))
                    return [$"[{Escape(part.Alt ?? part.Kind)}]({part.Kind})"];
                var words = part.Alt is { } alt ? Escape(alt) + (part.Runs is null ? "" : " ") : "";
                return [$"{(item ? "- " : "")}[{part.Kind}] {words}{Marked(part.Runs, names)}".TrimEnd()];
        }
    }

    private static string Marked(TextCell cell, TextNames? names)
    {
        var numbers = Numbers(cell.Lines);
        return string.Join("<br>", cell.Lines.Select((l, i) => (l.Kind switch
        {
            TextPartKinds.Bullet => "• ",
            TextPartKinds.Number => string.Create(CultureInfo.InvariantCulture, $"{numbers[i]}. "),
            _ => "",
        }) + (l.Style is { } style ? $"[{style}] " : "") + Marked(l.Runs, names)));
    }

    private static string Marked(IReadOnlyList<TextRun>? runs, TextNames? names)
    {
        var all = new StringBuilder();
        var pieces = Joined(runs ?? []);
        for (var i = 0; i < pieces.Count; i++)
        {
            var run = pieces[i];
            var link = run switch
            {
                { Target: { } kind } => $"[{OneLine(NameOf(run, names))}]({kind}:{run.Id})",
                { Inline: { } inline } => $"[{OneLine(run.Alt ?? inline)}]({inline})",
                { Text: null } => "\\[…\\]",
                { Link: { } address } => $"[{Looked(run, null, null)}](<{address}>)",
                _ => null,
            };
            // "Stop!" before a link would make a picture of it, and who shows the text would load it from the writer's address
            if (link is ['[', ..] && all.Length > 0 && all[^1] == '!')
                all.Insert(all.Length - 1, '\\');
            all.Append(link ?? Looked(run, pieces.ElementAtOrDefault(i - 1), pieces.ElementAtOrDefault(i + 1)));
        }

        // four blanks at the start would make code of it; and a line of the writer's that begins with "1." or "-" is no list, "---" no rule
        return LikeItem().Replace(LikeNumber().Replace(all.ToString().Trim(' ', '\t'), @"$1\$2"), @"$1\$2");
    }

    /// <summary>Without empty runs, and neighbours that look alike here as one (a text style isn't shown): Markdown can't end bold and begin it at one place.</summary>
    private static List<TextRun> Joined(IReadOnlyList<TextRun> runs)
    {
        var all = new List<TextRun>(runs.Count);
        StringBuilder? joined = null;                                          // the text of the last one, while neighbours join it
        foreach (var run in runs)
        {
            if (run.Text is "")
                continue;
            if (run is { Text: not null, Link: null } && all.Count > 0 && all[^1] is { Text: not null, Link: null } last && (last.Bold, last.Italic) == (run.Bold, run.Italic))
            {
                (joined ??= new StringBuilder(last.Text)).Append(run.Text);
                continue;
            }

            Join();
            all.Add(run);
        }

        Join();
        return all;

        void Join()
        {
            if (joined is not null)
                all[^1] = all[^1] with { Text = joined.ToString() };
            joined = null;
        }
    }

    private static string OneLine(string words) => Escape(words).Replace('\n', ' ');

    private static string Looked(TextRun run, TextRun? before, TextRun? after)
    {
        var text = run.Text!;
        var core = text.Trim();
        if (core.Length == 0 || !(run.Bold || run.Italic))
            return Broken(text);
        // the signs stand at the words: "** x**" is no bold in Markdown
        var at = text.IndexOf(core, StringComparison.Ordinal);
        var (blank, rest) = (text[..at], text[(at + core.Length)..]);
        // nor is "**Stop.**Then": between a sign and a letter they say nothing, and beside other ones they are counted together. So it is said as in HTML
        var tags = (blank.Length == 0 && before is { Text: { } b, Link: null } && (before.Bold || before.Italic ? !Rune.IsWhiteSpace(At(b, ^1)) : !IsLetter(At(core, 0)) && !Parts(At(b, ^1))))
            || (rest.Length == 0 && after is { Text: { } a, Link: null, Bold: false, Italic: false } && !IsLetter(At(core, ^1)) && !Parts(At(a, 0)));
        var (bold, italic) = tags ? ("b>", "i>") : ("**", "*");
        var (begin, end) = tags ? ("<", "</") : ("", "");
        return Broken(blank) + (run.Bold ? begin + bold : "") + (run.Italic ? begin + italic : "") + Broken(core) + (run.Italic ? end + italic : "") + (run.Bold ? end + bold : "") + Broken(rest);
    }

    private static Rune At(string text, Index at)
    {
        _ = at.IsFromEnd ? Rune.DecodeLastFromUtf16(text, out var rune, out _) : Rune.DecodeFromUtf16(text, out rune, out _);
        return rune;
    }

    private static bool IsLetter(Rune rune) => !(Rune.IsWhiteSpace(rune) || Rune.IsPunctuation(rune) || Rune.IsSymbol(rune));

    /// <summary>Whether every reader of Markdown sees the end of a word here. For a euro sign or an emoji they differ: that is no letter and doesn't part either.</summary>
    private static bool Parts(Rune rune) => Rune.IsWhiteSpace(rune) || (Rune.IsPunctuation(rune) && rune.IsBmp) || (Rune.IsSymbol(rune) && rune.IsAscii);

    private static string Broken(string words) => Escape(words).Replace("\n", "<br>", StringComparison.Ordinal);

    private static string Escape(string words) => Signs().Replace(words, @"\$0");

    [GeneratedRegex("[ \t\n\u00a0]+")]
    private static partial Regex Gaps();

    // all that could be a sign of Markdown wherever it stands; an "and" only where it would begin a character's name (&copy;).
    // "](" is escaped at both: some readers drop the escapes of a link's words and read them again, and would load a picture from in there
    [GeneratedRegex(@"[\\`*_~[\]<>|#]|&(?=[A-Za-z][A-Za-z0-9]*;)|(?<=\])\(")]
    private static partial Regex Signs();

    [GeneratedRegex(@"^(\s*[0-9]+)([.)])(?=\s|$)")]
    private static partial Regex LikeNumber();

    [GeneratedRegex(@"^(\s*)([-+])(?=\s|[-\s]*$)")]
    private static partial Regex LikeItem();
}
