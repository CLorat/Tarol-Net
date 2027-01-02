using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tarol.Options;
using Tarol.Results;

namespace Tarol.Changes.AspNetCore;

/// <summary>What happens to a member of a request's JSON that its type doesn't have: a misspelt one, or one of a newer or older page (<see cref="ChangeEndpointOptions.UnknownMembers"/>).</summary>
public enum UnknownMembers
{
    /// <summary>It is left out without a word, wherever it stands.</summary>
    Ignored,

    /// <summary>
    /// In a record inside the input, in any depth, it is refused: 400 with <see cref="ChangeEndpoints.UnknownKeyCode"/> at its path (<c>frame.widht</c>, <c>lines[2].skuu</c>). Beside the
    /// input's own members it is left out, where clients also send what the route says already.
    /// </summary>
    RefusedInRecords,

    /// <summary>Beside the input's own members too, apart from those of the route.</summary>
    Refused,
}

public sealed partial class ChangeEndpoints
{
    private const int MaxUnknownName = 100;                                     // it is the caller's text, sent back

    /// <summary>
    /// <see cref="TryValue{TMember}(ref Utf8JsonReader, out TMember)"/>, and adds an error for every member its records don't have
    /// (<see cref="ChangeEndpointOptions.UnknownMembers"/>). What a record has is asked of the application's JSON context, which read it; of a type with a converter of its
    /// own only that converter knows.
    /// </summary>
    /// <typeparam name="TMember">The member type.</typeparam>
    /// <param name="reader">A reader on the value's first token.</param>
    /// <param name="field">The member's path.</param>
    /// <param name="errors">The errors so far; created when one is added.</param>
    /// <param name="value">The value.</param>
    /// <returns>Whether the value is valid JSON for <typeparamref name="TMember"/>.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool TryValue<TMember>(ref Utf8JsonReader reader, string field, ref List<FieldError>? errors, out TMember? value)
    {
        var start = reader;
        if (!TryValue(ref reader, out value))
            return false;
        if (start.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && Options.UnknownMembers != UnknownMembers.Ignored && Json.ReferenceHandler is null)      // with one, $id and $ref stand between the members
            Unknown(ref start, Json.GetTypeInfo<TMember>(), field, ref errors);
        return true;
    }

    /// <summary>Passes over a member the input doesn't have, or refuses it (<see cref="UnknownMembers.Refused"/>).</summary>
    /// <param name="reader">A reader on the property name; afterwards on the last token of its value.</param>
    /// <param name="errors">The errors so far; created when one is added.</param>
    /// <param name="route">The JSON names of the members the route gives: they may stand in the body too.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void Unknown(ref Utf8JsonReader reader, ref List<FieldError>? errors, params ReadOnlySpan<string> route)
    {
        var known = Options.UnknownMembers != UnknownMembers.Refused;
        foreach (var name in route)
            known = known || Is(ref reader, name);
        if (!known)
            (errors ??= []).Add(UnknownAt("", reader.GetString()!));
        reader.Read();
        reader.Skip();
    }

    // the reader is on the value's first token, and on its last one afterwards (unless there are enough errors)
    private void Unknown(ref Utf8JsonReader reader, JsonTypeInfo type, string path, ref List<FieldError>? errors)
    {
        if (ValueOf(type.Type) is { } inner && Json.TryGetTypeInfo(inner, out var held))
            type = held;                                                        // a T? calls itself an object without any members
        switch (type.Kind)
        {
            case JsonTypeInfoKind.Object when reader.TokenType == JsonTokenType.StartObject && type.PolymorphismOptions is null:
                Members(ref reader, type, path, ref errors);
                break;
            case JsonTypeInfoKind.Enumerable when reader.TokenType == JsonTokenType.StartArray && Holding(type) is { } element:
                for (var i = 0; reader.Read() && reader.TokenType != JsonTokenType.EndArray && !Full(errors); i++)
                    Unknown(ref reader, element, string.Create(CultureInfo.InvariantCulture, $"{path}[{i}]"), ref errors);
                break;
            case JsonTypeInfoKind.Dictionary when reader.TokenType == JsonTokenType.StartObject && Holding(type) is { } element:
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName && !Full(errors))
                {
                    var key = Short(reader.GetString()!);
                    reader.Read();
                    Unknown(ref reader, element, $"{path}[{key}]", ref errors);
                }

                break;
            default:
                reader.Skip();
                break;
        }
    }

    private void Members(ref Utf8JsonReader reader, JsonTypeInfo type, string path, ref List<FieldError>? errors)
    {
        var open = type.UnmappedMemberHandling == JsonUnmappedMemberHandling.Skip;     // the record says itself that it takes any
        foreach (var property in type.Properties)
            open |= property.IsExtensionData;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName && !Full(errors))
        {
            var name = reader.GetString()!;
            JsonPropertyInfo? member = null;
            foreach (var property in type.Properties)
            {
                if (!string.Equals(property.Name, name, Json.PropertyNameCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                    || property is { Get: null, Set: null })                    // [JsonIgnore]: never written, so nobody sends it back, and never read
                    continue;
                member = property;
                break;
            }

            if (member is null && !open)
                (errors ??= []).Add(UnknownAt(path + ".", name));
            reader.Read();
            if (member is { CustomConverter: null } && Json.TryGetTypeInfo(member.PropertyType, out var info))
                Unknown(ref reader, info, path + "." + member.Name, ref errors);
            else
                reader.Skip();
        }
    }

    /// <summary>What the elements are; <see langword="null"/> when nothing in them can be unknown.</summary>
    private JsonTypeInfo? Holding(JsonTypeInfo type)
        => type.ElementType is { } element && Json.TryGetTypeInfo(element, out var info) && (info.Kind != JsonTypeInfoKind.None || ValueOf(element) is not null) ? info : null;

    /// <summary>The value's type of an <c>Option&lt;T&gt;</c> or a <c>T?</c>, whose converters hide it.</summary>
    private static Type? ValueOf(Type type)
        => Nullable.GetUnderlyingType(type) ?? (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Option<>) ? type.GetGenericArguments()[0] : null);

    private static FieldError UnknownAt(string path, string name) => new(path + Short(name), UnknownKeyCode, "not a member this request can have");

    private static string Short(string name) => name.Length <= MaxUnknownName ? name : name[..MaxUnknownName] + "…";
}
