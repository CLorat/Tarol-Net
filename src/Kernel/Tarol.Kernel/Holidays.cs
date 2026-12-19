namespace Tarol.Kernel;

/// <summary>A public holiday: its date and its name (<c>2026-12-25 Christmas Day</c>).</summary>
/// <param name="Date">The day.</param>
/// <param name="Name">The holiday's name.</param>
public sealed record Holiday(DateOnly Date, string Name);

/// <summary>
/// The public holidays of a region (Tarol-Language N-45): they depend on the country, often on its state or canton, and change
/// by law. The host registers one: <see cref="HolidayRules"/>, a library or an external service. Read it outside a change
/// (a job) and record what it answered as events, so that a due time computed from it stays reproducible and testable.
/// </summary>
public interface IHolidayProvider
{
    /// <summary>The public holidays of <paramref name="region"/> in <paramref name="year"/>, in date order.</summary>
    /// <param name="region">An ISO 3166 code: a country (<c>"AT"</c>) or a subdivision (<c>"DE-BY"</c>, <c>"CH-ZH"</c>).</param>
    /// <param name="year">The year.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The holidays; empty for a region the provider doesn't know.</returns>
    ValueTask<IReadOnlyList<Holiday>> Holidays(string region, int year, CancellationToken cancellationToken = default);
}

/// <summary>
/// A rule of <see cref="HolidayRules"/>: a holiday on a fixed day of the year (<see cref="Fixed"/>) or a number of days from
/// Easter Sunday (<see cref="Easter"/>), optionally only in a range of years (a holiday introduced or abolished by law).
/// </summary>
public sealed class HolidayRule
{
    private readonly int _month;
    private readonly int _day;
    private readonly int? _fromEaster;

    private HolidayRule(string name, int month, int day, int? fromEaster)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        _month = month;
        _day = day;
        _fromEaster = fromEaster;
    }

    /// <summary>The holiday's name.</summary>
    public string Name { get; }

    /// <summary>The first year the holiday is kept; <see langword="null"/>: always.</summary>
    public int? FromYear { get; private init; }

    /// <summary>The last year the holiday is kept; <see langword="null"/>: still.</summary>
    public int? ToYear { get; private init; }

    /// <summary>This rule, kept from <paramref name="year"/> on (a holiday introduced by law).</summary>
    /// <param name="year">The first year.</param>
    /// <returns>The rule.</returns>
    public HolidayRule From(int year) => new(Name, _month, _day, _fromEaster) { FromYear = year, ToYear = ToYear };

    /// <summary>This rule, kept until <paramref name="year"/> (a holiday abolished by law).</summary>
    /// <param name="year">The last year.</param>
    /// <returns>The rule.</returns>
    public HolidayRule Until(int year) => new(Name, _month, _day, _fromEaster) { FromYear = FromYear, ToYear = year };

    /// <summary>A holiday on the same day every year (<c>Fixed(12, 25, "Christmas Day")</c>); 29 February only in leap years.</summary>
    /// <param name="month">The month, 1 to 12.</param>
    /// <param name="day">The day of the month.</param>
    /// <param name="name">The holiday's name.</param>
    /// <returns>The rule.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No such day in any year.</exception>
    public static HolidayRule Fixed(int month, int day, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(month, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(month, 12);
        ArgumentOutOfRangeException.ThrowIfLessThan(day, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(day, DateTime.DaysInMonth(2024, month), nameof(day));
        return new(name, month, day, null);
    }

    /// <summary>A holiday a number of days from Easter Sunday (Gregorian): <c>Easter(1, "Easter Monday")</c>, <c>Easter(-2, "Good Friday")</c>.</summary>
    /// <param name="days">Days after Easter Sunday; negative before it.</param>
    /// <param name="name">The holiday's name.</param>
    /// <returns>The rule.</returns>
    public static HolidayRule Easter(int days, string name) => new(name, 0, 0, days);

    /// <summary>The holiday's date in <paramref name="year"/>, or <see langword="null"/> when it isn't kept that year.</summary>
    /// <param name="year">The year.</param>
    /// <returns>The date.</returns>
    public DateOnly? In(int year)
    {
        if (year < FromYear || year > ToYear)
            return null;
        if (_fromEaster is { } days)
            return HolidayRules.EasterSunday(year).AddDays(days);
        return _day <= DateTime.DaysInMonth(year, _month) ? new DateOnly(year, _month, _day) : null;
    }
}

/// <summary>
/// An <see cref="IHolidayProvider"/> from rules the host writes down per region: fixed days and days from Easter. A
/// subdivision (<c>"DE-BY"</c>) keeps its country's rules (<c>"DE"</c>) and adds its own. It ships no holidays of any
/// country: the rules are the host's data, kept like its other configuration.
/// </summary>
/// <example>
/// <code>
/// var rules = new HolidayRules(new Dictionary&lt;string, IReadOnlyList&lt;HolidayRule&gt;&gt;
/// {
///     ["AT"] = [HolidayRule.Fixed(1, 1, "Neujahr"), HolidayRule.Easter(1, "Ostermontag"), HolidayRule.Fixed(12, 25, "Christtag")],
///     ["DE"] = [HolidayRule.Fixed(1, 1, "Neujahr"), HolidayRule.Easter(-2, "Karfreitag"), HolidayRule.Fixed(10, 3, "Tag der Deutschen Einheit")],
///     ["DE-BY"] = [HolidayRule.Fixed(1, 6, "Heilige Drei Könige"), HolidayRule.Easter(60, "Fronleichnam")],
/// });
/// services.AddSingleton&lt;IHolidayProvider&gt;(rules);
/// </code>
/// </example>
public sealed class HolidayRules : IHolidayProvider
{
    private readonly Dictionary<string, HolidayRule[]> _regions;

    /// <summary>The rules by region code (compared without case).</summary>
    /// <param name="regions">Each region's rules.</param>
    public HolidayRules(IReadOnlyDictionary<string, IReadOnlyList<HolidayRule>> regions)
    {
        ArgumentNullException.ThrowIfNull(regions);
        _regions = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (region, rules) in regions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(region);
            ArgumentNullException.ThrowIfNull(rules);
            _regions[region.Trim()] = [.. rules];
        }
    }

    /// <summary>The regions that have rules.</summary>
    public IReadOnlyCollection<string> Regions => _regions.Keys;

    /// <summary>
    /// The holidays of <paramref name="region"/> in <paramref name="year"/>, in date order: its country's rules, then its own.
    /// Two rules on one day give one holiday, named by the first. Empty for a region without rules.
    /// </summary>
    /// <param name="region">A country or subdivision code.</param>
    /// <param name="year">The year, 1583 (the first full Gregorian year) to 9999.</param>
    /// <returns>The holidays.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="year"/> is out of range.</exception>
    public IReadOnlyList<Holiday> For(string region, int year)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(region);
        CheckYear(year);
        region = region.Trim();
        var dash = region.IndexOf('-', StringComparison.Ordinal);
        IEnumerable<HolidayRule> rules = [];
        if (dash > 0 && _regions.TryGetValue(region[..dash], out var country))
            rules = country;
        if (_regions.TryGetValue(region, out var own))
            rules = rules.Concat(own);
        var byDate = new SortedDictionary<DateOnly, Holiday>();
        foreach (var rule in rules)
        {
            if (rule.In(year) is { } date)
                byDate.TryAdd(date, new Holiday(date, rule.Name));
        }

        return [.. byDate.Values];
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<Holiday>> Holidays(string region, int year, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(For(region, year));

    /// <summary>Easter Sunday of <paramref name="year"/> in the Gregorian calendar (the anonymous Gregorian algorithm).</summary>
    /// <param name="year">The year, 1583 to 9999.</param>
    /// <returns>The date.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="year"/> is out of range.</exception>
    public static DateOnly EasterSunday(int year)
    {
        CheckYear(year);
        int a = year % 19, b = year / 100, c = year % 100, d = b / 4, e = b % 4;
        int f = (b + 8) / 25, g = (b - f + 1) / 3, h = ((19 * a) + b - d - g + 15) % 30;
        int i = c / 4, k = c % 4, l = (32 + (2 * e) + (2 * i) - h - k) % 7, m = (a + (11 * h) + (22 * l)) / 451;
        var n = h + l - (7 * m) + 114;
        return new DateOnly(year, n / 31, (n % 31) + 1);
    }

    private static void CheckYear(int year)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(year, 1583);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(year, 9999);
    }
}
