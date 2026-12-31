using System.Text.Json;

namespace Tarol.RichText;

/// <summary>
/// Reads a text by hand, not through the application's JSON settings: they can't change what a stored text says. What isn't this shape
/// at all is a <see cref="JsonException"/>; whether a well-formed text is allowed is the check's business (<see cref="TextCheck"/>).
/// </summary>
internal static class TextJsonReader
{
    private delegate T ReadItem<out T>(ref Utf8JsonReader reader);

    /// <summary>Reads the text the reader stands on.</summary>
    public static FormattedText Text(ref Utf8JsonReader reader)
    {
        Begin(ref reader, "A text");
        // v can stand anywhere (jsonb orders members by their length), and it decides how the rest is read
        var version = Version(reader);
        IReadOnlyList<TextPart>? parts = null;
        Dictionary<string, JsonElement>? beside = null;
        var seen = 0;
        while (Member(ref reader, out var name))
        {
            switch (name)
            {
                case "v":
                    Once(ref seen, 0, name);
                    break;
                case "parts" when version == FormattedText.CurrentVersion:
                    Once(ref seen, 1, name);
                    parts = List(ref reader, name, static (ref r) => Part(ref r));
                    break;
                default:
                    Keep(ref beside, name, ref reader);
                    break;
            }
        }

        if (version != FormattedText.CurrentVersion)
            return FormattedText.OfOtherVersion(version, beside);
        return FormattedText.Of(parts ?? throw new JsonException("A text needs its 'parts'."), beside);
    }

    private static int Version(Utf8JsonReader ahead)
    {
        while (Member(ref ahead, out var name))
        {
            if (name == "v")
                return Int(ref ahead, name) ?? throw new JsonException("A text's 'v' must be a whole number.");
            Skip(ref ahead);
        }

        throw new JsonException("A text needs its version 'v'.");
    }

    /// <summary>Reads the part the reader stands on, as it was written (not normal yet).</summary>
    public static TextPart Part(ref Utf8JsonReader reader)
    {
        Begin(ref reader, "A part");
        string? id = null, kind = null, style = null, image = null, alt = null;
        int? level = null, start = null, width = null;
        bool? head = null;
        JsonElement? data = null;
        IReadOnlyList<TextRun>? runs = null;
        IReadOnlyList<TextColumn>? columns = null;
        IReadOnlyList<TextRow>? rows = null;
        Dictionary<string, JsonElement>? unknown = null;
        var seen = 0;
        while (Member(ref reader, out var name))
        {
            switch (name)
            {
                case "id":
                    Once(ref seen, 0, name);
                    id = String(ref reader, name);
                    break;
                case "kind":
                    Once(ref seen, 1, name);
                    kind = String(ref reader, name);
                    break;
                case "level":
                    Once(ref seen, 2, name);
                    level = Int(ref reader, name);
                    break;
                case "start":
                    Once(ref seen, 3, name);
                    start = Int(ref reader, name);
                    break;
                case "style":
                    Once(ref seen, 4, name);
                    style = String(ref reader, name);
                    break;
                case "runs":
                    Once(ref seen, 5, name);
                    runs = List(ref reader, name, static (ref r) => Run(ref r));
                    break;
                case "image":
                    Once(ref seen, 6, name);
                    image = String(ref reader, name);
                    break;
                case "alt":
                    Once(ref seen, 7, name);
                    alt = String(ref reader, name);
                    break;
                case "width":
                    Once(ref seen, 8, name);
                    width = Int(ref reader, name);
                    break;
                case "columns":
                    Once(ref seen, 9, name);
                    columns = List(ref reader, name, static (ref r) => Column(ref r));
                    break;
                case "head":
                    Once(ref seen, 10, name);
                    head = Bool(ref reader, name);
                    break;
                case "rows":
                    Once(ref seen, 11, name);
                    rows = List(ref reader, name, static (ref r) => Row(ref r));
                    break;
                case "data":
                    Once(ref seen, 12, name);
                    data = Any(ref reader);
                    break;
                default:
                    Keep(ref unknown, name, ref reader);
                    break;
            }
        }

        return new TextPart
        {
            Id = id ?? "",
            Kind = kind ?? throw new JsonException("A part needs its 'kind'."),
            Level = level ?? 0,
            Start = start,
            Style = style,
            Runs = runs,
            Image = image,
            Alt = alt,
            Width = width,
            Columns = columns,
            Head = head ?? false,
            Rows = rows,
            Data = data,
            Unknown = unknown,
        };
    }

    /// <summary>Reads the run the reader stands on, as it was written (not normal yet).</summary>
    public static TextRun Run(ref Utf8JsonReader reader)
    {
        Begin(ref reader, "A run");
        string? text = null, target = null, id = null, inline = null, alt = null, style = null, link = null;
        bool? bold = null, italic = null;
        JsonElement? data = null;
        Dictionary<string, JsonElement>? unknown = null;
        var seen = 0;
        while (Member(ref reader, out var name))
        {
            switch (name)
            {
                case "text":
                    Once(ref seen, 0, name);
                    text = String(ref reader, name);
                    break;
                case "target":
                    Once(ref seen, 1, name);
                    target = String(ref reader, name);
                    break;
                case "id":
                    Once(ref seen, 2, name);
                    id = String(ref reader, name);
                    break;
                case "inline":
                    Once(ref seen, 3, name);
                    inline = String(ref reader, name);
                    break;
                case "data":
                    Once(ref seen, 4, name);
                    data = Any(ref reader);
                    break;
                case "alt":
                    Once(ref seen, 5, name);
                    alt = String(ref reader, name);
                    break;
                case "bold":
                    Once(ref seen, 6, name);
                    bold = Bool(ref reader, name);
                    break;
                case "italic":
                    Once(ref seen, 7, name);
                    italic = Bool(ref reader, name);
                    break;
                case "style":
                    Once(ref seen, 8, name);
                    style = String(ref reader, name);
                    break;
                case "link":
                    Once(ref seen, 9, name);
                    link = String(ref reader, name);
                    break;
                default:
                    Keep(ref unknown, name, ref reader);
                    break;
            }
        }

        return new TextRun
        {
            Text = text,
            Target = target,
            Id = id,
            Inline = inline,
            Data = data,
            Alt = alt,
            Bold = bold ?? false,
            Italic = italic ?? false,
            Style = style,
            Link = link,
            Unknown = unknown,
        };
    }

    private static TextColumn Column(ref Utf8JsonReader reader)
    {
        Begin(ref reader, "A column");
        string? id = null;
        Dictionary<string, JsonElement>? unknown = null;
        var seen = 0;
        while (Member(ref reader, out var name))
        {
            if (name == "id")
            {
                Once(ref seen, 0, name);
                id = String(ref reader, name);
            }
            else
                Keep(ref unknown, name, ref reader);
        }

        return new TextColumn { Id = id ?? "", Unknown = unknown };
    }

    private static TextRow Row(ref Utf8JsonReader reader)
    {
        Begin(ref reader, "A row");
        string? id = null;
        IReadOnlyList<TextCell>? cells = null;
        Dictionary<string, JsonElement>? unknown = null;
        var seen = 0;
        while (Member(ref reader, out var name))
        {
            switch (name)
            {
                case "id":
                    Once(ref seen, 0, name);
                    id = String(ref reader, name);
                    break;
                case "cells":
                    Once(ref seen, 1, name);
                    cells = List(ref reader, name, static (ref r) => Cell(ref r));
                    break;
                default:
                    Keep(ref unknown, name, ref reader);
                    break;
            }
        }

        return new TextRow { Id = id ?? "", Cells = cells ?? throw new JsonException("A row needs its 'cells'."), Unknown = unknown };
    }

    private static TextCell Cell(ref Utf8JsonReader reader)
    {
        Begin(ref reader, "A cell");
        IReadOnlyList<TextLine>? lines = null;
        Dictionary<string, JsonElement>? unknown = null;
        var seen = 0;
        while (Member(ref reader, out var name))
        {
            if (name == "lines")
            {
                Once(ref seen, 0, name);
                lines = List(ref reader, name, static (ref r) => Line(ref r));
            }
            else
                Keep(ref unknown, name, ref reader);
        }

        return new TextCell { Lines = lines ?? throw new JsonException("A cell needs its 'lines'."), Unknown = unknown };
    }

    private static TextLine Line(ref Utf8JsonReader reader)
    {
        Begin(ref reader, "A line");
        string? kind = null, style = null;
        int? level = null, start = null;
        IReadOnlyList<TextRun>? runs = null;
        Dictionary<string, JsonElement>? unknown = null;
        var seen = 0;
        while (Member(ref reader, out var name))
        {
            switch (name)
            {
                case "kind":
                    Once(ref seen, 0, name);
                    kind = String(ref reader, name);
                    break;
                case "level":
                    Once(ref seen, 1, name);
                    level = Int(ref reader, name);
                    break;
                case "start":
                    Once(ref seen, 2, name);
                    start = Int(ref reader, name);
                    break;
                case "style":
                    Once(ref seen, 3, name);
                    style = String(ref reader, name);
                    break;
                case "runs":
                    Once(ref seen, 4, name);
                    runs = List(ref reader, name, static (ref r) => Run(ref r));
                    break;
                default:
                    Keep(ref unknown, name, ref reader);
                    break;
            }
        }

        return new TextLine
        {
            Kind = kind ?? throw new JsonException("A line needs its 'kind'."),
            Level = level ?? 0,
            Start = start,
            Style = style,
            Runs = runs ?? throw new JsonException("A line needs its 'runs'."),
            Unknown = unknown,
        };
    }

    // ---- one value ----

    private static void Begin(ref Utf8JsonReader reader, string what)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException($"{what} is a JSON object.");
    }

    /// <summary>Goes to the next member's value; <see langword="false"/> at the end of the object.</summary>
    private static bool Member(ref Utf8JsonReader reader, out string name)
    {
        Next(ref reader);
        if (reader.TokenType != JsonTokenType.PropertyName)
        {
            name = "";
            return false;
        }

        name = Characters(ref reader);
        Next(ref reader);
        return true;
    }

    private static void Next(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
            throw new JsonException("The JSON of a text is cut off.");
    }

    private static void Skip(ref Utf8JsonReader reader)
    {
        if (!reader.TrySkip())
            throw new JsonException("The JSON of a text is cut off.");
    }

    private static void Once(ref int seen, int member, string name)
    {
        if ((seen & (1 << member)) != 0)
            throw new JsonException($"The member '{name}' stands twice.");
        seen |= 1 << member;
    }

    private static void Keep(ref Dictionary<string, JsonElement>? unknown, string name, ref Utf8JsonReader reader)
    {
        unknown ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (!unknown.TryAdd(name, Any(ref reader)))
            throw new JsonException($"The member '{name}' stands twice.");
    }

    private static JsonElement Any(ref Utf8JsonReader reader) => JsonElement.ParseValue(ref reader);

    private static string? String(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.Null => null,
        JsonTokenType.String => Characters(ref reader),
        _ => throw new JsonException($"The member '{name}' must be a text."),
    };

    /// <summary>JSON can write half a surrogate pair (<c>"\ud800"</c>); no text can hold it.</summary>
    private static string Characters(ref Utf8JsonReader reader)
    {
        try
        {
            return reader.GetString()!;
        }
        catch (InvalidOperationException e)
        {
            throw new JsonException("A text of the JSON holds half a character.", e);
        }
    }

    /// <summary>1.0 is 1: JavaScript has one kind of number.</summary>
    private static int? Int(ref Utf8JsonReader reader, string name)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (reader.TryGetInt32(out var number))
                return number;
            if (reader.TryGetDouble(out var d) && d == Math.Truncate(d) && d is >= int.MinValue and <= int.MaxValue)
                return (int)d;
        }

        throw new JsonException($"The member '{name}' must be a whole number.");
    }

    private static bool? Bool(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.Null => null,
        JsonTokenType.True => true,
        JsonTokenType.False => false,
        _ => throw new JsonException($"The member '{name}' must be true or false."),
    };

    private static List<T>? List<T>(ref Utf8JsonReader reader, string name, ReadItem<T> read)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException($"The member '{name}' must be a list.");
        var items = new List<T>();
        for (Next(ref reader); reader.TokenType != JsonTokenType.EndArray; Next(ref reader))
            items.Add(read(ref reader));
        return items;
    }
}
