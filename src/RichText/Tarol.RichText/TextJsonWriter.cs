using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tarol.RichText;

/// <summary>
/// Writes the normal form as <c>JSON.stringify</c> does, so that page and server get the same bytes, the same size and the same mark.
/// <c>Utf8JsonWriter</c> can't: even its most relaxed encoder writes U+00A0 and every emoji as <c>\u…</c>.
/// What it is given must be normal already (<see cref="TextForm"/>).
/// </summary>
internal sealed class TextJsonWriter
{
    private static readonly SearchValues<char> Escaped = SearchValues.Create([.. Enumerable.Range(0, 0x20).Select(c => (char)c), '"', '\\']);

    private readonly StringBuilder _out = new();
    private bool _first = true;

    public static string Of(int version, IReadOnlyList<TextPart> parts, IReadOnlyDictionary<string, JsonElement>? beside)
    {
        var w = new TextJsonWriter();
        w._out.Append('{');
        w.Number("v", version);
        if (version == FormattedText.CurrentVersion)
            w.List("parts", parts, static (w, p) => w.Part(p));
        w.End(beside);
        return w._out.ToString();
    }

    public static string Of(TextPart part) => Of(part, static (w, p) => w.Part(p));

    public static string Of(TextRun run) => Of(run, static (w, r) => w.Run(r));

    public static string Of(TextColumn column) => Of(column, static (w, c) => w.Column(c));

    public static string Of(TextRow row) => Of(row, static (w, r) => w.Row(r));

    public static string Of(TextCell cell) => Of(cell, static (w, c) => w.Cell(c));

    public static string Of(TextLine line) => Of(line, static (w, l) => w.Line(l));

    private static string Of<T>(T value, Action<TextJsonWriter, T> write)
    {
        var w = new TextJsonWriter();
        write(w, value);
        return w._out.ToString();
    }

    /// <summary>A value nobody here reads: members sorted on every level, numbers as JavaScript writes them.</summary>
    /// <param name="value">The value.</param>
    /// <param name="depth">How deep it stands in the text.</param>
    /// <exception cref="JsonException">A name stands twice, it is nested too deep, or a text holds half a character.</exception>
    public static JsonElement Normal(JsonElement value, int depth)
    {
        var w = new TextJsonWriter();
        try
        {
            w.Any(value, depth);
        }
        catch (InvalidOperationException e)                                    // GetString of half a surrogate pair
        {
            throw new JsonException("A text of the JSON holds half a character.", e);
        }

        return JsonElement.Parse(w._out.ToString());
    }

    /// <summary>
    /// A number as both sides write it, or <see langword="null"/>: whole up to 2^53-1, or at most 15 digits and at least 0.000001. Above
    /// that JavaScript and .NET write the same number differently.
    /// </summary>
    public static string? Exact(JsonElement number)
    {
        var d = number.GetDouble();
        if (d == Math.Truncate(d))
            return Math.Abs(d) <= 9_007_199_254_740_991 ? ((long)d).ToString(CultureInfo.InvariantCulture) : null;
        if (Math.Abs(d) < 1e-6)
            return null;
        // through decimal, whose text never has an exponent (0.00001, not 1E-05)
        var text = decimal.Parse(d.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        return text.TrimStart('-').TrimStart('0', '.').Count(char.IsAsciiDigit) <= 15 ? text : null;
    }

    private void Any(JsonElement value, int depth)
    {
        if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array && depth > TextForm.MaxDepth)
            throw new JsonException($"The JSON of a text is nested deeper than {TextForm.MaxDepth}.");
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                _out.Append('{');
                var first = true;
                string? before = null;
                foreach (var member in value.EnumerateObject().OrderBy(m => m.Name, StringComparer.Ordinal))
                {
                    if (member.Name == before)
                        throw new JsonException($"The member '{member.Name}' stands twice.");
                    before = member.Name;
                    if (!first)
                        _out.Append(',');
                    first = false;
                    Quoted(member.Name);
                    _out.Append(':');
                    Any(member.Value, depth + 1);
                }

                _out.Append('}');
                break;
            case JsonValueKind.Array:
                _out.Append('[');
                var at = 0;
                foreach (var item in value.EnumerateArray())
                {
                    if (at++ > 0)
                        _out.Append(',');
                    Any(item, depth + 1);
                }

                _out.Append(']');
                break;
            case JsonValueKind.String:
                Quoted(value.GetString()!);
                break;
            case JsonValueKind.Number:
                _out.Append(Exact(value) ?? value.GetRawText());
                break;
            default:
                _out.Append(value.GetRawText());
                break;
        }
    }

    private void Part(TextPart p)
    {
        Begin();
        Text("id", p.Id);
        Text("kind", p.Kind);
        NumberUnless("level", p.Level, 0);
        Number("start", p.Start);
        Text("style", p.Style);
        List("runs", p.Runs, static (w, r) => w.Run(r));
        Text("image", p.Image);
        Text("alt", p.Alt);
        Number("width", p.Width);
        List("columns", p.Columns, static (w, c) => w.Column(c));
        True("head", p.Head);
        List("rows", p.Rows, static (w, r) => w.Row(r));
        Value("data", p.Data);
        End(p.Unknown);
    }

    private void Column(TextColumn c)
    {
        Begin();
        Text("id", c.Id);
        End(c.Unknown);
    }

    private void Row(TextRow r)
    {
        Begin();
        Text("id", r.Id);
        List("cells", r.Cells, static (w, c) => w.Cell(c));
        End(r.Unknown);
    }

    private void Cell(TextCell c)
    {
        Begin();
        List("lines", c.Lines, static (w, l) => w.Line(l));
        End(c.Unknown);
    }

    private void Line(TextLine l)
    {
        Begin();
        Text("kind", l.Kind);
        NumberUnless("level", l.Level, 0);
        Number("start", l.Start);
        Text("style", l.Style);
        List("runs", l.Runs, static (w, r) => w.Run(r));
        End(l.Unknown);
    }

    private void Run(TextRun r)
    {
        Begin();
        Text("text", r.Text);
        Text("target", r.Target);
        Text("id", r.Id);
        Text("inline", r.Inline);
        Value("data", r.Data);
        Text("alt", r.Alt);
        True("bold", r.Bold);
        True("italic", r.Italic);
        Text("style", r.Style);
        Text("link", r.Link);
        End(r.Unknown);
    }

    private void Begin()
    {
        _out.Append('{');
        _first = true;
    }

    private void End(IReadOnlyDictionary<string, JsonElement>? unknown)
    {
        if (unknown is not null)
            foreach (var (name, value) in unknown)                             // sorted by TextForm
                Value(name, value);
        _out.Append('}');
        _first = false;
    }

    private void Name(string name)
    {
        if (!_first)
            _out.Append(',');
        _first = false;
        Quoted(name);
        _out.Append(':');
    }

    private void List<T>(string name, IReadOnlyList<T>? items, Action<TextJsonWriter, T> write)
    {
        if (items is null)
            return;
        Name(name);
        _out.Append('[');
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
                _out.Append(',');
            write(this, items[i]);
        }

        _out.Append(']');
        _first = false;
    }

    private void Text(string name, string? value)
    {
        if (value is null)
            return;
        Name(name);
        Quoted(value);
    }

    private void NumberUnless(string name, int value, int none) => Number(name, value == none ? null : value);

    private void Number(string name, int? value)
    {
        if (value is not { } number)
            return;
        Name(name);
        _out.Append(CultureInfo.InvariantCulture, $"{number}");
    }

    private void True(string name, bool value)
    {
        if (!value)
            return;
        Name(name);
        _out.Append("true");
    }

    private void Value(string name, JsonElement? value)
    {
        if (value is not { } any)
            return;
        Name(name);
        _out.Append(any.GetRawText());
    }

    private void Quoted(string text)
    {
        _out.Append('"');
        var rest = text.AsSpan();
        for (var at = rest.IndexOfAny(Escaped); at >= 0; at = rest.IndexOfAny(Escaped))
        {
            _out.Append(rest[..at]);
            _ = rest[at] switch
            {
                '"' => _out.Append("\\\""),
                '\\' => _out.Append("\\\\"),
                '\n' => _out.Append("\\n"),
                '\r' => _out.Append("\\r"),
                '\t' => _out.Append("\\t"),
                '\b' => _out.Append("\\b"),
                '\f' => _out.Append("\\f"),
                var c => _out.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"),
            };
            rest = rest[(at + 1)..];
        }

        _out.Append(rest).Append('"');
    }
}
