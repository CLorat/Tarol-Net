using System.Globalization;
using System.Text;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Results;

namespace Tarol.Queries;

/// <summary>How bad a <see cref="Finding"/> is; the order is the findings list's (errors first).</summary>
public enum FindingSeverity
{
    /// <summary>Wrong: should be fixed now.</summary>
    Error,

    /// <summary>Should be looked at.</summary>
    Warning,

    /// <summary>Worth knowing.</summary>
    Info,
}

/// <summary>
/// One finding: a state the domain allows but that should not stay that way (a component of a retired system, a certificate
/// expiring in 30 days). It is the row of the findings list (<c>MapTarolFindings</c>).
/// </summary>
/// <param name="Code">The finding's code (kebab-case, stable: clients key their messages by it).</param>
/// <param name="Severity">The severity.</param>
/// <param name="Aggregate">The aggregate the finding is about (its type name, <c>Component</c>).</param>
/// <param name="Id">The item it is about (the aggregate's stream id).</param>
/// <param name="Values">The values its message needs, by placeholder name (text: dates <c>yyyy-MM-dd</c>, numbers invariant, enums by name).</param>
public sealed record Finding(string Code, FindingSeverity Severity, string Aggregate, Guid Id, IReadOnlyDictionary<string, string> Values);

/// <summary>The time a findings query is evaluated at: <c>today</c> (in <see cref="FindingRegistry.TimeZone"/>) and <c>now</c>.</summary>
/// <param name="Today">The day.</param>
/// <param name="Now">The instant.</param>
public readonly record struct FindingClock(DateOnly Today, DateTimeOffset Now)
{
    /// <summary>The clock of <paramref name="now"/> in <paramref name="zone"/>.</summary>
    /// <param name="now">The instant.</param>
    /// <param name="zone">The zone whose day is <see cref="Today"/>.</param>
    /// <returns>The clock.</returns>
    public static FindingClock At(DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return new(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime), now);
    }
}

/// <summary>
/// One finding over the rows of a projection (generated, e.g. by Tarol-Language): which rows have it (filters and ranges of a
/// <see cref="ListQuery"/>, so both read stores answer alike and the Npgsql store answers in SQL with <c>today</c> as a
/// parameter), its severity per row and its message values per row. See <see cref="FindingRule{TRow, TAggregate}"/>.
/// </summary>
public abstract class FindingRule
{
    private protected FindingRule(string code, string aggregate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (!IsCode(code))
            throw new ArgumentException($"'{code}' is not a finding code: lowercase words joined by '-' (component-of-retired-system).", nameof(code));
        Code = code;
        Aggregate = aggregate;
    }

    /// <summary>The finding's code.</summary>
    public string Code { get; }

    /// <summary>The aggregate the finding is about (its type name).</summary>
    public string Aggregate { get; }

    /// <summary>The projection the rule reads (<see cref="ProjectionAttribute.Name"/>).</summary>
    public abstract string Projection { get; }

    /// <summary>
    /// The projections whose writes can change which rows have the finding: <see cref="Projection"/>, and those its row rolls up
    /// over (<see cref="CountAttribute{TFrom}"/>, <see cref="CollectAttribute{TFrom}"/>: their writes recompute its rollups).
    /// A copy (<see cref="FromAttribute{TFrom}"/>) is refreshed by <see cref="Projection"/>'s own host. The UI push of findings
    /// watches them (<c>UiEventsBuilder.FindingsChanged</c>).
    /// </summary>
    public abstract IReadOnlyList<string> Reads { get; }

    internal abstract ValueTask<ListScope?> Scope(IFindingAccess access, CancellationToken cancellationToken);

    internal abstract ValueTask<Result<(List<Finding> Items, GlobalPosition Position, ProjectionState State, bool Capped)>> Find(IReadModels models, ListQuery start,
        FindingClock clock, int max, CancellationToken cancellationToken);

    internal abstract ValueTask<bool> WaitFor(IProjectionPositions positions, GlobalPosition position, TimeSpan timeout, CancellationToken cancellationToken);

    private static bool IsCode(string code)
    {
        if (code[0] == '-' || code[^1] == '-' || code.Contains("--", StringComparison.Ordinal))
            return false;
        foreach (var c in code)
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
                return false;
        return true;
    }
}

/// <summary>
/// A finding over the rows of <typeparamref name="TRow"/>, about <typeparamref name="TAggregate"/>. Generated, no reflection:
/// <code>
/// new FindingRule&lt;CertificateFindingsRow, Certificate&gt;("certificate-expiring",
///     static (c, q) =&gt; q with { Filters = [new("certificate_expiring", true)],
///                                Ranges = [new("expires", RangeBound.AtMost, c.Today.AddDays(30)), new("expires", RangeBound.AtLeast, c.Today)] },
///     static r =&gt; r.Id,
///     static r =&gt; r.Renewal == Renewal.Manual ? FindingSeverity.Warning : FindingSeverity.Info,
///     static r =&gt; new Dictionary&lt;string, string&gt; { ["expires"] = FindingValues.Of(r.Expires) });
/// </code>
/// The condition's part that does not depend on the clock is a <see cref="bool"/> column the row computes; the part that does is
/// ranges relative to <see cref="FindingClock.Today"/> or <see cref="FindingClock.Now"/>, evaluated when the list is read, so a
/// time-dependent finding is right every day without a job.
/// </summary>
/// <typeparam name="TRow">The projection row.</typeparam>
/// <typeparam name="TAggregate">The aggregate the finding is about: the caller needs <c>Read&lt;TAggregate&gt;</c> to see it.</typeparam>
public sealed class FindingRule<TRow, TAggregate> : FindingRule
    where TRow : class, IProjection<TRow>
    where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
{
    private readonly Func<FindingClock, ListQuery, ListQuery> _select;
    private readonly Func<TRow, FindingSeverity> _severity;
    private readonly Func<TRow, IReadOnlyDictionary<string, string>> _values;
    private readonly Func<TRow, Guid> _id;

    /// <summary>Creates the rule (generated code).</summary>
    /// <param name="code">The finding's code (kebab-case).</param>
    /// <param name="select">The finding's filters, sets, ranges and searches on an empty query of the tenant; they are added to the caller's scope and the id.</param>
    /// <param name="id">The id of the item a row is about (<c>static r =&gt; r.Id</c>: the stream of a row per stream).</param>
    /// <param name="severity">The severity of a row that has the finding.</param>
    /// <param name="values">The message values of a row that has the finding.</param>
    public FindingRule(string code, Func<FindingClock, ListQuery, ListQuery> select, Func<TRow, Guid> id, Func<TRow, FindingSeverity> severity,
        Func<TRow, IReadOnlyDictionary<string, string>> values)
        : base(code, typeof(TAggregate).Name)
    {
        ArgumentNullException.ThrowIfNull(select);
        ArgumentNullException.ThrowIfNull(severity);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(id);
        _select = select;
        _severity = severity;
        _values = values;
        _id = id;
    }

    /// <inheritdoc />
    public override string Projection => TRow.Name;

    /// <inheritdoc />
    public override IReadOnlyList<string> Reads { get; } = [TRow.Name, .. ProjectionRollups<TRow>.Sources.Select(static s => s.Name).Where(static n => n != TRow.Name).Distinct()];

    internal override ValueTask<ListScope?> Scope(IFindingAccess access, CancellationToken cancellationToken) => access.Scope<TAggregate>(cancellationToken);

    internal override async ValueTask<Result<(List<Finding> Items, GlobalPosition Position, ProjectionState State, bool Capped)>> Find(IReadModels models,
        ListQuery start, FindingClock clock, int max, CancellationToken cancellationToken)
    {
        var store = models.Store<TRow>();
        var checkpoint = await store.Checkpoint(cancellationToken).ConfigureAwait(false);
        // the rule's own filters are added to the start's (tenant, the caller's scope, the id), never in their place: a rule's
        // `q with { Filters = … }` would otherwise drop the scope and show rows the caller may not read
        var own = _select(clock, new ListQuery(start.Tenant));
        var query = start with
        {
            Filters = [.. start.Filters, .. own.Filters],
            Sets = [.. start.Sets, .. own.Sets],
            Ranges = [.. start.Ranges, .. own.Ranges],
            Texts = [.. start.Texts, .. own.Texts],
            Limit = ListQuery.MaxLimit,
        };
        var items = new List<Finding>();
        var position = checkpoint.Position;
        while (true)
        {
            var result = await store.Search(query, cancellationToken).ConfigureAwait(false);
            if (!result.TryGetValue(out Page<TRow>? page))
                return result.TryGetValue(out Violation? violation) ? violation : Error.Internal("Findings.Failed");
            if (page.Position > position)
                position = page.Position;
            foreach (var row in page.Items)
            {
                if (items.Count == max)
                    return (items, position, checkpoint.State, true);
                items.Add(new Finding(Code, _severity(row), Aggregate, _id(row), _values(row)));
            }
            if (page.Next is null)
                return (items, position, checkpoint.State, false);
            query = query with { After = page.Next };
        }
    }

    internal override ValueTask<bool> WaitFor(IProjectionPositions positions, GlobalPosition position, TimeSpan timeout, CancellationToken cancellationToken)
        => positions.WaitFor<TRow>(position, timeout, cancellationToken);

}

/// <summary>Formats a row's value for a <see cref="Finding.Values"/> entry: the text a message shows.</summary>
public static class FindingValues
{
    /// <summary>A day as <c>yyyy-MM-dd</c>.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string Of(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>An instant as ISO 8601 in UTC (<c>2026-12-06T10:00:00Z</c>).</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string Of(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>A time of day as <c>HH:mm</c> (<c>HH:mm:ss</c> with seconds).</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string Of(TimeOnly value) => value.ToString(value.Second == 0 ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>A duration as <c>[-][d.]hh:mm:ss</c> (invariant).</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string Of(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);

    /// <summary>A number, invariant.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string Of(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>A number, invariant.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string Of(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary><c>true</c> or <c>false</c>.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string Of(bool value) => value ? "true" : "false";

    /// <summary>The text itself.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string Of(string value) => value;

    /// <summary>An enum member's name.</summary>
    /// <typeparam name="TEnum">The enum.</typeparam>
    /// <param name="value">The value.</param>
    /// <returns>The name (the number for a value without one).</returns>
    public static string Name<TEnum>(TEnum value)
        where TEnum : struct, Enum
        => Enum.GetName(value) ?? Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

    /// <summary>A missing value: the empty text.</summary>
    public const string None = "";
}

/// <summary>Ready-made <see cref="IFindingAccess"/> answers for callers in process.</summary>
public static class FindingAccess
{
    /// <summary>
    /// Every finding of every aggregate: for a job, a notification or a test that reads findings without a caller. Never pass it
    /// for a request: the HTTP edge (<c>MapTarolFindings</c>) answers per caller.
    /// </summary>
    public static IFindingAccess All { get; } = new AllAccess();

    private sealed class AllAccess : IFindingAccess
    {
        public ValueTask<ListScope?> Scope<TAggregate>(CancellationToken cancellationToken)
            where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>
            => ValueTask.FromResult<ListScope?>(ListScope.All);
    }
}

/// <summary>Who may see which findings: answered per aggregate by the HTTP edge (<c>Read&lt;T&gt;</c> and an optional scope).</summary>
public interface IFindingAccess
{
    /// <summary>
    /// The rows of <typeparamref name="TAggregate"/>'s findings the caller may see: <see langword="null"/> for none (no
    /// <c>Read&lt;T&gt;</c>), <see cref="ListScope.All"/> for all, or a scope that restricts columns of the findings' rows
    /// (a rider sees the findings of their own rentals).
    /// </summary>
    /// <typeparam name="TAggregate">The aggregate.</typeparam>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The scope.</returns>
    ValueTask<ListScope?> Scope<TAggregate>(CancellationToken cancellationToken)
        where TAggregate : AggregateRoot<TAggregate>, IAggregateRoot<TAggregate>;
}

/// <summary>The application's findings (<see cref="QueriesTarolBuilderExtensions.AddFindings"/>).</summary>
public sealed class FindingRegistry
{
    private readonly List<FindingRule> _rules = [];

    /// <summary>The rules, in the order added.</summary>
    public IReadOnlyList<FindingRule> Rules => _rules;

    /// <summary>The zone whose day is <c>today</c> (default UTC).</summary>
    public TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.Utc;

    /// <summary>The most findings one request reads before sorting (default 10,000); past it the answer asks to filter (400).</summary>
    public int MaxFindings { get; set; } = 10_000;

    /// <summary>Adds rules.</summary>
    /// <param name="rules">The rules.</param>
    /// <returns>This registry.</returns>
    /// <exception cref="InvalidOperationException">A code is added twice.</exception>
    public FindingRegistry Add(params IEnumerable<FindingRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        foreach (var rule in rules)
        {
            ArgumentNullException.ThrowIfNull(rule);
            if (_rules.Any(r => r.Code == rule.Code))
                throw new InvalidOperationException($"The finding '{rule.Code}' is added twice.");
            _rules.Add(rule);
        }
        return this;
    }
}

/// <summary>A request for findings: always one tenant, at one clock, optionally filtered; errors first.</summary>
/// <param name="Tenant">The tenant (<see cref="Guid.Empty"/> for none). Set it from the caller, never from the request.</param>
/// <param name="Clock">The time the findings are evaluated at.</param>
public sealed record FindingsQuery(Guid Tenant, FindingClock Clock)
{
    /// <summary>Only these codes (null: all).</summary>
    public IReadOnlyCollection<string>? Codes { get; init; }

    /// <summary>Only these severities (null: all).</summary>
    public IReadOnlyCollection<FindingSeverity>? Severities { get; init; }

    /// <summary>Only findings about these aggregates (type names; null: all).</summary>
    public IReadOnlyCollection<string>? Aggregates { get; init; }

    /// <summary>Only the findings of this item (a detail page).</summary>
    public Guid? Id { get; init; }

    /// <summary>The cursor of the previous page (<see cref="FindingsPage.Next"/>).</summary>
    public string? After { get; init; }

    /// <summary>Findings to skip (≤ <see cref="ListQuery.MaxOffset"/>); ignored with <see cref="After"/>.</summary>
    public int? Offset { get; init; }

    /// <summary>The page size, 1 … <see cref="ListQuery.MaxLimit"/>.</summary>
    public int Limit { get; init; } = ListQuery.DefaultLimit;

    /// <summary>Whether to answer the total (cheap: every finding is read to sort them).</summary>
    public bool Count { get; init; }
}

/// <summary>A page of findings.</summary>
/// <param name="Items">The findings: severity, then aggregate, code and id.</param>
/// <param name="Next">The cursor of the next page; <see langword="null"/> on the last page.</param>
/// <param name="ETag">A weak ETag of the page (its findings, values included, the cursor and the total).</param>
/// <param name="Position">The lowest checkpoint of the projections read: every change at or before it is in the answer.</param>
/// <param name="State">Building while one of the projections is.</param>
/// <param name="Total">The number of findings of the filters, when asked.</param>
public sealed record FindingsPage(IReadOnlyList<Finding> Items, string? Next, string ETag, GlobalPosition Position, ProjectionState State, long? Total = null);

/// <summary>Reads findings (registered by <see cref="QueriesTarolBuilderExtensions.AddFindings"/>).</summary>
public interface IFindings
{
    /// <summary>The rules.</summary>
    FindingRegistry Registry { get; }

    /// <summary>A page of the findings the caller may see.</summary>
    /// <param name="query">The query.</param>
    /// <param name="access">The caller's access per aggregate.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The page; <see cref="Invalid"/> for a bad cursor, limit or offset, or more findings than <see cref="FindingRegistry.MaxFindings"/>.</returns>
    ValueTask<Result<FindingsPage>> List(FindingsQuery query, IFindingAccess access, CancellationToken cancellationToken);

    /// <summary>Waits until every projection the findings read has passed <paramref name="position"/> (<c>Tarol-Read-After</c>).</summary>
    /// <param name="position">The position.</param>
    /// <param name="timeout">The longest wait.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>Whether all passed it in time.</returns>
    ValueTask<bool> WaitFor(GlobalPosition position, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>The findings over the read stores: one list query per rule, merged and sorted (decision in docs/architecture/queries.md §Findings).</summary>
/// <param name="registry">The rules.</param>
/// <param name="models">The read stores.</param>
/// <param name="positions">The projections' positions (for <see cref="WaitFor"/>).</param>
public sealed class Findings(FindingRegistry registry, IReadModels models, IProjectionPositions positions) : IFindings
{
    /// <inheritdoc />
    public FindingRegistry Registry => registry;

    /// <inheritdoc />
    public async ValueTask<Result<FindingsPage>> List(FindingsQuery query, IFindingAccess access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(access);
        if (query.Limit is < 1 or > ListQuery.MaxLimit)
            return Invalid.Field("limit", "Query.Limit", $"The limit must be between 1 and {ListQuery.MaxLimit}.");
        if (query.Offset is < 0 or > ListQuery.MaxOffset)
            return Invalid.Field("offset", "Query.Offset", $"The offset must be between 0 and {ListQuery.MaxOffset}; page deeper with the cursor ('after').");
        var hash = Hash(query);
        var skip = query.Offset ?? 0;
        if (query.After is { } after)
        {
            if (!Cursor.TryDecode(after, "findings", hash, out var text, out _)
                || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out skip))
                return Invalid.Field("after", "Query.Cursor", "The cursor is not valid for these filters; start again without 'after'.");
        }

        var all = new List<Finding>();
        GlobalPosition? position = null;
        var state = ProjectionState.Current;
        foreach (var rule in registry.Rules)
        {
            if (query.Codes is { } codes && !codes.Contains(rule.Code))
                continue;
            if (query.Aggregates is { } aggregates && !aggregates.Contains(rule.Aggregate))
                continue;
            if (await rule.Scope(access, cancellationToken).ConfigureAwait(false) is not { } scope)
                continue;
            var start = new ListQuery(query.Tenant);
            if (query.Id is { } id)
                start = start with { Sets = [SetFilter.Of(SetFilter.IdColumn, [id])] };
            start = start.Within(scope);
            var found = await rule.Find(models, start, query.Clock, registry.MaxFindings - all.Count + 1, cancellationToken).ConfigureAwait(false);
            if (!found.TryGetValue(out (List<Finding> Items, GlobalPosition Position, ProjectionState State, bool Capped) part))
                return found.TryGetValue(out Violation? violation) ? violation : Error.Internal("Findings.Failed");
            if (part.Capped || all.Count + part.Items.Count > registry.MaxFindings)
                return Invalid.Field("code", "Findings.TooMany", $"More than {registry.MaxFindings} findings; filter by code, severity, aggregate or id.");
            all.AddRange(query.Severities is { } severities ? part.Items.Where(f => severities.Contains(f.Severity)) : part.Items);
            position = position is { } p && p < part.Position ? p : part.Position;
            if (part.State == ProjectionState.Building)
                state = ProjectionState.Building;
        }
        all.Sort(Order);
        var items = all.Skip(skip).Take(query.Limit).ToArray();
        var next = skip + items.Length < all.Count ? Cursor.Encode("findings", hash, (skip + items.Length).ToString(CultureInfo.InvariantCulture), Guid.Empty) : null;
        long? total = query.Count ? all.Count : null;
        return new FindingsPage(items, next, ETag(items, next, total), position ?? GlobalPosition.Start, state, total);
    }

    /// <inheritdoc />
    public async ValueTask<bool> WaitFor(GlobalPosition position, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var passed = true;
        foreach (var rule in registry.Rules.DistinctBy(static r => r.Projection))
            passed &= await rule.WaitFor(positions, position, timeout, cancellationToken).ConfigureAwait(false);
        return passed;
    }

    /// <summary>The list's order: severity (errors first), aggregate, code, id.</summary>
    private static int Order(Finding a, Finding b)
    {
        var order = a.Severity.CompareTo(b.Severity);
        if (order == 0)
            order = string.CompareOrdinal(a.Aggregate, b.Aggregate);
        if (order == 0)
            order = string.CompareOrdinal(a.Code, b.Code);
        return order != 0 ? order : a.Id.CompareTo(b.Id);
    }

    private static ulong Hash(FindingsQuery query)
    {
        var parts = new List<(string, ColumnType, object?)>
        {
            ("codes", ColumnType.Text, query.Codes is { } c ? string.Join(',', c.Order(StringComparer.Ordinal)) : null),
            ("severities", ColumnType.Text, query.Severities is { } s ? string.Join(',', s.Order()) : null),
            ("aggregates", ColumnType.Text, query.Aggregates is { } a ? string.Join(',', a.Order(StringComparer.Ordinal)) : null),
            ("id", ColumnType.Text, query.Id?.ToString("N")),
            ("today", ColumnType.Text, FindingValues.Of(query.Clock.Today)),
        };
        return Cursor.Hash(parts);
    }

    private static string ETag(IReadOnlyList<Finding> items, string? next, long? total)
    {
        var text = new StringBuilder();
        foreach (var f in items)
        {
            text.Append(f.Code).Append('|').Append((int)f.Severity).Append('|').Append(f.Id.ToString("N"));
            foreach (var (key, value) in f.Values.OrderBy(static v => v.Key, StringComparer.Ordinal))
                text.Append('|').Append(key).Append('=').Append(value.Length).Append(':').Append(value);
            text.Append('\n');
        }
        return StableTag(text.ToString(), next, total);
    }

    private static string StableTag(string text, string? next, long? total)
    {
        // FNV-1a 64 over the page's text, the cursor and the total: stable across processes (string.GetHashCode is not)
        var h = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(text + "\u0001" + next + "\u0002" + total?.ToString(CultureInfo.InvariantCulture)))
        {
            h ^= b;
            h *= 1099511628211UL;
        }
        return $"W/\"{h:x16}\"";
    }
}
