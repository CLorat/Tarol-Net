using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tarol.RichText.Tests;

/// <summary>The three kinds of a made-up application the shared samples are written for: a tick, a live table, a formula.</summary>
internal static class Demo
{
    public static TextKinds Kinds { get; } = new(new CheckItem(), new Assets(), new Formula());

    public sealed class CheckItem() : TextKind("demo.check", TextKindPlace.Line)
    {
        public override string? Check(JsonElement data) => data.EnumerateObject().All(m => m is { Name: "done", Value.ValueKind: JsonValueKind.True }) ? null : "done";

        public override string? AltOf(JsonElement data) => data.TryGetProperty("done", out _) ? "[x]" : "[ ]";
    }

    public sealed class Assets() : TextKind("demo.assets", TextKindPlace.Object)
    {
        public override string? Check(JsonElement data)
            => data.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() is { Length: <= 40 }
                && data.EnumerateObject().All(m => m.Name is "type" or "near") ? null : "type";

        public override IEnumerable<TextTarget> Targets(JsonElement data)
            => data.TryGetProperty("near", out var near) && near.ValueKind == JsonValueKind.String ? [new("asset", near.GetString()!)] : [];
    }

    public sealed class Formula() : TextKind("demo.formula", TextKindPlace.Inline)
    {
        public override string? Check(JsonElement data)
            => data.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String && source.GetString() is { Length: >= 1 and <= 200 }
                && data.EnumerateObject().Count() == 1 ? null : "source";

        public override string? AltOf(JsonElement data) => data.GetProperty("source").GetString();
    }
}

/// <summary>An application's JSON with settings nobody of this package chose: every one of them would break a text that followed it.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseUpper, DefaultIgnoreCondition = JsonIgnoreCondition.Never, WriteIndented = true,
    UseStringEnumConverter = false, NumberHandling = JsonNumberHandling.WriteAsString, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(TextComparison)), JsonSerializable(typeof(TextRules)), JsonSerializable(typeof(TextStyle)), JsonSerializable(typeof(List<TextError>))]
[JsonSerializable(typeof(Holder))]
internal sealed partial class OddJson : JsonSerializerContext;

internal sealed record Holder(FormattedText Text, FormattedText? Note, TextPart? Part, TextRun? Run);
