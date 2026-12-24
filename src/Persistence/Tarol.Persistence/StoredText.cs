using System.Text.Json;
using Tarol.Results;

namespace Tarol.Persistence;

/// <summary>Finds the text a store must not commit (<see cref="StoreErrors.InvalidText"/>).</summary>
internal static class StoredText
{
    /// <summary>The field errors of <paramref name="json"/>, or <see langword="null"/> when a store can keep it.</summary>
    /// <param name="json">The serializer's output, before sealing.</param>
    /// <param name="reserved">Whether text that starts like an envelope is refused too.</param>
    public static Invalid? Check(ReadOnlySpan<byte> json, bool reserved)
    {
        // the usual case is two byte searches: a control character is always escaped, and so may be a letter of the prefix
        if (json.IndexOf("\\u00"u8) < 0 && !(reserved && PersonalJson.HasEnvelope(json)))
            return null;
        var reader = new Utf8JsonReader(json);
        while (reader.Read())
        {
            if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName && Code(ref reader, reserved) is not null)
                return Fields(json, reserved);
        }

        return null;
    }

    private static string? Code(ref Utf8JsonReader reader, bool reserved)
    {
        reserved &= reader.TokenType == JsonTokenType.String;
        return reader.ValueIsEscaped ? Code(reader.GetString()!, reserved)
            : reserved && Envelope.IsEnvelope(reader.ValueSpan) ? StoreErrors.ReservedTextCode : null;
    }

    private static string? Code(string text, bool reserved)
        => text.Contains('\0', StringComparison.Ordinal) ? StoreErrors.NulTextCode
            : reserved && text.StartsWith("tdp1.", StringComparison.Ordinal) && text.Length > Envelope.Prefix.Length ? StoreErrors.ReservedTextCode : null;

    private static Invalid Fields(ReadOnlySpan<byte> json, bool reserved)
    {
        var errors = new List<FieldError>();
        var reader = new Utf8JsonReader(json);
        using var document = JsonDocument.ParseValue(ref reader);
        Walk(document.RootElement, "", reserved, errors);
        return new Invalid(errors);
    }

    private static void Walk(JsonElement value, string path, bool reserved, List<FieldError> errors)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var member in value.EnumerateObject())
                {
                    if (Code(member.Name, reserved: false) is { } name)
                        errors.Add(Error(path, name));                    // a dictionary's key: the error names the dictionary
                    else
                        Walk(member.Value, path.Length == 0 ? member.Name : path + "." + member.Name, reserved, errors);
                }

                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in value.EnumerateArray())
                    Walk(item, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{path}[{index++}]"), reserved, errors);
                break;
            case JsonValueKind.String when Code(value.GetString()!, reserved) is { } code:
                errors.Add(Error(path, code));
                break;
        }
    }

    private static FieldError Error(string path, string code)
        => new(path, code, code == StoreErrors.NulTextCode ? "the character U+0000 cannot be stored" : "text cannot start with 'tdp1.'");
}
