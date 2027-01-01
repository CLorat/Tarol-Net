using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Files;
using Tarol.StronglyTypedId;

namespace Tarol.Plans;

/// <summary>
/// Reads and writes both types by hand, not through the application's JSON settings: they can't change what a stored plan says. What isn't this shape at all is a
/// <see cref="JsonException"/>; whether a well-formed one is allowed is the checks' business.
/// </summary>
internal static class PlanJson
{
    public delegate T Reads<out T>(ref Utf8JsonReader reader);

    private const int MaxPath = 60;

    // half a surrogate pair is no character: never written as U+FFFD, which would be another name
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonWriterOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // ---- writing ----

    public static byte[] Of(PlanSheets plan) => Written(plan, static (w, p) =>
    {
        w.WriteStartArray("sheets"u8);
        foreach (var sheet in p.Sheets)
        {
            w.WriteStartObject();
            w.WriteString("id"u8, sheet.Id.Value);
            w.WriteString("name"u8, sheet.Name);
            w.WriteStartObject("picture"u8);
            w.WriteString("id"u8, sheet.Picture.Id.Value);
            if (sheet.Picture.Width > 0)
            {
                w.WriteNumber("width"u8, sheet.Picture.Width);
                w.WriteNumber("height"u8, sheet.Picture.Height);
            }

            if (sheet.Picture.Small is { } small)
                w.WriteString("small"u8, small.Value);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        w.WriteEndArray();
    });

    public static byte[] Of(PlaceOnPlan place) => Written(place, static (w, p) =>
    {
        w.WriteString("of"u8, p.Of);
        if (p.Kind is not null)
            w.WriteString("kind"u8, p.Kind);
        w.WriteString("sheet"u8, p.Sheet.Value);
        w.WriteNumber("x"u8, p.X);
        w.WriteNumber("y"u8, p.Y);
    });

    private static byte[] Written<T>(T value, Action<Utf8JsonWriter, T> members)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, Compact))
        {
            writer.WriteStartObject();
            members(writer, value);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    // ---- reading ----

    public static T Parse<T>(string json, Reads<T> read)
    {
        ArgumentNullException.ThrowIfNull(json);
        byte[] bytes;
        try
        {
            bytes = Utf8.GetBytes(json);
        }
        catch (EncoderFallbackException e)
        {
            throw new JsonException("The JSON holds half a character.", e);
        }

        var reader = new Utf8JsonReader(bytes);
        reader.Read();
        var value = read(ref reader);
        if (reader.Read())
            throw new JsonException("Something follows the value.");
        return value;
    }

    public static PlanSheets Plan(ref Utf8JsonReader reader)
    {
        Begin(ref reader, "A plan");
        List<PlanSheet>? sheets = null;
        string? unknown = null;
        var seen = 0;
        while (Member(ref reader, out var name))
        {
            if (name != "sheets")
            {
                Leave(ref reader, ref unknown, name);
                continue;
            }

            Once(ref seen, 0, name);
            if (reader.TokenType != JsonTokenType.StartArray)
                throw new JsonException("The member 'sheets' must be a list.");
            sheets = [];
            for (Next(ref reader); reader.TokenType != JsonTokenType.EndArray; Next(ref reader))
                sheets.Add(Sheet(ref reader, ref unknown));
        }

        return PlanSheets.Of(sheets ?? throw new JsonException("A plan needs its 'sheets'."), unknown);
    }

    private static PlanSheet Sheet(ref Utf8JsonReader reader, ref string? unknown)
    {
        Begin(ref reader, "A sheet");
        Guid? id = null;
        string? called = null;
        PlanPicture? picture = null;
        var seen = 0;
        while (Member(ref reader, out var name))
        {
            switch (name)
            {
                case "id":
                    Once(ref seen, 0, name);
                    id = Id(ref reader, name);
                    break;
                case "name":
                    Once(ref seen, 1, name);
                    called = Characters(ref reader, name);
                    break;
                case "picture":
                    Once(ref seen, 2, name);
                    picture = Picture(ref reader, ref unknown);
                    break;
                default:
                    Leave(ref reader, ref unknown, $"sheets.{name}");
                    break;
            }
        }

        return new PlanSheet
        {
            Id = (Id<PlanSheet>)(id ?? throw new JsonException("A sheet needs its 'id'.")),
            Name = called ?? throw new JsonException("A sheet needs its 'name'."),
            Picture = picture ?? throw new JsonException("A sheet needs its 'picture'."),
        };
    }

    private static PlanPicture Picture(ref Utf8JsonReader reader, ref string? unknown)
    {
        Begin(ref reader, "A picture");
        Guid? id = null, small = null;
        int? width = null, height = null;
        var seen = 0;
        while (Member(ref reader, out var name))
        {
            switch (name)
            {
                case "id":
                    Once(ref seen, 0, name);
                    id = Id(ref reader, name);
                    break;
                case "width":
                    Once(ref seen, 1, name);
                    width = reader.TokenType == JsonTokenType.Null ? null : Whole(ref reader, name);
                    break;
                case "height":
                    Once(ref seen, 2, name);
                    height = reader.TokenType == JsonTokenType.Null ? null : Whole(ref reader, name);
                    break;
                case "small":
                    Once(ref seen, 3, name);
                    small = reader.TokenType == JsonTokenType.Null ? null : Id(ref reader, name);
                    break;
                default:
                    Leave(ref reader, ref unknown, $"sheets.picture.{name}");
                    break;
            }
        }

        return new PlanPicture
        {
            Id = (Id<IFile>)(id ?? throw new JsonException("A picture needs its 'id'.")),
            Width = width ?? 0,
            Height = height ?? 0,
            Small = small is { } file ? (Id<IFile>)file : null,
        };
    }

    public static PlaceOnPlan Place(ref Utf8JsonReader reader)
    {
        Begin(ref reader, "A place");
        Guid? of = null, sheet = null;
        string? kind = null, unknown = null;
        int? x = null, y = null;
        var seen = 0;
        while (Member(ref reader, out var name))
        {
            switch (name)
            {
                case "of":
                    Once(ref seen, 0, name);
                    of = Id(ref reader, name);
                    break;
                case "kind":
                    Once(ref seen, 1, name);
                    kind = reader.TokenType == JsonTokenType.Null ? null : Characters(ref reader, name);
                    break;
                case "sheet":
                    Once(ref seen, 2, name);
                    sheet = Id(ref reader, name);
                    break;
                case "x":
                    Once(ref seen, 3, name);
                    x = Whole(ref reader, name);
                    break;
                case "y":
                    Once(ref seen, 4, name);
                    y = Whole(ref reader, name);
                    break;
                default:
                    Leave(ref reader, ref unknown, name);
                    break;
            }
        }

        if (of is null || sheet is null || x is null || y is null)
            throw new JsonException("A place needs 'of', 'sheet', 'x' and 'y'.");
        return new PlaceOnPlan(of.Value, (Id<PlanSheet>)sheet.Value, x.Value, y.Value, kind) { Unknown = unknown };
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
        name = "";
        if (reader.TokenType != JsonTokenType.PropertyName)
            return false;
        name = Said(ref reader);
        Next(ref reader);
        return true;
    }

    private static void Next(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
            throw new JsonException("The JSON of a plan is cut off.");
    }

    /// <summary>A later version's member: read as if it weren't there, and remembered for <see cref="PlanSheets.Validate"/>.</summary>
    private static void Leave(ref Utf8JsonReader reader, ref string? unknown, string path)
    {
        if (!reader.TrySkip())
            throw new JsonException("The JSON of a plan is cut off.");
        // it goes into an answer: a hint, not all of it, and never half a character
        unknown ??= path.Length <= MaxPath ? path : path[..(char.IsHighSurrogate(path[MaxPath - 1]) ? MaxPath - 1 : MaxPath)];
    }

    private static void Once(ref int seen, int member, string name)
    {
        if ((seen & (1 << member)) != 0)
            throw new JsonException($"The member '{name}' stands twice.");
        seen |= 1 << member;
    }

    private static Guid Id(ref Utf8JsonReader reader, string name)
    {
        // TryGetGuid throws on half a surrogate pair instead of answering no
        if (reader is { TokenType: JsonTokenType.String, ValueIsEscaped: true })
            _ = Said(ref reader);
        return reader.TokenType == JsonTokenType.String && reader.TryGetGuid(out var id) && id != Guid.Empty ? id : throw new JsonException($"The member '{name}' must be an id.");
    }

    private static string Characters(ref Utf8JsonReader reader, string name)
        => reader.TokenType == JsonTokenType.String ? Said(ref reader) : throw new JsonException($"The member '{name}' must be a text.");

    private static string Said(ref Utf8JsonReader reader)
    {
        try
        {
            return reader.GetString()!;
        }
        catch (InvalidOperationException e)                                    // half a surrogate pair
        {
            throw new JsonException("A text of the JSON holds half a character.", e);
        }
    }

    /// <summary>1.0 is 1: JavaScript has one kind of number.</summary>
    private static int Whole(ref Utf8JsonReader reader, string name)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (reader.TryGetInt32(out var number))
                return number;
            if (reader.TryGetDouble(out var d) && d == Math.Truncate(d) && d is >= int.MinValue and <= int.MaxValue)
                return (int)d;
        }

        throw new JsonException($"The member '{name}' must be a whole number.");
    }
}

/// <summary>The JSON of <see cref="PlanSheets"/>: its normal form, written raw, so that the application's settings can't change it. It stands on the type; nobody registers it.</summary>
public sealed class PlanSheetsJsonConverter : JsonConverter<PlanSheets>
{
    /// <inheritdoc/>
    public override PlanSheets Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => PlanJson.Plan(ref reader);

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, PlanSheets value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteRawValue(value.Json, skipInputValidation: true);
    }
}

/// <summary>The JSON of a <see cref="PlaceOnPlan"/>, whatever the application's settings are. It stands on the type; nobody registers it.</summary>
public sealed class PlaceOnPlanJsonConverter : JsonConverter<PlaceOnPlan>
{
    /// <inheritdoc/>
    public override PlaceOnPlan Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => PlanJson.Place(ref reader);

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, PlaceOnPlan value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteRawValue(PlanJson.Of(value), skipInputValidation: true);
    }
}
