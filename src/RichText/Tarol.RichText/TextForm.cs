using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tarol.RichText;

/// <summary>
/// The normal form (one text, one JSON), and what a part is. Everything here gives new objects: a list or dictionary the caller still
/// holds is copied, so what a <see cref="FormattedText"/> has written once stays true.
/// </summary>
internal static partial class TextForm
{
    /// <summary>The deepest JSON a text may hold, the text itself counted. In data, more would be a program's, not a writer's.</summary>
    public const int MaxDepth = 24;

    /// <summary>The deepest item of a list.</summary>
    public const int MaxLevel = 4;

    // how deep the values stand that an application or a newer version put there: text 1, parts 2, part 3, …
    private const int InText = 2, InPart = 4, InColumn = 6, InRow = 6, InCell = 8, InLine = 10, InRun = 6, InCellRun = 12;

    private static readonly string[] TextNames = ["v", "parts"];
    private static readonly string[] PartNames = ["id", "kind", "level", "start", "style", "runs", "image", "alt", "width", "columns", "head", "rows", "data"];
    private static readonly string[] ColumnNames = ["id"];
    private static readonly string[] RowNames = ["id", "cells"];
    private static readonly string[] CellNames = ["lines"];
    private static readonly string[] LineNames = ["kind", "level", "start", "style", "runs"];
    private static readonly string[] RunNames = ["text", "target", "id", "inline", "data", "alt", "bold", "italic", "style", "link"];

    [GeneratedRegex(@"^[a-z][a-z0-9-]{0,19}\.[a-z][a-z0-9-]{0,39}\z")]
    private static partial Regex Own();

    /// <summary>Whether a kind has the form of an application's.</summary>
    public static bool IsOwn(string kind) => Own().IsMatch(kind);

    /// <summary>Whether the kind is one of <see cref="TextPartKinds"/>.</summary>
    public static bool IsBuiltIn(string kind)
        => kind is TextPartKinds.Heading or TextPartKinds.Paragraph or TextPartKinds.Bullet or TextPartKinds.Number or TextPartKinds.Image or TextPartKinds.Table;

    /// <summary>Whether a part is an item of a list. An application's line with a level is one, also for who doesn't know the kind.</summary>
    public static bool IsItem(TextPart part)
        => part.Kind is TextPartKinds.Bullet or TextPartKinds.Number || (part.Level != 0 && part.Runs is not null && IsOwn(part.Kind));

    /// <summary>The level that counts for what follows: a heading's is its rank, so it ends every list.</summary>
    public static int LevelOf(string kind, int level) => kind == TextPartKinds.Heading ? 0 : Math.Clamp(level, 0, MaxLevel);

    /// <summary>All runs of a part, those of its cells too.</summary>
    public static IEnumerable<TextRun> RunsOf(TextPart part) => part.Rows is null ? part.Runs ?? [] : (part.Runs ?? []).Concat(LinesOf(part).SelectMany(l => l.Runs));

    /// <summary>The lines of a table's cells.</summary>
    public static IEnumerable<TextLine> LinesOf(TextPart part) => (part.Rows ?? []).SelectMany(r => r.Cells).SelectMany(c => c.Lines);

    /// <summary>The parts in normal form, without the empty paragraphs at the end: those are an editor's own.</summary>
    public static IReadOnlyList<TextPart> Normal(IEnumerable<TextPart> parts)
    {
        List<TextPart> all = [.. parts.Select(p => Normal(p))];
        while (all.Count > 0 && IsNothing(all[^1]))
            all.RemoveAt(all.Count - 1);
        return [.. all];
    }

    private static bool IsNothing(TextPart p)
        => p is
        {
            Kind: TextPartKinds.Paragraph, Runs.Count: 0, Level: 0, Start: null, Style: null, Image: null, Alt: null, Width: null, Columns: null, Head: false,
            Rows: null, Data: null, Unknown: null,
        };

    public static TextPart Normal(TextPart part)
    {
        Need(part, "a part");
        Need(part.Kind, "a part's kind");
        return part with
        {
            Id = part.Id ?? "",
            Runs = part.Runs is null ? null : Normal(part.Runs, InRun),
            Alt = part.Alt is "" ? null : part.Alt,
            Width = part is { Kind: TextPartKinds.Image, Width: 100 } ? null : part.Width,
            Columns = part.Columns is null ? null : [.. part.Columns.Select(Normal)],
            Rows = part.Rows is null ? null : [.. part.Rows.Select(Normal)],
            Data = Data(part.Data, InPart),
            Unknown = Unknown(part.Unknown, PartNames, InPart),
        };
    }

    public static TextColumn Normal(TextColumn column)
    {
        Need(column, "a column");
        return new TextColumn { Id = column.Id ?? "", Unknown = Unknown(column.Unknown, ColumnNames, InColumn) };
    }

    public static TextRow Normal(TextRow row)
    {
        Need(row, "a row");
        Need(row.Cells, "a row's cells");
        return new TextRow { Id = row.Id ?? "", Cells = [.. row.Cells.Select(Normal)], Unknown = Unknown(row.Unknown, RowNames, InRow) };
    }

    public static TextCell Normal(TextCell cell)
    {
        Need(cell, "a cell");
        Need(cell.Lines, "a cell's lines");
        return new TextCell
        {
            Lines = cell.Lines.Count == 0 ? [new TextLine { Kind = TextPartKinds.Paragraph, Runs = [] }] : [.. cell.Lines.Select(Normal)],
            Unknown = Unknown(cell.Unknown, CellNames, InCell),
        };
    }

    public static TextLine Normal(TextLine line)
    {
        Need(line, "a line");
        Need(line.Kind, "a line's kind");
        Need(line.Runs, "a line's runs");
        return line with { Runs = Normal(line.Runs, InCellRun), Unknown = Unknown(line.Unknown, LineNames, InLine) };
    }

    public static TextRun Normal(TextRun run) => Normal(run, InRun);

    private static TextRun Normal(TextRun run, int depth)
    {
        Need(run, "a run");
        return run with { Alt = run.Alt is "" ? null : run.Alt, Data = Data(run.Data, depth), Unknown = Unknown(run.Unknown, RunNames, depth) };
    }

    /// <summary>Without empty runs, and neighbours with one look as one.</summary>
    private static IReadOnlyList<TextRun> Normal(IReadOnlyList<TextRun> runs, int depth)
    {
        var kept = new List<TextRun>(runs.Count);
        StringBuilder? joined = null;                                          // the text of the last one, while neighbours join it
        foreach (var each in runs)
        {
            var run = Normal(each, depth);
            if (run is { Text: "", Unknown: null })
                continue;
            if (run.Text is not null && kept.Count > 0 && kept[^1] is { Text: not null } last && SameLook(last, run))
                (joined ??= new StringBuilder(last.Text)).Append(run.Text);
            else
            {
                Join();
                kept.Add(run);
            }
        }

        Join();
        void Join()
        {
            if (joined is not null)
                kept[^1] = kept[^1] with { Text = joined.ToString() };
            joined = null;
        }

        return [.. kept];
    }

    /// <summary>Whether two runs in normal form differ in their text at most.</summary>
    public static bool SameLook(TextRun a, TextRun b)
    {
        if (a.Bold != b.Bold || a.Italic != b.Italic || a.Style != b.Style || a.Link != b.Link)
            return false;
        if (a is { Target: null, Id: null, Inline: null, Data: null, Alt: null, Unknown: null } && b is { Target: null, Id: null, Inline: null, Data: null, Alt: null, Unknown: null })
            return true;
        return TextJsonWriter.Of(a with { Text = null }) == TextJsonWriter.Of(b with { Text = null });
    }

    /// <summary>What stands beside the parts of a text, in normal form.</summary>
    public static IReadOnlyDictionary<string, JsonElement>? Beside(IReadOnlyDictionary<string, JsonElement>? unknown) => Unknown(unknown, TextNames, InText);

    /// <summary>What a text of another version consists of, besides its number.</summary>
    public static IReadOnlyDictionary<string, JsonElement>? Whole(IReadOnlyDictionary<string, JsonElement>? unknown) => Unknown(unknown, ["v"], InText);

    private static JsonElement? Data(JsonElement? data, int depth)
    {
        if (data is not { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value)
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw new JsonException("The data of an own kind must be a JSON object.");
        return value.EnumerateObject().Any() ? TextJsonWriter.Normal(value, depth) : null;
    }

    private static ReadOnlyDictionary<string, JsonElement>? Unknown(IReadOnlyDictionary<string, JsonElement>? unknown, string[] known, int depth)
    {
        if (unknown is null or { Count: 0 })
            return null;
        var sorted = new Dictionary<string, JsonElement>(unknown.Count, StringComparer.Ordinal);
        foreach (var (name, value) in unknown.OrderBy(m => m.Key, StringComparer.Ordinal))
        {
            if (known.Contains(name, StringComparer.Ordinal))
                throw new JsonException($"'{name}' is a member this version knows.");
            sorted.Add(name, value.ValueKind == JsonValueKind.Undefined ? JsonElement.Parse("null") : TextJsonWriter.Normal(value, depth));
        }

        return sorted.AsReadOnly();
    }

    private static void Need(object? value, string what)
    {
        if (value is null)
            throw new JsonException($"A text without {what}: null.");
    }
}
