using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Tarol.Persistence;
using Tarol.Results;

namespace Tarol.Queries;

/// <summary>An equality filter on a typed column: <c>column = value</c>, or <c>column IS NULL</c> for a <see langword="null"/> value.</summary>
/// <param name="Column">The column name (<see cref="ProjectionColumn{TRow}.Name"/>).</param>
/// <param name="Value">The value (an enum, a time, …: converted to the stored type).</param>
public readonly record struct ColumnFilter(string Column, object? Value);

/// <summary>Which side of a <see cref="RangeFilter"/> the value bounds (TN-44).</summary>
public enum RangeBound
{
    /// <summary><c>column &gt;= value</c>.</summary>
    AtLeast,

    /// <summary><c>column &lt;= value</c>.</summary>
    AtMost,

    /// <summary><c>column &gt; value</c> (strict; a finding's <c>expires &gt; today</c>).</summary>
    Above,

    /// <summary><c>column &lt; value</c> (strict; a finding's <c>endOfSupport &lt; today</c>).</summary>
    Below,
}

/// <summary>
/// A range filter on a typed column (TN-44): <c>column &gt;= value</c>, <c>column &lt;= value</c>, or the strict <c>&gt;</c> and
/// <c>&lt;</c> (<see cref="RangeBound.Above"/>, <see cref="RangeBound.Below"/>), in the order PostgreSQL
/// sorts the stored type (<see cref="ColumnValues.Compare"/>). A row whose column is <see langword="null"/> never matches,
/// as in SQL. Two filters on one column (<see cref="RangeBound.AtLeast"/> and <see cref="RangeBound.AtMost"/>) give a closed range.
/// </summary>
/// <param name="Column">The column name (<see cref="ProjectionColumn{TRow}.Name"/>, or the member name); not an array column.</param>
/// <param name="Bound">The side.</param>
/// <param name="Value">The bound (converted to the stored type; not <see langword="null"/>).</param>
public readonly record struct RangeFilter(string Column, RangeBound Bound, object Value);

/// <summary>
/// A set filter (TN-6): <c>column IN (values)</c>, or, for an array column (<see cref="ProjectionColumn{TRow}.IsArray"/>), the
/// array shares a value with the set (<c>column &amp;&amp; values</c>). <see cref="IdColumn"/> names the row id. An empty set
/// matches no row: a scope with nothing to see lists an empty page, never an unfiltered one.
/// </summary>
/// <param name="Column">The column name (<see cref="ProjectionColumn{TRow}.Name"/>, or the member name), or <see cref="IdColumn"/>.</param>
/// <param name="Values">The values (converted to the stored type; no <see langword="null"/>s).</param>
public sealed record SetFilter(string Column, IReadOnlyCollection<object> Values)
{
    /// <summary>The name of the row id in a set filter: <c>id</c>.</summary>
    public const string IdColumn = "id";

    /// <summary>A set filter over typed values.</summary>
    /// <typeparam name="T">The value type (a <see cref="Guid"/>, a <see cref="string"/>, an enum, …).</typeparam>
    /// <param name="column">The column or member name, or <see cref="IdColumn"/>.</param>
    /// <param name="values">The values.</param>
    /// <returns>The filter.</returns>
    public static SetFilter Of<T>(string column, IEnumerable<T> values)
        where T : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        ArgumentNullException.ThrowIfNull(values);
        return new SetFilter(column, [.. values.Select(static v => (object)v)]);
    }
}

/// <summary>
/// A search by part of a text: the rows where one of <paramref name="Columns"/> contains <paramref name="Text"/>, in upper or lower case.
/// Nothing else is taken as equal (<c>é</c> is not <c>e</c>, <c>ß</c> is not <c>ss</c>), and no character has a meaning of its own (<c>%</c>, <c>_</c>, <c>\</c>).
/// A column that is <see langword="null"/> never matches. An empty text searches nothing: every row passes.
/// </summary>
/// <param name="Text">The text, at most <see cref="MaxLength"/> characters.</param>
/// <param name="Columns">The column names (<see cref="ProjectionColumn{TRow}.Name"/>, or the member names) of texts, no arrays; at least one.</param>
public sealed record TextFilter(string Text, IReadOnlyList<string> Columns)
{
    /// <summary>The longest text (100 characters).</summary>
    public const int MaxLength = 100;

    /// <summary>The request's name for the search, which a refused text is reported under; <see langword="null"/>: the first column's member.</summary>
    public string? Member { get; init; }

    /// <summary>
    /// Whether <paramref name="value"/> contains <paramref name="text"/>, as a store must answer it: both in lower case, by Unicode and
    /// not by a language, with the Greek <c>ς</c> as <c>σ</c>, then character by character.
    /// </summary>
    /// <param name="value">The column's value.</param>
    /// <param name="text">The text searched.</param>
    /// <returns>Whether it contains it; <see langword="false"/> for <see langword="null"/>.</returns>
    public static bool Holds(string? value, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return value is not null && Fold(value).Contains(Fold(text), StringComparison.Ordinal);
    }

    // what PostgreSQL's lower() does with an ICU collation: İ becomes two characters there, and a Σ at the end of a word ς
    private static string Fold(string text) => text.Replace("\u0130", "i\u0307", StringComparison.Ordinal).ToLowerInvariant().Replace('\u03c2', '\u03c3');
}

/// <summary>
/// What an <c>IListScope&lt;TQuery&gt;</c> answers for the caller (TN-6): the filters added to every list request, after the
/// request's own. <see cref="All"/> adds none, <see cref="None"/> lets the caller see no row (an empty page), and
/// <see cref="In{T}"/> restricts a column (or the row id) to a set of values, e.g. the children a parent may see.
/// </summary>
public sealed class ListScope
{
    private ListScope(IReadOnlyList<ColumnFilter> filters, IReadOnlyList<SetFilter> sets) => (Filters, Sets) = (filters, sets);

    /// <summary>No restriction: the caller sees every row the request selects.</summary>
    public static ListScope All { get; } = new([], []);

    /// <summary>The caller sees no row: every page is empty (a set filter on the id with an empty set).</summary>
    public static ListScope None { get; } = new([], [new SetFilter(SetFilter.IdColumn, [])]);

    /// <summary>Restricts a column to a set: <c>column IN (values)</c>, or overlap for an array column. An empty set is <see cref="None"/>.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="column">The column or member name (<c>nameof(Row.Children)</c>), or <see cref="SetFilter.IdColumn"/> for the row id.</param>
    /// <param name="values">The values.</param>
    /// <returns>The scope.</returns>
    public static ListScope In<T>(string column, IEnumerable<T> values)
        where T : notnull
        => All.AndIn(column, values);

    /// <summary>Restricts a column to one value: <c>column = value</c> (<c>IS NULL</c> for <see langword="null"/>).</summary>
    /// <param name="column">The column or member name.</param>
    /// <param name="value">The value.</param>
    /// <returns>The scope.</returns>
    public static ListScope Where(string column, object? value) => All.AndWhere(column, value);

    /// <summary>This scope and a set restriction (both must hold).</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="column">The column or member name, or <see cref="SetFilter.IdColumn"/>.</param>
    /// <param name="values">The values.</param>
    /// <returns>The scope.</returns>
    public ListScope AndIn<T>(string column, IEnumerable<T> values)
        where T : notnull
        => new(Filters, [.. Sets, SetFilter.Of(column, values)]);

    /// <summary>This scope and an equality restriction (both must hold).</summary>
    /// <param name="column">The column or member name.</param>
    /// <param name="value">The value.</param>
    /// <returns>The scope.</returns>
    public ListScope AndWhere(string column, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        return new([.. Filters, new ColumnFilter(column, value)], Sets);
    }

    /// <summary>The equality filters.</summary>
    public IReadOnlyList<ColumnFilter> Filters { get; }

    /// <summary>The set filters.</summary>
    public IReadOnlyList<SetFilter> Sets { get; }

    /// <summary>Whether the scope adds no filter (<see cref="All"/>).</summary>
    public bool IsAll => Filters.Count == 0 && Sets.Count == 0;
}

/// <summary>
/// A list query over one projection (QR-4): always one tenant, equality filters on typed columns, one sort (a
/// <see cref="SortAttribute"/> column, or the row id) with the id as tie-break, and either a cursor (<see cref="After"/>,
/// the default way to page) or a bounded offset. Nothing in it becomes SQL text: columns are checked against the
/// projection's column map and values are parameters.
/// </summary>
/// <param name="Tenant">The tenant (<see cref="Guid.Empty"/> for none). Set it from the caller, never from the request.</param>
public sealed record ListQuery(Guid Tenant)
{
    /// <summary>The largest page (200).</summary>
    public const int MaxLimit = 200;

    /// <summary>The deepest offset (1,000); deeper pages need the cursor (offset 3.2 s at depth 900,000, cursor 0.6 ms).</summary>
    public const int MaxOffset = 1000;

    /// <summary>The default page size (50).</summary>
    public const int DefaultLimit = 50;

    /// <summary>The filters (all must hold).</summary>
    public IReadOnlyList<ColumnFilter> Filters { get; init; } = [];

    /// <summary>The set filters (all must hold, with <see cref="Filters"/>); a list scope's (TN-6). An empty set matches no row.</summary>
    public IReadOnlyList<SetFilter> Sets { get; init; } = [];

    /// <summary>The range filters (all must hold, with <see cref="Filters"/> and <see cref="Sets"/>; TN-44).</summary>
    public IReadOnlyList<RangeFilter> Ranges { get; init; } = [];

    /// <summary>The searches by part of a text (all must hold, with the other filters).</summary>
    public IReadOnlyList<TextFilter> Texts { get; init; } = [];

    /// <summary>This query restricted by <paramref name="scope"/>: its filters and sets are added to the query's own.</summary>
    /// <param name="scope">The caller's scope.</param>
    /// <returns>The query.</returns>
    public ListQuery Within(ListScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.IsAll ? this : this with { Filters = [.. Filters, .. scope.Filters], Sets = [.. Sets, .. scope.Sets] };
    }

    /// <summary>The sort column (a <see cref="SortAttribute"/> member's column), or <see langword="null"/> for the row id.</summary>
    public string? Sort { get; init; }

    /// <summary>Whether the sort descends (the id tie-break with it).</summary>
    public bool Descending { get; init; }

    /// <summary>The cursor of the previous page (<see cref="Page{T}.Next"/>); bound to the sort and the filters.</summary>
    public string? After { get; init; }

    /// <summary>Rows to skip (at most <see cref="MaxOffset"/>); ignored with <see cref="After"/>. Repeats a row when one is inserted before the page.</summary>
    public int? Offset { get; init; }

    /// <summary>The page size, 1 … <see cref="MaxLimit"/> (default <see cref="DefaultLimit"/>).</summary>
    public int Limit { get; init; } = DefaultLimit;

    /// <summary>Whether to count every row of the filters (<see cref="Page{T}.Total"/>; 62 ms at 1e6 rows: opt-in).</summary>
    public bool Count { get; init; }

    /// <summary>The most facets one query may ask for (8).</summary>
    public const int MaxFacets = 8;

    /// <summary>The most values a facet answers (500): the most frequent first; <see cref="Facet.Capped"/> tells that more exist.</summary>
    public const int MaxFacetValues = 500;

    /// <summary>
    /// The columns (or member names) to count the rows of the filters by (<see cref="Page{T}.Facets"/>): per value of a
    /// <see cref="ColumnType.Uuid"/>, <see cref="ColumnType.Text"/>, <see cref="ColumnType.Boolean"/> or integer column (an enum is
    /// stored as its number), per element of an array column of those types. The filters, sets and ranges apply (a list scope's
    /// too: a caller counts only the rows they may read); the sort, cursor, offset and limit do not. At most <see cref="MaxFacets"/>.
    /// </summary>
    public IReadOnlyList<string> Facets { get; init; } = [];
}

/// <summary>One value of a facet and how many rows of the filters hold it.</summary>
/// <param name="Value">The stored value (an enum as its number); <see langword="null"/> for the rows whose nullable column is null.</param>
/// <param name="Count">The rows (for an array column: the rows whose array holds the value at least once).</param>
public readonly record struct FacetCount(object? Value, long Count);

/// <summary>The counts of one facet column of a page (<see cref="ListQuery.Facets"/>).</summary>
/// <param name="Column">The column's name (<see cref="ProjectionColumn{TRow}.Name"/>).</param>
/// <param name="Values">
/// The values held by at least one row, the most frequent first, equal counts by value (<see cref="ColumnValues.Compare"/>, null
/// last); at most <see cref="ListQuery.MaxFacetValues"/>.
/// </param>
/// <param name="Capped">Whether more values exist than <paramref name="Values"/> holds.</param>
public sealed record Facet(string Column, IReadOnlyList<FacetCount> Values, bool Capped)
{
    /// <summary>Orders and caps the counts of one column the way every store answers them.</summary>
    /// <param name="column">The column's name.</param>
    /// <param name="type">The column's stored type.</param>
    /// <param name="counts">(value, count) of each value held; any order.</param>
    /// <returns>The facet.</returns>
    public static Facet Of(string column, ColumnType type, IEnumerable<FacetCount> counts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        ArgumentNullException.ThrowIfNull(counts);
        var values = counts.Where(static c => c.Count > 0).ToList();
        values.Sort((a, b) => a.Count != b.Count ? b.Count.CompareTo(a.Count) : ColumnValues.Compare(type, a.Value, b.Value));
        var capped = values.Count > ListQuery.MaxFacetValues;
        if (capped)
            values.RemoveRange(ListQuery.MaxFacetValues, values.Count - ListQuery.MaxFacetValues);
        return new Facet(column, values, capped);
    }
}

/// <summary>A page of a list query.</summary>
/// <typeparam name="T">The row record.</typeparam>
/// <param name="Items">The rows, in the query's order.</param>
/// <param name="Next">The cursor of the next page; <see langword="null"/> on the last page.</param>
/// <param name="ETag">A weak ETag: a hash of the page's (id, version) pairs (equal while the page's rows are unchanged).</param>
/// <param name="Position">The projection's checkpoint when the page was read (the <c>Tarol-Position</c> of the answer).</param>
/// <param name="Total">The number of rows of the filters, when <see cref="ListQuery.Count"/> asked for it.</param>
public sealed record Page<T>(IReadOnlyList<T> Items, string? Next, string ETag, GlobalPosition Position, long? Total = null)
{
    /// <summary>The counts of <see cref="ListQuery.Facets"/>, in the query's order; <see langword="null"/> when none was asked.</summary>
    public IReadOnlyList<Facet>? Facets { get; init; }
}

/// <summary>
/// The opaque keyset cursor (base64url): the sort, a hash of the filters, the last row's sort value and id. A cursor of
/// another sort or other filters does not decode (HTTP 400, never a wrong page). Public so a hand-written query can use it.
/// </summary>
public static class Cursor
{
    private const ulong Seed = 14695981039346656037UL;

    /// <summary>Encodes a cursor.</summary>
    /// <param name="sort">The sort (column and direction, e.g. <c>ends_at</c> or <c>-highest_bid</c>).</param>
    /// <param name="filters">The hash of the filters (<c>Cursor.Hash</c>).</param>
    /// <param name="value">The last row's sort value (<see cref="ColumnValues.Format"/>; empty for an id sort).</param>
    /// <param name="id">The last row's id.</param>
    /// <returns>The cursor.</returns>
    public static string Encode(string sort, ulong filters, string value, Guid id)
    {
        ArgumentNullException.ThrowIfNull(sort);
        ArgumentNullException.ThrowIfNull(value);
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"1|{sort}|{filters:x16}|{id:N}|{value}"));
    }

    /// <summary>Decodes a cursor made for <paramref name="sort"/> and <paramref name="filters"/>.</summary>
    /// <param name="text">The cursor.</param>
    /// <param name="sort">The query's sort.</param>
    /// <param name="filters">The hash of the query's filters.</param>
    /// <param name="value">The sort value.</param>
    /// <param name="id">The id.</param>
    /// <returns>Whether the cursor is valid for this sort and these filters.</returns>
    public static bool TryDecode(string text, string sort, ulong filters, out string value, out Guid id)
    {
        ArgumentNullException.ThrowIfNull(sort);
        (value, id) = ("", Guid.Empty);
        if (string.IsNullOrEmpty(text) || text.Length > 2048)
            return false;
        byte[] bytes;
        try
        {
            bytes = Base64Url.DecodeFromChars(text);
        }
        catch (FormatException)
        {
            return false;
        }
        string decoded;
        try
        {
            decoded = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        var parts = decoded.Split('|', 5);
        if (parts.Length != 5 || parts[0] != "1" || parts[1] != sort
            || parts[2] != filters.ToString("x16", CultureInfo.InvariantCulture)
            || !Guid.TryParseExact(parts[3], "N", out id))
            return false;
        value = parts[4];
        return true;
    }

    /// <summary>A stable hash (FNV-1a 64) of filters: column names and stored values, in column order.</summary>
    /// <param name="filters">(column, type, stored value) of each filter.</param>
    /// <returns>The hash.</returns>
    public static ulong Hash(IEnumerable<(string Column, ColumnType Type, object? Value)> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);
        var h = Seed;
        foreach (var (column, type, value) in filters.OrderBy(static f => f.Column, StringComparer.Ordinal))
        {
            h = Fnv(Encoding.UTF8.GetBytes(column), h);
            h = Fnv(value is null ? "\u0001"u8 : Encoding.UTF8.GetBytes("=" + ColumnValues.Format(type, value)), h);
            h = Fnv("|"u8, h);
        }
        return h;
    }

    /// <summary>
    /// A stable hash of filters and set filters. Without sets it equals the hash of the filters alone,
    /// so the cursors of a query without sets stay valid; each set is hashed by its column and its values in stored order.
    /// </summary>
    /// <param name="filters">(column, type, stored value) of each filter.</param>
    /// <param name="sets">(column, type, distinct stored values in order) of each set filter.</param>
    /// <returns>The hash.</returns>
    public static ulong Hash(IEnumerable<(string Column, ColumnType Type, object? Value)> filters,
        IEnumerable<(string Column, ColumnType Type, IReadOnlyList<object> Values)> sets)
    {
        ArgumentNullException.ThrowIfNull(sets);
        var h = Hash(filters);
        var parts = new List<string>();
        foreach (var (column, type, values) in sets)
        {
            var part = new StringBuilder(column).Append(" in");
            foreach (var value in values)
            {
                var text = ColumnValues.Format(type, value);
                part.Append(CultureInfo.InvariantCulture, $" {text.Length}:").Append(text);
            }
            parts.Add(part.ToString());
        }
        parts.Sort(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            h = Fnv("&"u8, h);
            h = Fnv(Encoding.UTF8.GetBytes(part), h);
        }
        return h;
    }

    /// <summary>The weak ETag of a page: a hash of its (id, version) pairs, in order.</summary>
    /// <param name="rows">The page's ids and versions.</param>
    /// <returns><c>W/"&lt;16 hex digits&gt;"</c>.</returns>
    public static string ETag(IEnumerable<(Guid Id, long Version)> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var h = Seed;
        Span<byte> b = stackalloc byte[24];
        foreach (var (id, version) in rows)
        {
            id.TryWriteBytes(b);
            BitConverter.TryWriteBytes(b[16..], version);
            h = Fnv(b, h);
        }
        return $"W/\"{h:x16}\"";
    }

    /// <summary>
    /// The weak ETag of a page: a hash of its (id, version) pairs, in order, its <c>next</c> cursor and its total. A row appended
    /// behind a full last page leaves the rows alone but turns <c>next</c> from <see langword="null"/> into a cursor, so the tag
    /// must cover it (BC-6); the total likewise.
    /// </summary>
    /// <param name="rows">The page's ids and versions.</param>
    /// <param name="next">The page's next cursor; <see langword="null"/> on the last page.</param>
    /// <param name="total">The count, if asked.</param>
    /// <returns><c>W/"&lt;16 hex digits&gt;"</c>.</returns>
    public static string ETag(IEnumerable<(Guid Id, long Version)> rows, string? next, long? total)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var h = Seed;
        Span<byte> b = stackalloc byte[24];
        foreach (var (id, version) in rows)
        {
            id.TryWriteBytes(b);
            BitConverter.TryWriteBytes(b[16..], version);
            h = Fnv(b, h);
        }
        h = Fnv(next is null ? "\u0001"u8 : Encoding.UTF8.GetBytes("n" + next), h);
        h = Fnv(total is { } t ? Encoding.UTF8.GetBytes("t" + t.ToString(CultureInfo.InvariantCulture)) : "\u0002"u8, h);
        return $"W/\"{h:x16}\"";
    }

    /// <summary>
    /// The weak ETag of a page with facet counts: <see cref="ETag(IEnumerable{ValueTuple{Guid, long}}, string?, long?)"/>'s,
    /// with every facet's values and counts folded in (a row of another page can change a count). Without facets it is that tag.
    /// </summary>
    /// <param name="rows">The page's ids and versions.</param>
    /// <param name="next">The page's next cursor; <see langword="null"/> on the last page.</param>
    /// <param name="total">The count, if asked.</param>
    /// <param name="facets">The facets with their column types; <see langword="null"/> or empty for none.</param>
    /// <returns><c>W/"&lt;16 hex digits&gt;"</c>.</returns>
    public static string ETag(IEnumerable<(Guid Id, long Version)> rows, string? next, long? total, IReadOnlyList<(Facet Facet, ColumnType Type)>? facets)
    {
        var tag = ETag(rows, next, total);
        if (facets is not { Count: > 0 })
            return tag;
        var h = Fnv(Encoding.UTF8.GetBytes(tag), Seed);
        foreach (var (facet, type) in facets)
        {
            h = Fold(h, facet.Column + (facet.Capped ? "+" : ""));
            foreach (var value in facet.Values)
            {
                h = Fnv(value.Value is null ? "\u0001"u8 : Encoding.UTF8.GetBytes("=" + ColumnValues.Format(type, value.Value)), h);
                h = Fnv(Encoding.UTF8.GetBytes(":" + value.Count.ToString(CultureInfo.InvariantCulture)), h);
            }
        }
        return $"W/\"{h:x16}\"";
    }

    internal static ulong Fold(ulong h, string part) => Fnv(Encoding.UTF8.GetBytes(part), Fnv("~"u8, h));

    /// <summary>
    /// The version a page's ETag hashes for a row with copies or rollups (§21, §23): those columns change without a new version
    /// of the row's stream (a rename re-copied, a component counted), so their values are mixed into it.
    /// </summary>
    internal static long Stamp<TRow>(long version, TRow row, IReadOnlyList<ProjectionColumn<TRow>> derived)
        where TRow : class, IProjection<TRow>
    {
        var h = Seed;
        foreach (var column in derived)
        {
            var value = column.Value(row);
            if (value is System.Collections.IEnumerable items and not string)
                foreach (var item in items)
                    h = Fnv(Encoding.UTF8.GetBytes(ColumnValues.Format(column.Type, item) + "\u001f"), h);
            else
                h = Fnv(value is null ? "\u0001"u8 : Encoding.UTF8.GetBytes(ColumnValues.Format(column.Type, value)), h);
            h = Fnv("\u001e"u8, h);
        }
        return version ^ (long)h;
    }

    private static ulong Fnv(ReadOnlySpan<byte> data, ulong h)
    {
        foreach (var b in data)
        {
            h ^= b;
            h *= 1099511628211UL;
        }
        return h;
    }
}

/// <summary>
/// A <see cref="ListQuery"/> checked against <typeparamref name="TRow"/>'s columns: the resolved filters, sort and cursor.
/// For read store implementations (the in-memory store and <c>Tarol.Queries.Npgsql</c> share it, so both answer alike).
/// </summary>
/// <typeparam name="TRow">The row record.</typeparam>
public sealed class ListQueryPlan<TRow>
    where TRow : class, IProjection<TRow>
{
    // the copied and rolled-up columns: they change without a new version of the row's stream, so the ETag hashes their values
    private static readonly ProjectionColumn<TRow>[] Derived = [.. TRow.Copies.Select(static c => c.Column), .. TRow.Rollups.Select(static r => r.Column)];

    private ListQueryPlan(ListQuery query, IReadOnlyList<(ProjectionColumn<TRow> Column, object? Value)> filters, IReadOnlyList<SetFilterPlan<TRow>> sets,
        IReadOnlyList<(ProjectionColumn<TRow> Column, RangeBound Bound, object Value)> ranges, IReadOnlyList<(IReadOnlyList<ProjectionColumn<TRow>> Columns, string Text)> texts, ProjectionColumn<TRow>? sort, string sortKey, ulong filterHash, int limit,
        IReadOnlyList<ProjectionColumn<TRow>> facets)
    {
        Query = query;
        Facets = facets;
        Filters = filters;
        Sets = sets;
        Ranges = ranges;
        Texts = texts;
        Sort = sort;
        SortKey = sortKey;
        FilterHash = filterHash;
        Limit = limit;
    }

    /// <summary>The query.</summary>
    public ListQuery Query { get; }

    /// <summary>The filters with their columns and stored values.</summary>
    public IReadOnlyList<(ProjectionColumn<TRow> Column, object? Value)> Filters { get; }

    /// <summary>The set filters with their columns and distinct stored values (TN-6).</summary>
    public IReadOnlyList<SetFilterPlan<TRow>> Sets { get; }

    /// <summary>The checked range filters: (column, bound, stored value).</summary>
    public IReadOnlyList<(ProjectionColumn<TRow> Column, RangeBound Bound, object Value)> Ranges { get; }

    /// <summary>The checked searches by part of a text: (columns, distinct and by name; text). An empty text is left out.</summary>
    public IReadOnlyList<(IReadOnlyList<ProjectionColumn<TRow>> Columns, string Text)> Texts { get; }

    /// <summary>The facet columns (<see cref="ListQuery.Facets"/>), distinct, in the query's order; empty for none.</summary>
    public IReadOnlyList<ProjectionColumn<TRow>> Facets { get; }

    /// <summary>
    /// Counts <paramref name="matching"/> by every facet column (the in-memory evaluation; a store that counts in its database
    /// orders and caps its counts with <see cref="Facet.Of"/>).
    /// </summary>
    /// <param name="matching">Every row that passes the plan's filters (<see cref="Matches"/>).</param>
    /// <returns>The facets in <see cref="Facets"/>' order; empty when none was asked.</returns>
    public IReadOnlyList<Facet> CountFacets(IReadOnlyCollection<Versioned<TRow>> matching)
    {
        ArgumentNullException.ThrowIfNull(matching);
        if (Facets.Count == 0)
            return [];
        var facets = new Facet[Facets.Count];
        for (var i = 0; i < facets.Length; i++)
        {
            var column = Facets[i];
            var counts = new Dictionary<object, long>();
            long nulls = 0;
            var seen = new HashSet<object>();
            foreach (var row in matching)
            {
                var value = column.Value(row.Row);
                if (!column.IsArray)
                {
                    if (value is null)
                        nulls++;
                    else
                        counts[value] = counts.GetValueOrDefault(value) + 1;
                    continue;
                }
                if (value is not System.Collections.IEnumerable items)
                    continue;
                seen.Clear();
                foreach (var item in items)
                    if (item is not null && seen.Add(item))                   // a row counts once per value, however often it holds it
                        counts[item] = counts.GetValueOrDefault(item) + 1;
            }
            var all = counts.Select(static c => new FacetCount(c.Key, c.Value));
            facets[i] = Facet.Of(column.Name, column.Type, nulls > 0 ? all.Append(new FacetCount(null, nulls)) : all);
        }
        return facets;
    }

    /// <summary>Whether a column can be a facet: an id, a text, a boolean or an integer (an enum), or an array of those.</summary>
    /// <param name="column">The column.</param>
    /// <returns>Whether its rows can be counted per value.</returns>
    public static bool IsFacet(ProjectionColumn<TRow> column)
    {
        ArgumentNullException.ThrowIfNull(column);
        return column.Type is ColumnType.Uuid or ColumnType.Text or ColumnType.Boolean or ColumnType.Int2 or ColumnType.Int4 or ColumnType.BigInt;
    }

    /// <summary>Whether <paramref name="row"/> passes every filter, set, range and search of the plan (the in-memory evaluation).</summary>
    /// <param name="row">The row.</param>
    /// <returns>Whether it matches.</returns>
    public bool Matches(Versioned<TRow> row)
    {
        foreach (var (column, value) in Filters)
            if (column.CompareTo(row.Row, value) != 0)
                return false;
        foreach (var set in Sets)
            if (!set.Matches(row))
                return false;
        foreach (var (column, bound, value) in Ranges)
        {
            if (column.CompareTo(row.Row, null) == 0)
                return false; // null never matches a range, as in SQL
            var order = column.CompareTo(row.Row, value);
            if (!RangeBounds.Holds(bound, order))
                return false;
        }
        foreach (var (columns, text) in Texts)
            if (!columns.Any(c => TextFilter.Holds(c.Value(row.Row) as string, text)))
                return false;
        return true;
    }

    /// <summary>The sort column, or <see langword="null"/> for the id.</summary>
    public ProjectionColumn<TRow>? Sort { get; }

    /// <summary>The sort as the cursor names it (<c>ends_at</c>, <c>-highest_bid</c>, <c>id</c>).</summary>
    public string SortKey { get; }

    /// <summary>The hash of the filters the cursor is bound to.</summary>
    public ulong FilterHash { get; }

    /// <summary>The page size.</summary>
    public int Limit { get; }

    /// <summary>Whether the query continues after a cursor.</summary>
    public bool HasCursor { get; private set; }

    /// <summary>The cursor's sort value (stored type; <see langword="null"/> for an id sort or a null value).</summary>
    public object? CursorValue { get; private set; }

    /// <summary>The cursor's id.</summary>
    public Guid CursorId { get; private set; }

    /// <summary>The offset to skip (0 with a cursor).</summary>
    public int Offset { get; private set; }

    /// <summary>Checks a query.</summary>
    /// <param name="query">The query.</param>
    /// <returns>
    /// The plan, or <see cref="Invalid"/> for values a caller sent: <c>limit</c>, <c>offset</c>, <c>after</c>, or the member of a
    /// filter, set, range or search whose text contains U+0000 (code <c>Format</c>), which no stored text has, or that of a search
    /// longer than <see cref="TextFilter.MaxLength"/> (code <c>Length</c>).
    /// </returns>
    /// <exception cref="ArgumentException">
    /// A filter, a set filter or the sort names no column, the sort column is not a <see cref="SortAttribute"/>, an equality
    /// filter names an array column, a search names no column or one that is no text, or a set holds a <see langword="null"/> or a value that does not fit its column.
    /// </exception>
    public static Result<ListQueryPlan<TRow>> Create(ListQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < 1 or > ListQuery.MaxLimit)
            return Invalid.Field("limit", "Query.Limit", $"The limit must be between 1 and {ListQuery.MaxLimit}.");
        if (query.Offset is < 0 or > ListQuery.MaxOffset)
            return Invalid.Field("offset", "Query.Offset", $"The offset must be between 0 and {ListQuery.MaxOffset}; page deeper with the cursor ('after').");
        var columns = TRow.Columns;
        var filters = new List<(ProjectionColumn<TRow>, object?)>(query.Filters.Count);
        foreach (var filter in query.Filters)
        {
            var column = Column(columns, filter.Column)
                ?? throw new ArgumentException($"The projection '{TRow.Name}' has no column '{filter.Column}'.", nameof(query));
            if (column.IsArray)
                throw new ArgumentException($"The column '{column.Name}' of '{TRow.Name}' is an array: filter it with a set (SetFilter), not for equality.", nameof(query));
            var value = ColumnValues.Normalize(column.Type, filter.Value);
            if (ColumnValues.HasNul(value))
                return Nul(column);
            filters.Add((column, value));
        }
        var sets = new List<SetFilterPlan<TRow>>(query.Sets.Count);
        foreach (var set in query.Sets)
        {
            ArgumentNullException.ThrowIfNull(set);
            ProjectionColumn<TRow>? column = null;
            if (set.Column != SetFilter.IdColumn)
                column = Column(columns, set.Column)
                    ?? throw new ArgumentException($"The projection '{TRow.Name}' has no column '{set.Column}'.", nameof(query));
            var type = column?.Type ?? ColumnType.Uuid;
            var values = new List<object>(set.Values.Count);
            foreach (var value in set.Values)
                values.Add(ColumnValues.Normalize(type, value
                    ?? throw new ArgumentException($"The set filter on '{set.Column}' holds a null; filter nulls with a ColumnFilter.", nameof(query)))!);
            if (column is not null && values.Exists(ColumnValues.HasNul))
                return Nul(column);
            values.Sort((a, b) => ColumnValues.Compare(type, a, b));
            var distinct = new List<object>(values.Count);
            foreach (var value in values)
                if (distinct.Count == 0 || ColumnValues.Compare(type, distinct[^1], value) != 0)
                    distinct.Add(value);
            sets.Add(new SetFilterPlan<TRow>(column, type, distinct));
        }
        var ranges = new List<(ProjectionColumn<TRow>, RangeBound, object)>(query.Ranges.Count);
        foreach (var range in query.Ranges)
        {
            var column = Column(columns, range.Column)
                ?? throw new ArgumentException($"The projection '{TRow.Name}' has no column '{range.Column}'.", nameof(query));
            if (column.IsArray)
                throw new ArgumentException($"The column '{column.Name}' of '{TRow.Name}' is an array: it takes set filters, not ranges.", nameof(query));
            if (range.Bound is not (RangeBound.AtLeast or RangeBound.AtMost or RangeBound.Above or RangeBound.Below))
                throw new ArgumentOutOfRangeException(nameof(query), range.Bound, "A range is bounded AtLeast, AtMost, Above or Below.");
            var value = ColumnValues.Normalize(column.Type, range.Value
                ?? throw new ArgumentException($"The range filter on '{range.Column}' has no value.", nameof(query)))!;
            if (ColumnValues.HasNul(value))
                return Nul(column);
            ranges.Add((column, range.Bound, value));
        }
        var texts = new List<(IReadOnlyList<ProjectionColumn<TRow>> Columns, string Text)>(query.Texts.Count);
        foreach (var search in query.Texts)
        {
            ArgumentNullException.ThrowIfNull(search);
            var searched = new List<ProjectionColumn<TRow>>(search.Columns.Count);
            foreach (var name in search.Columns)
            {
                var column = Column(columns, name)
                    ?? throw new ArgumentException($"The projection '{TRow.Name}' has no column '{name}' to search.", nameof(query));
                if (column.IsArray || column.Type != ColumnType.Text)
                    throw new ArgumentException($"The column '{column.Name}' of '{TRow.Name}' is no text: a search reads texts, no arrays.", nameof(query));
                if (!searched.Contains(column))
                    searched.Add(column);
            }
            if (searched.Count == 0)
                throw new ArgumentException("A search names at least one column.", nameof(query));
            var member = search.Member ?? searched[0].Member;
            if (search.Text.Length > TextFilter.MaxLength)
                return Invalid.Field(member, "Length", $"at most {TextFilter.MaxLength} characters");
            if (ColumnValues.HasNul(search.Text))
                return Invalid.Field(member, "Format", "the character U+0000 is not allowed");
            searched.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            if (search.Text.Length > 0)
                texts.Add((searched, search.Text));
        }
        if (query.Facets.Count > ListQuery.MaxFacets)
            return Invalid.Field("facets", "Query.Facets", $"At most {ListQuery.MaxFacets} facets.");
        var facets = new List<ProjectionColumn<TRow>>(query.Facets.Count);
        foreach (var name in query.Facets)
        {
            var column = Column(columns, name ?? "")
                ?? throw new ArgumentException($"The projection '{TRow.Name}' has no column '{name}' to count by.", nameof(query));
            if (!IsFacet(column))
                throw new ArgumentException($"The column '{column.Name}' of '{TRow.Name}' is a {column.Type}: a facet counts ids, texts, booleans and integers (enums).", nameof(query));
            if (!facets.Contains(column))
                facets.Add(column);
        }
        ProjectionColumn<TRow>? sort = null;
        if (query.Sort is { } sortName && sortName != "id")
        {
            sort = Column(columns, sortName) ?? throw new ArgumentException($"The projection '{TRow.Name}' has no column '{sortName}'.", nameof(query));
            if (!sort.Sortable)
                throw new ArgumentException($"The column '{sortName}' of '{TRow.Name}' is not a [Sort] member.", nameof(query));
        }
        var sortKey = (query.Descending ? "-" : "") + (sort?.Name ?? "id");
        var hash = sets.Count == 0
            ? Cursor.Hash(filters.Select(static f => (f.Item1.Name, f.Item1.Type, f.Item2)))
            : Cursor.Hash(filters.Select(static f => (f.Item1.Name, f.Item1.Type, f.Item2)), sets.Select(static s => (s.Name, s.Type, s.Values)));
        foreach (var part in ranges.Select(static r => r.Item1.Name + RangeBounds.Operator(r.Item2) + ColumnValues.Format(r.Item1.Type, r.Item3))
                     .Order(StringComparer.Ordinal))
            hash = Cursor.Fold(hash, part); // no range: the hash (and every cursor) is the one of before TN-44
        foreach (var part in texts.Select(static t => string.Join(',', t.Columns.Select(static c => c.Name)) + " has " + t.Text).Order(StringComparer.Ordinal))
            hash = Cursor.Fold(hash, part);
        var plan = new ListQueryPlan<TRow>(query, filters, sets, ranges, texts, sort, sortKey, hash, query.Limit, facets);
        if (query.After is { } after)
        {
            if (!Cursor.TryDecode(after, sortKey, hash, out var text, out var id))
                return Invalid.Field("after", "Query.Cursor", "The cursor is not valid for this sort and these filters; start again without 'after'.");
            object? value = null;
            if (sort is not null && text.Length > 0 && !ColumnValues.TryParse(sort.Type, text, out value))
                return Invalid.Field("after", "Query.Cursor", "The cursor is not valid for this sort and these filters; start again without 'after'.");
            plan.HasCursor = true;
            plan.CursorValue = value;
            plan.CursorId = id;
        }
        else
        {
            plan.Offset = query.Offset ?? 0;
        }
        return plan;
    }

    /// <summary>Builds the page from the rows fetched in order (at most <see cref="Limit"/> + 1: one more tells there is a next page).</summary>
    /// <param name="fetched">The rows.</param>
    /// <param name="position">The projection's checkpoint.</param>
    /// <param name="total">The count, if asked.</param>
    /// <returns>The page.</returns>
    public Page<TRow> ToPage(IReadOnlyList<Versioned<TRow>> fetched, GlobalPosition position, long? total) => ToPage(fetched, position, total, null);

    /// <summary>Builds the page with its facet counts (<see cref="CountFacets"/>, or a database's counts ordered by <see cref="Facet.Of"/>).</summary>
    /// <param name="fetched">The rows (at most <see cref="Limit"/> + 1).</param>
    /// <param name="position">The projection's checkpoint.</param>
    /// <param name="total">The count, if asked.</param>
    /// <param name="facets">The facets in <see cref="Facets"/>' order; <see langword="null"/> when none was asked.</param>
    /// <returns>The page; its ETag covers the counts.</returns>
    /// <exception cref="ArgumentException"><paramref name="facets"/> are not the plan's facets.</exception>
    public Page<TRow> ToPage(IReadOnlyList<Versioned<TRow>> fetched, GlobalPosition position, long? total, IReadOnlyList<Facet>? facets)
    {
        if (Facets.Count > 0 && (facets is null || facets.Count != Facets.Count || facets.Where((f, i) => f.Column != Facets[i].Name).Any()))
            throw new ArgumentException("The facets are not the plan's (one per facet column, in its order).", nameof(facets));
        ArgumentNullException.ThrowIfNull(fetched);
        var more = fetched.Count > Limit;
        var count = more ? Limit : fetched.Count;
        var items = new TRow[count];
        var pairs = new (Guid, long)[count];
        for (var i = 0; i < count; i++)
        {
            items[i] = fetched[i].Row;
            pairs[i] = (fetched[i].Key.Id, Derived.Length == 0 ? fetched[i].Version : Cursor.Stamp(fetched[i].Version, fetched[i].Row, Derived));
        }
        string? next = null;
        if (more && count > 0)
        {
            var last = fetched[count - 1];
            next = Cursor.Encode(SortKey, FilterHash, Sort is null ? "" : ColumnValues.Format(Sort.Type, Sort.Value(last.Row)), last.Key.Id);
        }
        if (Facets.Count == 0)
            return new Page<TRow>(items, next, Cursor.ETag(pairs, next, total), position, total);
        var typed = new (Facet, ColumnType)[Facets.Count];
        for (var i = 0; i < typed.Length; i++)
            typed[i] = (facets![i], Facets[i].Type);
        return new Page<TRow>(items, next, Cursor.ETag(pairs, next, total, typed), position, total) { Facets = facets };
    }

    // no stored text has the character and PostgreSQL refuses the parameter (22021), so a caller who sends it is told
    private static Invalid Nul(ProjectionColumn<TRow> column) => Invalid.Field(column.Member, "Format", "the character U+0000 is not allowed");

    private static ProjectionColumn<TRow>? Column(IReadOnlyList<ProjectionColumn<TRow>> columns, string name)
    {
        foreach (var column in columns)
            if (column.Name == name)
                return column;
        foreach (var column in columns)
            if (column.Member == name)
                return column;
        return null;
    }
}

/// <summary>A checked set filter of a <see cref="ListQueryPlan{TRow}"/>.</summary>
/// <typeparam name="TRow">The row record.</typeparam>
public sealed class SetFilterPlan<TRow>
    where TRow : class, IProjection<TRow>
{
    private HashSet<object>? _lookup;

    internal SetFilterPlan(ProjectionColumn<TRow>? column, ColumnType type, IReadOnlyList<object> values) => (Column, Type, Values) = (column, type, values);

    /// <summary>The column, or <see langword="null"/> for the row id.</summary>
    public ProjectionColumn<TRow>? Column { get; }

    /// <summary>The column name as SQL names it (<c>id</c> for the row id).</summary>
    public string Name => Column?.Name ?? SetFilter.IdColumn;

    /// <summary>The stored type of the values.</summary>
    public ColumnType Type { get; }

    /// <summary>The distinct stored values, in <see cref="ColumnValues.Compare"/> order; empty: no row matches.</summary>
    public IReadOnlyList<object> Values { get; }

    /// <summary>Whether a row passes the filter.</summary>
    /// <param name="row">The row with its key.</param>
    /// <returns>Whether it matches.</returns>
    public bool Matches(Versioned<TRow> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var lookup = _lookup ??= [.. Values];
        return Column is null ? lookup.Contains(row.Key.Id) : Column.Matches(row.Row, lookup);
    }
}

/// <summary>The comparison of a <see cref="RangeBound"/>: its SQL operator and its in-memory test, one place for both stores.</summary>
public static class RangeBounds
{
    /// <summary>The SQL operator: <c>&gt;=</c>, <c>&lt;=</c>, <c>&gt;</c> or <c>&lt;</c>.</summary>
    /// <param name="bound">The bound.</param>
    /// <returns>The operator.</returns>
    public static string Operator(RangeBound bound) => bound switch
    {
        RangeBound.AtLeast => ">=",
        RangeBound.AtMost => "<=",
        RangeBound.Above => ">",
        RangeBound.Below => "<",
        _ => throw new ArgumentOutOfRangeException(nameof(bound), bound, "Not a range bound."),
    };

    /// <summary>Whether a column value whose order against the bound value is <paramref name="order"/> (as <c>CompareTo</c>) passes.</summary>
    /// <param name="bound">The bound.</param>
    /// <param name="order">The column value compared with the bound value: negative, zero or positive.</param>
    /// <returns>Whether it passes.</returns>
    public static bool Holds(RangeBound bound, int order) => bound switch
    {
        RangeBound.AtLeast => order >= 0,
        RangeBound.AtMost => order <= 0,
        RangeBound.Above => order > 0,
        RangeBound.Below => order < 0,
        _ => throw new ArgumentOutOfRangeException(nameof(bound), bound, "Not a range bound."),
    };
}
