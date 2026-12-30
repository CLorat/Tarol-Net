using System.Text.Json.Serialization;

namespace Tarol.Changes.AspNetCore;

/// <summary>
/// The values <c>Option&lt;T&gt;</c> reads and writes without the application's context (the list of Tarol.Options' converter), for the
/// OpenAPI document: a context lists <c>Option&lt;DateOnly&gt;</c> but not <c>DateOnly</c>, because the converter hides it from the source
/// generator, and the document asks for the schema of the value.
/// </summary>
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(DateOnly))]
[JsonSerializable(typeof(TimeOnly))]
[JsonSerializable(typeof(TimeSpan))]
internal sealed partial class OptionValueJson : JsonSerializerContext;
