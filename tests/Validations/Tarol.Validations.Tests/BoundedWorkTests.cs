using Tarol.Options;
using Tarol.Results;

namespace Tarol.Validations.Tests;

/// <summary>What one run may cost: a failed [Count] ends the list, the errors and the time of the patterns are bounded.</summary>
public class BoundedWorkTests
{
    // backtracks exponentially: every match below runs into its 100 ms timeout
    private static readonly string Crafted = new string('a', 28) + "!";

#pragma warning disable TVAL006 // invalid fixtures on purpose: the constructor trusts, Validate must catch it
    private static Slow[] Slows(int count) => [.. Enumerable.Repeat(new Slow(Crafted), count)];

    [Fact]
    public void A_List_With_Too_Many_Elements_Is_Refused_Without_Looking_At_Them()
        => new Tagged(new Slow("ok"), Slows(4)).Validated().ShouldBe(Invalid.Field("Tags", "Count", "..3"));

    [Fact]
    public void The_Elements_Of_A_List_With_An_Allowed_Count_Are_Still_Checked()
        => new Tagged(new Slow("ok"), Slows(1)).Validated().ShouldBe(Invalid.Field("Tags[0]", "Pattern"));

    [Fact]
    public void The_Patterns_Of_One_Input_Share_A_Budget_Of_Time()
    {
        // 50 timeouts of 100 ms were 5 s; now five spend the budget, the sixth value is refused unmatched and the list ends
        var invalid = new Unlimited(Slows(50), Option.None).Validated().ShouldBeInvalid();

        invalid.Errors.Count.ShouldBeInRange(1, 6);
        invalid.Errors.ShouldAllBe(static e => e.Code == "Pattern");
    }

    [Fact]
    public void A_List_Stops_At_A_Hundred_Errors()
    {
        var invalid = new Unlimited([], new Notes(new string[12_000])).Validated().ShouldBeInvalid();

        invalid.Errors.Count.ShouldBe(100);
        invalid.Errors[^1].Field.ShouldBe("Notes.Texts[99]");
    }

    [Fact]
    public void Length_Is_Checked_Before_The_Pattern_In_Any_Order()
        => Backwards.Create(Crafted).ShouldBe(Invalid.Field("", "Length", "..10"));
#pragma warning restore TVAL006
}

public readonly partial record struct Slow([Pattern(@"^(\w+\s?)*$")] string Value);
public readonly partial record struct Backwards([Pattern(@"^(\w+\s?)*$"), Length(Max = 10)] string Value);
public sealed partial record Tagged(Slow First, [Count(0, 3)] IReadOnlyList<Slow> Tags) : IValidatable;
public sealed partial record Notes(IReadOnlyList<string> Texts) : IValidatable;
public sealed partial record Unlimited(IReadOnlyList<Slow> Tags, Option<Notes> Notes) : IValidatable;

internal static class Invalids
{
    public static Invalid ShouldBeInvalid<T>(this Result<T> result)
        where T : notnull
        => result.TryGetValue(out Violation? violation) ? violation.ShouldBeOfType<Invalid>() : throw new ShouldAssertException("the input is valid");
}
