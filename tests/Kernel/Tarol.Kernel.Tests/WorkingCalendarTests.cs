namespace Tarol.Kernel.Tests;

/// <summary>N-45 of Tarol-Language: a task's due time in working days, Monday to Friday, with holidays and a zone.</summary>
public sealed class WorkingCalendarTests
{
    private static readonly TimeZoneInfo Berlin = TimeZones.Find("Europe/Berlin");

    [Theory]
    [InlineData("2026-12-14T10:00:00+00:00", 1, "2026-12-15T10:00:00+00:00")] // Monday + 1: Tuesday
    [InlineData("2026-12-18T10:00:00+00:00", 1, "2026-12-21T10:00:00+00:00")] // Friday + 1: Monday
    [InlineData("2026-12-19T10:00:00+00:00", 1, "2026-12-21T10:00:00+00:00")] // Saturday + 1: Monday
    [InlineData("2026-12-20T23:30:00+00:00", 1, "2026-12-21T23:30:00+00:00")] // Sunday night + 1: Monday night
    [InlineData("2026-12-16T10:00:00+00:00", 3, "2026-12-21T10:00:00+00:00")] // Wednesday + 3: Monday
    [InlineData("2026-12-14T10:00:00+00:00", 10, "2026-12-28T10:00:00+00:00")] // two weeks
    public void Counts_Monday_to_Friday_keeping_the_time_of_day(string from, int days, string expected)
        => WorkingCalendar.MondayToFriday.AddWorkingDays(DateTimeOffset.Parse(from, null), days).ShouldBe(DateTimeOffset.Parse(expected, null));

    [Fact]
    public void Zero_days_is_the_start_and_negative_days_are_refused()
    {
        var saturday = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
        WorkingCalendar.MondayToFriday.AddWorkingDays(saturday, 0).ShouldBe(saturday);
        Should.Throw<ArgumentOutOfRangeException>(() => WorkingCalendar.MondayToFriday.AddWorkingDays(saturday, -1));
    }

    [Fact]
    public void Skips_holidays()
    {
        var calendar = WorkingCalendar.MondayToFriday.WithHolidays([new DateOnly(2026, 12, 24), new DateOnly(2026, 12, 25)]);
        calendar.IsWorkingDay(new DateOnly(2026, 12, 24)).ShouldBeFalse();
        calendar.IsWorkingDay(new DateOnly(2026, 12, 23)).ShouldBeTrue();
        // Wednesday 23rd + 1: Thursday and Friday are holidays, so Monday 28th
        calendar.AddWorkingDays(new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero), 1).ShouldBe(new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero));
        WorkingCalendar.MondayToFriday.Holidays.ShouldBeEmpty();
    }

    [Fact]
    public void Counts_the_calendar_days_of_its_zone()
    {
        // Friday 23:30 UTC is Saturday 00:30 in Berlin: + 1 working day is Monday 00:30 in Berlin, Sunday 23:30 UTC
        var calendar = WorkingCalendar.MondayToFriday.InZone(Berlin);
        var result = calendar.AddWorkingDays(new DateTimeOffset(2026, 12, 18, 23, 30, 0, TimeSpan.Zero), 1);
        result.ShouldBe(new DateTimeOffset(2026, 12, 21, 0, 30, 0, TimeSpan.FromHours(1)));
        result.Offset.ShouldBe(TimeSpan.FromHours(1));
        WorkingCalendar.MondayToFriday.AddWorkingDays(new DateTimeOffset(2026, 12, 18, 23, 30, 0, TimeSpan.Zero), 1)
            .ShouldBe(new DateTimeOffset(2026, 12, 21, 23, 30, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Keeps_the_local_time_across_a_change_of_offset_and_moves_past_a_skipped_hour()
    {
        var calendar = WorkingCalendar.MondayToFriday.InZone(Berlin);
        // Friday 27 March 2026 09:00 CET + 1: Monday 30 March 09:00 CEST (summer time began on Sunday)
        calendar.AddWorkingDays(new DateTimeOffset(2026, 3, 27, 9, 0, 0, TimeSpan.FromHours(1)), 1)
            .ShouldBe(new DateTimeOffset(2026, 3, 30, 9, 0, 0, TimeSpan.FromHours(2)));
        // a calendar whose Sunday is a working day: Saturday 02:30 + 1 is Sunday 29 March, whose 02:30 doesn't exist
        var everyDay = new WorkingCalendar(Enum.GetValues<DayOfWeek>(), zone: Berlin);
        var skipped = everyDay.AddWorkingDays(new DateTimeOffset(2026, 3, 28, 2, 30, 0, TimeSpan.FromHours(1)), 1);
        skipped.ShouldBe(new DateTimeOffset(2026, 3, 29, 3, 30, 0, TimeSpan.FromHours(2)));
    }

    [Fact]
    public void Another_working_week()
    {
        var sundayToThursday = new WorkingCalendar([DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday]);
        // Thursday + 1: Sunday
        sundayToThursday.AddWorkingDays(new DateTimeOffset(2026, 12, 17, 8, 0, 0, TimeSpan.Zero), 1).ShouldBe(new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero));
        sundayToThursday.WithHolidays([new DateOnly(2026, 12, 20)]).AddWorkingDays(new DateTimeOffset(2026, 12, 17, 8, 0, 0, TimeSpan.Zero), 1)
            .ShouldBe(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Refuses_a_week_without_a_working_day()
    {
        Should.Throw<ArgumentException>(() => new WorkingCalendar([])).Message.ShouldContain("at least one working day");
        Should.Throw<ArgumentOutOfRangeException>(() => new WorkingCalendar([(DayOfWeek)7]));
    }
}
