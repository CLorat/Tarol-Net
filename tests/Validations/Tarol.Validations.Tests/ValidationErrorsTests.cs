using System.Text.RegularExpressions;
using Tarol.Results;

namespace Tarol.Validations.Tests;

public class ValidationErrorsTests
{
    [Fact]
    public void Default_Is_Valid_And_Converts_To_Success()
    {
        var errors = default(ValidationErrors);

        errors.IsValid.ShouldBeTrue();
        errors.Count.ShouldBe(0);
        errors.ToInvalid().ShouldBeNull();
        errors.ToResult().IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Builds_Input_Paths_From_Members_And_Indexes()
    {
        var errors = default(ValidationErrors);
        errors.Add("Root");
        errors.Enter("Lines");
        errors.EnterIndex(2);
        errors.AddAt("Quantity", ValidationCodes.Range, "1..100");
        errors.Enter("Price");
        errors.Add(ValidationCodes.Range);
        errors.CurrentPath.ShouldBe("Lines[2].Price");
        errors.Exit();
        errors.Exit();
        errors.Add(ValidationCodes.Count, "1..50");
        errors.Exit();

        errors.ToInvalid().ShouldBe(new Invalid(
            new FieldError("", "Root"),
            new FieldError("Lines[2].Quantity", "Range", "1..100"),
            new FieldError("Lines[2].Price", "Range"),
            new FieldError("Lines", "Count", "1..50")));
    }

    [Fact]
    public void Paths_Deeper_Than_The_Inline_Buffer_Still_Work()
    {
        var errors = default(ValidationErrors);
        for (var i = 0; i < 12; i++)
            errors.Enter("L" + i);
        errors.Add("Deep");
        for (var i = 0; i < 12; i++)
            errors.Exit();
        errors.Add("Top");

        errors.ToInvalid()!.Errors.Select(e => e.Field).ShouldBe(["L0.L1.L2.L3.L4.L5.L6.L7.L8.L9.L10.L11", ""]);
    }

    [Fact]
    public void Exit_Without_Enter_Throws()
    {
        var errors = default(ValidationErrors);
        Should.Throw<InvalidOperationException>(() => errors.Exit());
    }

    [Fact]
    public void Rejects_Empty_Members_And_Negative_Indexes()
    {
        var errors = default(ValidationErrors);
        Should.Throw<ArgumentException>(() => errors.Enter(""));
        Should.Throw<ArgumentOutOfRangeException>(() => errors.EnterIndex(-1));
        Should.Throw<ArgumentException>(() => errors.AddAt("", "Code"));
    }

    [Fact]
    public void Keeps_The_First_Hundred_Errors_And_Counts_All()
    {
        var errors = default(ValidationErrors);
        for (var i = 0; i < 99; i++)
            errors.Add("E" + i);
        errors.Stopped.ShouldBeFalse();
        for (var i = 99; i < 150; i++)
            errors.AddAt("Member", "E" + i);

        errors.Stopped.ShouldBeTrue();
        errors.Count.ShouldBe(150);
        errors.ToInvalid()!.Errors.Select(e => e.Code).ShouldBe(Enumerable.Range(0, 100).Select(i => "E" + i));
    }

    [Fact]
    public void A_Spent_Pattern_Budget_Refuses_The_Next_Value()
    {
        var slow = new Regex("^(a+)+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        var crafted = new string('a', 30) + "!";
        var errors = default(ValidationErrors);
        errors.Matches(slow, "aaa").ShouldBeTrue();
        errors.Matches(slow, null).ShouldBeFalse();
        for (var i = 0; i < 7; i++)
            errors.Matches(slow, crafted).ShouldBeFalse();

        errors.Matches(slow, "aaa").ShouldBeFalse();                                        // not run
        errors.PatternDetail.ShouldBe("Budget");

        errors.Stopped.ShouldBeFalse();                                                      // nothing refused the input yet: go on
        errors.Add(ValidationCodes.Pattern, errors.PatternDetail);
        errors.Stopped.ShouldBeTrue();
    }

    [Fact]
    public void The_Pattern_Budget_Grows_With_The_Matches_Until_Something_Is_Refused()
    {
        var slow = new Regex("^(a+)+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        var crafted = new string('a', 30) + "!";
        var errors = default(ValidationErrors);
        for (var i = 0; i < 1_000; i++)
            errors.Matches(slow, "aaa").ShouldBeTrue();
        for (var i = 0; i < 4; i++)
            errors.Matches(slow, crafted).ShouldBeFalse();                                   // 800 ms of 1.5 s, as many short waits of a valid list

        errors.Matches(slow, "aaa").ShouldBeTrue();
        errors.PatternDetail.ShouldBeNull();

        errors.Add(ValidationCodes.Pattern);                                                 // refused: a long list buys no more time
        errors.Matches(slow, "aaa").ShouldBeFalse();
        errors.Stopped.ShouldBeTrue();
    }

    [Fact]
    public void A_Longer_Timeout_Raises_The_Pattern_Budget()
    {
        var errors = default(ValidationErrors);
        errors.Matches(new Regex("^(a+)+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(600)), new string('a', 30) + "!").ShouldBeFalse();

        errors.Matches(new Regex("^a$", RegexOptions.CultureInvariant, TimeSpan.FromMinutes(1)), "a").ShouldBeTrue();
        errors.Matches(new Regex("^a$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)), "a").ShouldBeFalse();
    }
}
