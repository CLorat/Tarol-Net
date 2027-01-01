using Tarol.Files;
using static Tarol.Plans.Tests.Draw;

namespace Tarol.Plans.Tests;

/// <summary>What may become of a stored plan.</summary>
public sealed class PlanCheckTests
{
    private static readonly PlanRules Any = new();

    /// <summary>Ground floor and first floor as they are stored.</summary>
    private static readonly PlanSheets Stored = Plan(Sheet(1, "Ground floor", 11, 5826, 4120, small: 12), Sheet(2, "First floor", 21, 4000, 3000));

    private static PlanSheets Sent(params PlanSheet[] sheets) => Plan(sheets);

    [Fact]
    public void A_picture_s_size_Should_be_its_file_s_whatever_was_sent()
    {
        var sent = Sent(Sheet(1, "Ground floor", 11, 1, 1, small: 12), Sheet(3, "Roof", 31, 10_000, 10, small: 32));
        PlanCheck.NewFiles(sent, Stored).ShouldBe([FileId(31), FileId(32)]);

        var check = PlanCheck.Check(Any, sent, Stored, [File(32, 1600, 1200), File(31, 4000, 3000), File(99, 1, 1)]);

        check.Said().ShouldBeEmpty();
        check.Plan.ShouldBe(Plan(Sheet(1, "Ground floor", 11, 5826, 4120, small: 12), Sheet(3, "Roof", 31, 4000, 3000, small: 32)));
    }

    [Fact]
    public void A_plan_saved_again_Should_be_the_stored_one()
    {
        var sent = Sent(Sheet(1, "Ground floor", 11, small: 12), Sheet(2, "First floor", 21));

        PlanCheck.NewFiles(sent, Stored).ShouldBeEmpty();
        PlanCheck.Check(Any, sent, Stored, []).Plan.ShouldBe(Stored);
    }

    [Fact]
    public void A_picture_that_is_not_there_for_this_writer_Should_be_refused_at_its_sheet()
    {
        var sent = Sent(Sheet(1, "Ground floor", 11, 9, 9, small: 13), Sheet(3, "Roof", 31, 9, 9));

        var check = PlanCheck.Check(Any, sent, Stored, []);

        check.Said().ShouldBe([$"1 Plan.PictureUnknown {FileId(13)}", $"3 Plan.PictureUnknown {FileId(31)}"]);
        check.Errors.ToInvalid("plan")!.Errors.Select(static e => e.Field).ShouldBe([$"plan.{Id(1)}", $"plan.{Id(3)}"]);
        check.Plan.Sheets[1].Picture.Width.ShouldBe(0);
        new List<PlanError>().ToInvalid("plan").ShouldBeNull();
    }

    [Theory]
    [InlineData(FileTypes.Pdf, 0, 1000, "3 Plan.NoPicture application/pdf")]
    [InlineData(FileTypes.Jpeg, 0, 1000, "3 Plan.NoPicture image/jpeg")]
    [InlineData(FileTypes.Gif, 100, 1000, "3 Plan.NoPicture image/gif")]
    [InlineData(FileTypes.WebP, 100, 10 * 1024 * 1024 + 1, "3 Plan.PictureTooLarge bytes 10485761/10485760")]
    [InlineData(FileTypes.WebP, 5001, 1000, "3 Plan.PictureTooLarge pixels 25005000/25000000")]
    [InlineData(FileTypes.WebP, 5000, 10 * 1024 * 1024, null)]
    public void A_file_Should_be_a_picture_within_the_limits(string type, int width, long bytes, string? says)
        => PlanCheck.Check(Any, Sent(Sheet(3, "Roof", 31)), null, [File(31, width, 5000, bytes, type)]).Said().ShouldBe(says is null ? [] : [says]);

    [Theory]
    [InlineData(5826, 4120, null)]
    [InlineData(2913, 2060, null)]                                                          // half the pixels
    [InlineData(5826, 4140, null)]                                                          // 0.49 % higher
    [InlineData(5826, 4142, "1 Plan.Proportions 5826x4142/5826x4120")]                      // 0.53 %
    [InlineData(5826, 4098, "1 Plan.Proportions 5826x4098/5826x4120")]
    [InlineData(4120, 5826, "1 Plan.Proportions 4120x5826/5826x4120")]                      // turned
    public void Another_picture_of_a_sheet_Should_have_its_proportions(int width, int height, string? says)
    {
        var sent = Sent(Sheet(1, "Ground floor", 15), Sheet(2, "First floor", 21));
        PlanCheck.NewFiles(sent, Stored).ShouldBe([FileId(15)]);

        PlanCheck.Check(Any, sent, Stored, [File(15, width, height)]).Said().ShouldBe(says is null ? [] : [says]);
        // as a new sheet it is welcome
        PlanCheck.Check(Any, Sent(Sheet(4, "Ground floor", 15), Sheet(2, "First floor", 21)), Stored, [File(15, width, height)]).Said().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(1600, 1131, 1000, null)]
    [InlineData(1601, 1132, 1000, "3 Plan.SmallTooLarge side 1601/1600")]
    [InlineData(1131, 1601, 1000, "3 Plan.SmallTooLarge side 1601/1600")]
    [InlineData(1600, 1131, 1024 * 1024 + 1, "3 Plan.SmallTooLarge bytes 1048577/1048576")]
    [InlineData(1600, 1120, 1000, "3 Plan.SmallOther 1600x1120/5826x4120")]
    public void A_small_picture_Should_be_small_and_the_same(int width, int height, long bytes, string? says)
        => PlanCheck.Check(Any, Sent(Sheet(3, "Roof", 31, small: 32)), null, [File(31, 5826, 4120), File(32, width, height, bytes)]).Said().ShouldBe(says is null ? [] : [says]);

    [Theory]
    [InlineData(80, null)]                                                                  // 20,000 x 1,006 made 1,600 wide is 80.48 high: 0.6 % away
    [InlineData(82, "3 Plan.SmallOther 1600x82/20000x1006")]
    public void A_long_and_narrow_one_Should_come_as_near_as_a_pixel(int height, string? says)
        => PlanCheck.Check(Any, Sent(Sheet(3, "Left side", 31, small: 32)), null, [File(31, 20_000, 1_006), File(32, 1_600, height)]).Said().ShouldBe(says is null ? [] : [says]);

    [Fact]
    public void A_small_file_of_the_plan_Should_not_pass_as_a_picture_or_as_another_sheet_s_small_one()
    {
        // 12 is stored, but only as the small one of 11: nobody knows its size here
        var sent = Sent(Sheet(1, "Ground floor", 12), Sheet(2, "First floor", 21, small: 12));

        PlanCheck.NewFiles(sent, Stored).ShouldBe([FileId(12)]);
        PlanCheck.Check(Any, sent, Stored, [File(12, 1600, 1131)]).Said().ShouldBe(["2 Plan.SmallOther 1600x1131/4000x3000"]);
    }

    [Fact]
    public void A_plan_stored_without_a_size_Should_get_one()
    {
        var unmeasured = Plan(Sheet(1, "Ground floor", 11, small: 12));

        PlanCheck.NewFiles(unmeasured, unmeasured).ShouldBe([FileId(11), FileId(12)]);
        PlanCheck.Check(Any, unmeasured, unmeasured, [File(11, 5826, 4120), File(12, 1600, 1131)]).Plan.ShouldBe(Plan(Sheet(1, "Ground floor", 11, 5826, 4120, small: 12)));
    }

    [Fact]
    public void Names_Should_be_there_short_visible_and_different()
    {
        PlanSheet Roof(string name) => Sheet(3, name, 21);
        string[] Said(params PlanSheet[] sheets) => PlanCheck.Check(Any, Sent([.. Stored.Sheets, .. sheets]), Stored, []).Said();

        Said(Roof("   ")).ShouldBe(["3 Plan.NameEmpty"]);
        Said(Roof(new string('a', 80))).ShouldBeEmpty();
        Said(Roof(new string('a', 81))).ShouldBe(["3 Plan.NameTooLong 81/80"]);
        Said(Roof("ground FLOOR")).ShouldBe(["3 Plan.NameTwice"]);
        Said(Roof("Roof"), Sheet(4, "ROOF", 21)).ShouldBe(["4 Plan.NameTwice"]);
        Said(Roof("Ro\u202eof")).ShouldBe(["3 Plan.Character U+202E"]);
        Said(Roof("Ro\0of")).ShouldBe(["3 Plan.Character U+0000"]);
        Said(Roof("Dach \U0001f469\u200d\U0001f527")).ShouldBeEmpty();
    }

    [Fact]
    public void A_new_name_Should_be_told_wherever_it_stands_and_two_swapped_ones_be_fine()
    {
        PlanCheck.Check(Any, Sent(Sheet(3, "First floor", 21), Sheet(2, "First floor", 21)), Stored, []).Said().ShouldBe(["3 Plan.NameTwice"]);
        PlanCheck.Check(Any, Sent(Sheet(1, "First floor", 11, small: 12), Sheet(2, "Ground floor", 21)), Stored, []).Said().ShouldBeEmpty();
    }

    [Fact]
    public void What_is_there_Should_stay_whatever_the_rules_are_now()
    {
        // stored by an import that nobody checked
        var old = Plan([.. Enumerable.Range(1, 60).Select(static i => Sheet(i, "", 100 + i, 30_000, 1))]);
        var sent = Plan([.. Enumerable.Range(1, 60).Select(static i => Sheet(i, "", 100 + i))]);

        PlanCheck.Check(new PlanRules { Max = 3 }, sent, old, []).ShouldSatisfyAllConditions(c => c.Said().ShouldBeEmpty(), c => c.Plan.ShouldBe(old));
        PlanCheck.Check(new PlanRules { Max = 3 }, Plan([.. sent.Sheets.Skip(20)]), old, []).Said().ShouldBeEmpty();
        PlanCheck.Check(Any, Plan([.. sent.Sheets, Sheet(61, "a", 161)]), old, []).Said().ShouldBe(["Plan.TooManySheets 61/50"]);
    }

    [Theory]
    [InlineData(12, 12, null)]
    [InlineData(12, 13, "Plan.TooManySheets 13/12")]
    [InlineData(null, 50, null)]
    [InlineData(null, 51, "Plan.TooManySheets 51/50")]
    [InlineData(1000, 51, "Plan.TooManySheets 51/50")]
    [InlineData(-1, 1, "Plan.TooManySheets 1/0")]
    public void Too_many_sheets_Should_be_refused_alone(int? max, int sheets, string? says)
    {
        var sent = Plan([.. Enumerable.Range(1, sheets).Select(static i => Sheet(i, $"{i}", 500))]);

        PlanCheck.Check(new PlanRules { Max = max }, sent, null, [File(500, 10, 10)]).Said().ShouldBe(says is null ? [] : [says]);
        PlanCheck.NewFiles(sent, null).Count.ShouldBe(sheets > 50 ? 0 : 1);               // nobody looks up what is refused anyway
    }

    [Fact]
    public void One_id_for_two_sheets_Should_be_refused()
        => PlanCheck.Check(Any, Sent([.. Stored.Sheets, Sheet(2, "Roof", 21)]), Stored, []).Said().ShouldBe(["2 Plan.SheetTwice"]);

    [Fact]
    public void Errors_Should_end_somewhere()
        => PlanCheck.Check(Any, Plan([.. Enumerable.Range(1, 50).Select(static i => Sheet(i, "", 500 + i))]), null, []).Errors.Count.ShouldBe(PlanLimits.MaxErrors);

    [Fact]
    public void A_member_of_a_later_version_Should_be_refused_when_sent_and_not_when_stored()
    {
        var later = PlanSheets.Parse(Stored.ToJson().Replace("\"width\":5826", "\"lies\":{\"x\":0},\"width\":5826", StringComparison.Ordinal));

        PlanCheck.Check(Any, later, Stored, []).Said().ShouldBe(["Plan.UnknownMember sheets.picture.lies"]);
        PlanCheck.Check(Any, Stored, later, []).ShouldSatisfyAllConditions(c => c.Said().ShouldBeEmpty(), c => c.Plan.ShouldBe(Stored));
    }

    [Fact]
    public void A_sheet_Should_go_and_come_back()
    {
        var without = PlanCheck.Check(Any, Sent(Sheet(2, "First floor", 21)), Stored, []);
        without.Said().ShouldBeEmpty();
        var place = new PlaceOnPlan(Id(7), SheetId(1), 10, 10);
        PlaceCheck.ToDo(place, new PlanOf(Id(7), without.Plan))!.Code.ShouldBe(PlanErrors.SheetGoneCode);

        // from the history: the page sends it as it was, and its files are still there
        var back = PlanCheck.Check(Any, Sent([.. Stored.Sheets]), without.Plan, [File(11, 5826, 4120), File(12, 1600, 1131)]);

        back.Plan.ShouldBe(Stored);
        PlaceCheck.ToDo(place, new PlanOf(Id(7), back.Plan)).ShouldBeNull();
    }

    [Fact]
    public void The_uploads_Should_have_the_limits_the_check_has()
    {
        (PlanLimits.Picture.MaxBytes, PlanLimits.Small.MaxBytes).ShouldBe((10 * 1024 * 1024, 1024 * 1024));
        PlanLimits.Picture.Picture!.MaxPixels.ShouldBe(25_000_000);
        PlanLimits.Small.Picture.ShouldNotBeNull();
        PlanLimits.Small.Types.ShouldBe([FileTypes.Jpeg, FileTypes.Png, FileTypes.WebP]);
    }
}
