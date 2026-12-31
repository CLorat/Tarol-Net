namespace Tarol.RichText;

/// <summary>
/// Compares two versions of a text, without knowing how one became the other. What says the same is the same part, whatever its id: a
/// part cut and pasted has a new one, and a program may give the ids to other parts. Then the ids count, then similar words.
/// </summary>
public static class TextComparer
{
    /// <summary>
    /// A larger table is shown as replaced. The largest one that may be written anew has 2,400 cells; one that nobody checked can say it has
    /// millions, in rows without any.
    /// </summary>
    private const int MaxCells = 10_000;

    /// <summary>
    /// Compares two texts. Pure, and bounded for any text that can be read: what is too long to be compared word by word is shown as
    /// replaced (<see cref="TextComparison.Rough"/>).
    /// </summary>
    /// <param name="before">The older one.</param>
    /// <param name="after">The newer one.</param>
    /// <returns>The difference. <b>It holds both texts</b>: what this reader may not see, the application takes out of them first, and says so.</returns>
    public static TextComparison Compare(FormattedText before, FormattedText after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var words = new WordComparer();
        var pairs = Pairs.Of(before.Parts, after.Parts, Item);
        var parts = Pairs.Merge(before.Parts, after.Parts, pairs, p => p.Id, (was, now, moved) =>
            was is null ? new TextPartChange(TextChange.Added, After: now)
            : now is null ? new TextPartChange(TextChange.Removed, Before: was)
            : Content(was) == Content(now) ? new TextPartChange(TextChange.Same, moved, After: now)
            : Changed(was, now, moved, words));
        // a text of another version has no parts here, and what stands beside the parts isn't in them: never "nothing changed"
        var unread = before.Version != FormattedText.CurrentVersion || after.Version != FormattedText.CurrentVersion ? before != after
            : TextJsonWriter.Of(FormattedText.CurrentVersion, [], before.Unknown) != TextJsonWriter.Of(FormattedText.CurrentVersion, [], after.Unknown);
        var replaced = parts.Any(p => p.Op is TextChange.Added or TextChange.Removed && IsHuge((p.After ?? p.Before)!));
        return new TextComparison(parts, words.Rough || unread || replaced);
    }

    private static TextPartChange Changed(TextPart before, TextPart after, bool moved, WordComparer comparer)
    {
        var what = new List<string>();
        Differs("kind", before.Kind != after.Kind);
        Differs("level", before.Level != after.Level);
        Differs("start", before.Start != after.Start);
        Differs("style", before.Style != after.Style);
        Differs("image", before.Image != after.Image);
        Differs("alt", before.Alt != after.Alt);
        Differs("width", before.Width != after.Width);
        Differs("head", before.Head != after.Head);
        IReadOnlyList<TextRunChange>? words = null;
        IReadOnlyList<TextColumnChange>? columns = null;
        IReadOnlyList<TextRowChange>? rows = null;
        if (before is { Rows: not null, Columns: not null } && after is { Rows: not null, Columns: not null })
        {
            (columns, rows) = Table(before, after, comparer);
            Differs("columns", columns.Any(c => c.Op != TextChange.Same));
            Differs("rows", rows.Any(r => r.Op is TextChange.Added or TextChange.Removed || r.Moved));
            foreach (var name in rows.SelectMany(r => r.Cells).SelectMany(c => c.What ?? []))
                Differs(name, true);
        }
        else if (before.Runs is not null && after.Runs is not null)
            words = comparer.Compare(before.Runs, after.Runs);

        Differs("data", before.Data?.GetRawText() != after.Data?.GetRawText());
        // never "changed" without saying what
        Differs("other", TextCheck.UnknownMember(before) is not null || TextCheck.UnknownMember(after) is not null
            || (what.Count == 0 && (words ?? []).All(w => w.Op == TextChange.Same) && (rows ?? []).All(r => r.Op == TextChange.Same)));
        return new TextPartChange(TextChange.Changed, moved, before, after, OrNone(what), words, columns, rows);

        void Differs(string name, bool differs)
        {
            if (differs && !what.Contains(name))
                what.Add(name);
        }
    }

    private static List<string>? OrNone(List<string> what) => what.Count == 0 ? null : what;

    // ---- tables ----

    private sealed record Column(int At, string Id, string Words);

    private sealed record ColumnPair(TextChange Op, int Was, int Now, string Id, string? OldId);

    private static (IReadOnlyList<TextColumnChange> Columns, IReadOnlyList<TextRowChange> Rows) Table(TextPart before, TextPart after, WordComparer comparer)
    {
        var (was, now) = (Columns(before), Columns(after));
        var pairs = Pairs.Of(was, now, c => new Pairs.Item(c.Id, "", c.Words, c.Words));
        // a table pasted again has new ids everywhere: where nothing better is known, the place counts
        if (was.Count == now.Count)
            for (var i = 0; i < pairs.Length; i++)
                if (pairs[i] < 0 && !pairs.Contains(i))
                    pairs[i] = i;
        var columns = Pairs.Merge(was, now, pairs, c => c.Id, (b, a, moved) => new ColumnPair(
            b is null ? TextChange.Added : a is null ? TextChange.Removed : moved ? TextChange.Moved : TextChange.Same,
            b?.At ?? -1, a?.At ?? -1, (a ?? b)!.Id, Old(b?.Id, a?.Id)));

        var rows = Pairs.Merge(before.Rows!, after.Rows!, Pairs.Of(before.Rows!, after.Rows!, RowItem), r => r.Id, (b, a, moved) =>
        {
            List<TextCellChange> cells = [.. columns.Select(c => Cell(c, b, a, comparer))];
            var op = b is null ? TextChange.Added : a is null ? TextChange.Removed : cells.All(c => c.Op == TextChange.Same) && Same(b, a) ? TextChange.Same : TextChange.Changed;
            return new TextRowChange(op, (a ?? b)!.Id, cells, Old(b?.Id, a?.Id), moved);
        });
        return ([.. columns.Select(c => new TextColumnChange(c.Op, c.Id, c.OldId))], rows);

        static string? Old(string? was, string? now) => was is null || now is null || was == now ? null : was;

        // a member of a newer version beside the cells
        static bool Same(TextRow b, TextRow a) => TextJsonWriter.Of(b with { Id = "", Cells = [] }) == TextJsonWriter.Of(a with { Id = "", Cells = [] });
    }

    private static TextCellChange Cell(ColumnPair column, TextRow? before, TextRow? after, WordComparer comparer)
    {
        if (before is null || column.Op == TextChange.Added)
            return new TextCellChange(TextChange.Added);
        if (after is null || column.Op == TextChange.Removed)
            return new TextCellChange(TextChange.Removed);
        var (was, now) = (CellAt(before, column.Was), CellAt(after, column.Now));
        if (TextJsonWriter.Of(was) == TextJsonWriter.Of(now))
            return new TextCellChange(TextChange.Same);
        var words = comparer.Compare([.. OneLine(was)], [.. OneLine(now)]);
        return new TextCellChange(TextChange.Changed, OrNone(What(was.Lines, now.Lines, words)), words);
    }

    /// <summary>A stored table that nobody checked can have rows shorter than its columns.</summary>
    private static TextCell CellAt(TextRow row, int column) => column < row.Cells.Count ? row.Cells[column] : new TextCell { Lines = [] };

    private static List<Column> Columns(TextPart table)
        => [.. table.Columns!.Select((c, x) => new Column(x, c.Id, string.Join('\n', table.Rows!.Select(r => string.Join(' ', CellAt(r, x).Lines.Select(l => Words(l.Runs)))))))];

    /// <summary>What is different about a cell's lines besides their words.</summary>
    private static List<string> What(IReadOnlyList<TextLine> before, IReadOnlyList<TextLine> after, IReadOnlyList<TextRunChange> words)
    {
        var what = new List<string>();
        Differs("kind", l => l.Kind);
        Differs("level", l => l.Level);
        Differs("start", l => l.Start);
        Differs("style", l => l.Style);
        if (what.Count == 0 && words.All(w => w.Op == TextChange.Same))
            what.Add("other");
        return what;

        void Differs<T>(string name, Func<TextLine, T> of)
        {
            var (a, b) = (before.Select(of), after.Select(of));
            // with a line more or less the words show it, and only a style, which they don't, is worth a name
            if (before.Count == after.Count ? !a.SequenceEqual(b) : name == "style" && !a.Where(x => x is not null).SequenceEqual(b.Where(x => x is not null)))
                what.Add(name);
        }
    }

    /// <summary>A cell as one line: each of its lines begins with what it is.</summary>
    private static IEnumerable<TextRun> OneLine(TextCell cell)
        => cell.Lines.SelectMany((l, i) => l.Runs.Prepend(new TextRun
        {
            Text = (i == 0 ? "" : "\n") + l.Kind switch { TextPartKinds.Bullet => "• ", TextPartKinds.Number => "# ", _ => "" },
        })).Where(r => r.Text is not "");

    // ---- what a part says, without its id ----

    private static Pairs.Item Item(TextPart part) => new(part.Id, Family(part), Content(part), Words(part));

    private static Pairs.Item RowItem(TextRow row) => new(row.Id, "", TextJsonWriter.Of(row with { Id = "" }), Words(row));

    private static bool IsHuge(TextPart part) => (long)(part.Columns?.Count ?? 0) * (part.Rows?.Count ?? 0) > MaxCells;

    /// <summary>Only parts of one family can be the same one: a paragraph becomes a heading, a table never does. A huge table is a family of its own: only its equal is the same one.</summary>
    private static string Family(TextPart part)
        => IsHuge(part) ? Content(part) : part.Kind is TextPartKinds.Heading or TextPartKinds.Paragraph or TextPartKinds.Bullet or TextPartKinds.Number || (part.Runs is not null && TextForm.IsOwn(part.Kind)) ? "line" : part.Kind;

    private static string Content(TextPart part) => TextJsonWriter.Of(part with
    {
        Id = "",
        Rows = part.Rows?.Select(r => r with { Id = "" }).ToList(),
        Columns = part.Columns?.Select(c => c with { Id = "" }).ToList(),
    });

    private static string Words(TextPart part)
        => part.Rows is { } rows ? string.Join('\n', rows.Select(Words)) : part.Runs is { } runs ? Words(runs) : part.Image ?? part.Alt ?? part.Kind;

    private static string Words(TextRow row) => string.Join(' ', row.Cells.SelectMany(c => c.Lines).Select(l => Words(l.Runs)));

    private static string Words(IReadOnlyList<TextRun> runs) => string.Concat(runs.Select(r => r.Text ?? $" {r.Target}{r.Id}{r.Alt} "));
}
