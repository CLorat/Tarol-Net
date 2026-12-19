namespace Tarol.Kernel;

/// <summary>
/// Which days are working days, for due times that count them (N-45 of Tarol-Language: "the deputy takes over after 3
/// working days"). A calendar is data: the working days of the week, the holidays and the zone whose calendar days count
/// (a tenant's settings, read like its time zone). It is immutable and has no clock: pass the time to start from.
/// </summary>
public sealed class WorkingCalendar
{
    private readonly bool[] _week = new bool[7];
    private readonly HashSet<DateOnly> _holidays;

    /// <summary>A calendar of the given working days of the week, holidays and zone.</summary>
    /// <param name="workingDays">The days of the week that are working days; at least one.</param>
    /// <param name="holidays">Days that are not working days although their day of the week is (local dates in <paramref name="zone"/>).</param>
    /// <param name="zone">The zone whose calendar days count; <see cref="TimeZoneInfo.Utc"/> when <see langword="null"/>.</param>
    /// <exception cref="ArgumentException">No working day of the week.</exception>
    public WorkingCalendar(IEnumerable<DayOfWeek> workingDays, IEnumerable<DateOnly>? holidays = null, TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(workingDays);
        foreach (var day in workingDays)
        {
            if (day is < DayOfWeek.Sunday or > DayOfWeek.Saturday)
                throw new ArgumentOutOfRangeException(nameof(workingDays), day, "Not a day of the week.");
            _week[(int)day] = true;
        }

        if (!_week.Contains(true))
            throw new ArgumentException("A working calendar needs at least one working day of the week.", nameof(workingDays));
        _holidays = [.. holidays ?? []];
        Zone = zone ?? TimeZoneInfo.Utc;
    }

    /// <summary>Monday to Friday in UTC, without holidays.</summary>
    public static WorkingCalendar MondayToFriday { get; } =
        new([DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday]);

    /// <summary>The zone whose calendar days count.</summary>
    public TimeZoneInfo Zone { get; }

    /// <summary>The holidays.</summary>
    public IReadOnlySet<DateOnly> Holidays => _holidays;

    /// <summary>This calendar with these holidays instead of its own.</summary>
    /// <param name="holidays">The holidays (local dates in <see cref="Zone"/>).</param>
    /// <returns>The calendar.</returns>
    public WorkingCalendar WithHolidays(IEnumerable<DateOnly> holidays) => new(Days(), holidays, Zone);

    /// <summary>This calendar, counting the calendar days of <paramref name="zone"/>.</summary>
    /// <param name="zone">The zone (<see cref="TimeZones.Find(string)"/>).</param>
    /// <returns>The calendar.</returns>
    public WorkingCalendar InZone(TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return new(Days(), _holidays, zone);
    }

    /// <summary>Whether <paramref name="day"/> is a working day: a working day of the week and no holiday.</summary>
    /// <param name="day">The day.</param>
    /// <returns><see langword="true"/> for a working day.</returns>
    public bool IsWorkingDay(DateOnly day) => _week[(int)day.DayOfWeek] && !_holidays.Contains(day);

    /// <summary>
    /// The time <paramref name="days"/> working days after <paramref name="from"/>, at the same local time of day: Friday 10:00
    /// plus one working day is Monday 10:00, and Saturday 10:00 plus one is Monday 10:00 too. A local time that the day skips
    /// (the start of summer time) moves on by the gap. Zero days is <paramref name="from"/>.
    /// </summary>
    /// <param name="from">The start.</param>
    /// <param name="days">The working days to add; not negative.</param>
    /// <returns>The time, with <see cref="Zone"/>'s offset.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="days"/> is negative.</exception>
    public DateTimeOffset AddWorkingDays(DateTimeOffset from, int days)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(days);
        if (days == 0)
            return from;
        var local = TimeZoneInfo.ConvertTime(from, Zone);
        var day = DateOnly.FromDateTime(local.DateTime);
        for (var counted = 0; counted < days;)
        {
            day = day.AddDays(1);
            if (IsWorkingDay(day))
                counted++;
        }

        var wall = day.ToDateTime(TimeOnly.FromDateTime(local.DateTime), DateTimeKind.Unspecified);
        // a skipped local time gets the offset before the gap, so it lands just after it (02:30 on the spring change is 03:30)
        return TimeZoneInfo.ConvertTime(new DateTimeOffset(wall, Zone.GetUtcOffset(wall)), Zone);
    }

    private DayOfWeek[] Days() => [.. Enumerable.Range(0, 7).Where(i => _week[i]).Select(i => (DayOfWeek)i)];
}
