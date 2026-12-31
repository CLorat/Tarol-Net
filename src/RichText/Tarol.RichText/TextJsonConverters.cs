using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tarol.RichText;

/// <summary>
/// The JSON of a <see cref="FormattedText"/>: its normal form, written raw, so that the application's settings (null handling, naming,
/// escaping, indenting) can't change it. It stands on the type; nobody registers it.
/// </summary>
public sealed class FormattedTextJsonConverter : JsonConverter<FormattedText>
{
    /// <inheritdoc/>
    public override FormattedText Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => TextJsonReader.Text(ref reader);

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, FormattedText value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteRawValue(value.Json, skipInputValidation: true);
    }
}

/// <summary>The JSON of a <see cref="TextPart"/> on its own, as in a <see cref="TextComparison"/>: its normal form, whatever the application's settings are.</summary>
public sealed class TextPartJsonConverter : JsonConverter<TextPart>
{
    /// <inheritdoc/>
    public override TextPart Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => TextForm.Normal(TextJsonReader.Part(ref reader));

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, TextPart value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteRawValue(Encoding.UTF8.GetBytes(TextJsonWriter.Of(TextForm.Normal(value))), skipInputValidation: true);
    }
}

/// <summary>The JSON of a <see cref="TextRun"/> on its own, as in a <see cref="TextComparison"/>: its normal form, whatever the application's settings are.</summary>
public sealed class TextRunJsonConverter : JsonConverter<TextRun>
{
    /// <inheritdoc/>
    public override TextRun Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => TextForm.Normal(TextJsonReader.Run(ref reader));

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, TextRun value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteRawValue(Encoding.UTF8.GetBytes(TextJsonWriter.Of(TextForm.Normal(value))), skipInputValidation: true);
    }
}
