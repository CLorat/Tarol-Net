using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.RichText;
using Tarol.Validations;

var text = FormattedText.Create([new TextPart { Kind = TextPartKinds.Heading, Level = 2, Runs = [new TextRun { Text = "Receiving goods" }] }]);
var json = JsonSerializer.Serialize(new WriteText(text), ConsumerJson.Default.WriteText);
var read = JsonSerializer.Deserialize(json, ConsumerJson.Default.WriteText)!;
var errors = TextCheck.Check(new TextRules { Headings = [1] }, read.Text, null, new HashSet<TextTarget>()).ToInvalid("text");
var valid = read.Validated();
var newer = new WriteText(FormattedText.Parse("""{"v":2}""")).Validated();

if (read.Text != text || !valid.IsSuccess || newer.IsSuccess || errors?.Errors is not [{ Code: TextErrors.NotAllowedCode }] || TextComparer.Compare(FormattedText.Empty, text).Changed != 1)
{
    Console.Error.WriteLine($"Tarol.RichText package consumer: unexpected result {json} {errors} {valid} {newer}");
    return 1;
}

Console.WriteLine($"Tarol.RichText package consumer: {json}");
return 0;

internal sealed partial record WriteText(FormattedText Text) : IValidatable;

[JsonSerializable(typeof(WriteText))]
internal sealed partial class ConsumerJson : JsonSerializerContext;
