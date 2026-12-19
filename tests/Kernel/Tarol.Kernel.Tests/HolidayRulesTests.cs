namespace Tarol.Kernel.Tests;

/// <summary>N-45 of Tarol-Language: public holidays by region from rules the host writes down.</summary>
public sealed class HolidayRulesTests
{
    private static readonly HolidayRules Rules = new(new Dictionary<string, IReadOnlyList<HolidayRule>>
    {
        ["AT"] = [HolidayRule.Fixed(1, 1, "Neujahr"), HolidayRule.Easter(1, "Ostermontag"), HolidayRule.Fixed(12, 25, "Christtag")],
        ["DE"] = [HolidayRule.Fixed(1, 1, "Neujahr"), HolidayRule.Easter(-2, "Karfreitag"), HolidayRule.Fixed(10, 3, "Tag der Deutschen Einheit")],
        ["DE-BY"] = [HolidayRule.Fixed(1, 6, "Heilige Drei Könige"), HolidayRule.Easter(60, "Fronleichnam"), HolidayRule.Fixed(1, 1, "Neujahr (Bayern)")],
        ["XX"] = [HolidayRule.Fixed(2, 29, "Leap day"), HolidayRule.Fixed(5, 1, "Old holiday").Until(2025), HolidayRule.Fixed(6, 1, "New holiday").From(2026)],
    });

    [Theory]
    [InlineData(2000, "2000-04-23")]
    [InlineData(2019, "2019-04-21")]
    [InlineData(2024, "2024-03-31")]
    [InlineData(2025, "2025-04-20")]
    [InlineData(2026, "2026-04-05")]
    [InlineData(2027, "2027-03-28")]
    [InlineData(2038, "2038-04-25")]
    public void Easter_sunday_is_the_gregorian_one(int year, string expected)
        => HolidayRules.EasterSunday(year).ShouldBe(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void A_country_has_its_rules_in_date_order()
        => Names(Rules.For("AT", 2026)).ShouldBe(["2026-01-01 Neujahr", "2026-04-06 Ostermontag", "2026-12-25 Christtag"]);

    [Fact]
    public void A_subdivision_keeps_its_country_s_rules_and_adds_its_own_and_one_day_is_one_holiday()
        => Names(Rules.For("de-by", 2026)).ShouldBe([
            "2026-01-01 Neujahr", "2026-01-06 Heilige Drei Könige", "2026-04-03 Karfreitag", "2026-06-04 Fronleichnam", "2026-10-03 Tag der Deutschen Einheit"]);

    [Fact]
    public void A_subdivision_without_rules_of_its_own_is_its_country()
        => Names(Rules.For("DE-BE", 2026)).ShouldBe(["2026-01-01 Neujahr", "2026-04-03 Karfreitag", "2026-10-03 Tag der Deutschen Einheit"]);

    [Fact]
    public void An_unknown_region_has_no_holidays()
    {
        Rules.For("FR", 2026).ShouldBeEmpty();
        Rules.Regions.ShouldBe(["AT", "DE", "DE-BY", "XX"], ignoreOrder: true);
    }

    [Fact]
    public void Years_and_leap_days_decide_whether_a_holiday_is_kept()
    {
        Names(Rules.For("XX", 2024)).ShouldBe(["2024-02-29 Leap day", "2024-05-01 Old holiday"]);
        Names(Rules.For("XX", 2026)).ShouldBe(["2026-06-01 New holiday"]);
    }

    [Fact]
    public async Task It_is_a_provider()
    {
        Names(await ((IHolidayProvider)Rules).Holidays("AT", 2027, TestContext.Current.CancellationToken)).ShouldBe(["2027-01-01 Neujahr", "2027-03-29 Ostermontag", "2027-12-25 Christtag"]);
    }

    [Fact]
    public void Refuses_what_no_year_has()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => HolidayRule.Fixed(2, 30, "No day"));
        Should.Throw<ArgumentOutOfRangeException>(() => HolidayRule.Fixed(13, 1, "No month"));
        Should.Throw<ArgumentException>(() => HolidayRule.Easter(1, " "));
        Should.Throw<ArgumentOutOfRangeException>(() => HolidayRules.EasterSunday(1500));
    }

    private static string[] Names(IReadOnlyList<Holiday> holidays)
        => [.. holidays.Select(h => $"{h.Date:yyyy-MM-dd} {h.Name}")];
}
