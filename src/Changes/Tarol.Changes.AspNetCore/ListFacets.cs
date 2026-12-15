using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Tarol.Queries;
using Tarol.Results;

namespace Tarol.Changes.AspNetCore;

/// <summary>
/// A facet of a generated list (queries.md §27): a query-string filter of an enum, a boolean or an id that the list can count its
/// rows by (<c>?facets=state,categories</c>). Its name is the filter's key, its values are written as the filter reads them: an
/// enum by its member's name, an id as a UUID, a boolean as <c>true</c>/<c>false</c>.
/// </summary>
public sealed class ListFacet
{
    private readonly Func<object, string>? _text;

    private ListFacet(string name, string column, string kind, Func<object, string>? text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        Name = name;
        Column = column;
        Kind = kind;
        _text = text;
    }

    /// <summary>The query key and JSON name (the filter's key, e.g. <c>state</c>).</summary>
    public string Name { get; }

    /// <summary>The projection column it counts by.</summary>
    public string Column { get; }

    /// <summary><c>"enum"</c>, <c>"boolean"</c> or <c>"uuid"</c>: the OpenAPI kind of its values.</summary>
    public string Kind { get; }

    /// <summary>A facet over an enum column (stored as its number; written by the member's name).</summary>
    /// <typeparam name="TEnum">The enum.</typeparam>
    /// <param name="name">The query key.</param>
    /// <param name="column">The column.</param>
    /// <returns>The facet.</returns>
    public static ListFacet Enum<TEnum>(string name, string column)
        where TEnum : struct, Enum
    {
        var names = new Dictionary<long, string>();
        foreach (var value in System.Enum.GetValues<TEnum>())
            names.TryAdd(Convert.ToInt64(value, CultureInfo.InvariantCulture), System.Enum.GetName(value)!);
        // a number no member has (a member removed since the row was written) is written as the number
        return new ListFacet(name, column, "enum", stored =>
        {
            var number = Convert.ToInt64(stored, CultureInfo.InvariantCulture);
            return names.TryGetValue(number, out var text) ? text : number.ToString(CultureInfo.InvariantCulture);
        });
    }

    /// <summary>A facet over a boolean column.</summary>
    /// <param name="name">The query key.</param>
    /// <param name="column">The column.</param>
    /// <returns>The facet.</returns>
    public static ListFacet Boolean(string name, string column) => new(name, column, "boolean", null);

    /// <summary>A facet over an id (<c>uuid</c>) column, or the elements of an id array.</summary>
    /// <param name="name">The query key.</param>
    /// <param name="column">The column.</param>
    /// <returns>The facet.</returns>
    public static ListFacet Id(string name, string column) => new(name, column, "uuid", null);

    /// <summary>Writes one stored value as <c>"value"</c>.</summary>
    /// <param name="writer">The writer.</param>
    /// <param name="value">The stored value; <see langword="null"/> for the rows whose column is null.</param>
    public void WriteValue(Utf8JsonWriter writer, object? value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        switch (value)
        {
            case null:
                writer.WriteNull("value");
                break;
            case bool b when Kind == "boolean":
                writer.WriteBoolean("value", b);
                break;
            case Guid id when Kind == "uuid":
                writer.WriteString("value", id);
                break;
            default:
                writer.WriteString("value", _text is null ? Convert.ToString(value, CultureInfo.InvariantCulture) : _text(value));
                break;
        }
    }
}

public sealed partial class ChangeEndpoints
{
    /// <summary>The query key of a list's facets (<c>?facets=state,categories</c>, or the key repeated).</summary>
    public const string FacetsKey = "facets";

    /// <summary>
    /// The facets a list request asks for (queries.md §27): the <c>facets</c> key, repeated or comma-separated, each one of
    /// <paramref name="known"/> by name (case-insensitive), at most <see cref="ListQuery.MaxFacets"/>; a name twice counts once.
    /// An unknown name is a field error <c>facets</c>/<c>Unknown</c>, too many <c>facets</c>/<c>Range</c>.
    /// </summary>
    /// <param name="http">The request.</param>
    /// <param name="known">The list's facets.</param>
    /// <param name="errors">Collects the field errors.</param>
    /// <returns>The facets asked for, in the request's order.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static IReadOnlyList<ListFacet> Facets(HttpContext http, IReadOnlyList<ListFacet> known, ref List<FieldError>? errors)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(known);
        var values = http.Request.Query[FacetsKey];
        if (values.Count == 0)
            return [];
        var chosen = new List<ListFacet>();
        foreach (var text in values)
            foreach (var part in (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                ListFacet? facet = null;
                foreach (var candidate in known)
                    if (string.Equals(candidate.Name, part, StringComparison.OrdinalIgnoreCase))
                        facet = candidate;
                if (facet is null)
                    (errors ??= []).Add(new FieldError(FacetsKey, UnknownKeyCode,
                        known.Count == 0 ? "this list has no facets" : $"'{part}' is not one of {string.Join(", ", known.Select(static f => f.Name))}"));
                else if (!chosen.Contains(facet))
                    chosen.Add(facet);
            }
        if (chosen.Count > ListQuery.MaxFacets)
            (errors ??= []).Add(new FieldError(FacetsKey, "Range", $"at most {ListQuery.MaxFacets}"));
        return chosen;
    }

    // "facets": { "state": [{ "value": "Open", "count": 4 }, …], … }, "facetsCapped": ["owner"]
    private static void WriteFacets(Utf8JsonWriter writer, IReadOnlyList<ListFacet> facets, IReadOnlyList<Facet>? counted)
    {
        if (facets.Count == 0 || counted is null)
            return;
        writer.WriteStartObject(FacetsKey);
        for (var i = 0; i < facets.Count; i++)
        {
            writer.WriteStartArray(facets[i].Name);
            foreach (var value in counted[i].Values)
            {
                writer.WriteStartObject();
                facets[i].WriteValue(writer, value.Value);
                writer.WriteNumber("count", value.Count);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
        writer.WriteStartArray("facetsCapped");
        for (var i = 0; i < facets.Count; i++)
            if (counted[i].Capped)
                writer.WriteStringValue(facets[i].Name);
        writer.WriteEndArray();
    }
}
