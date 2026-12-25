namespace Tarol.Persistence.Tests;

public sealed class FailureReasonTests
{
    [Theory]
    [InlineData("Conflict Bid.TooLow: 100 \U0001F600\r\n\tat line 2", "Conflict Bid.TooLow: 100 \U0001F600\r\n\tat line 2")]
    [InlineData("a\0b", "a\uFFFDb")]
    [InlineData("\u001b[2Jx\u0085", "\uFFFD[2Jx\uFFFD")]
    [InlineData("", "")]
    public void Characters_a_store_cannot_keep_are_replaced(string reason, string kept) => FailureReason.Storable(reason).ShouldBe(kept);

    [Fact]
    public void Halves_of_surrogate_pairs_are_replaced_and_whole_pairs_kept()
    {
        FailureReason.Storable("\uD83D").ShouldBe("\uFFFD");
        FailureReason.Storable("\uDE00x").ShouldBe("\uFFFDx");
        FailureReason.Storable("\uD83D\uD83D\uDE00").ShouldBe("\uFFFD\uD83D\uDE00");
    }

    [Fact]
    public void A_clean_reason_is_the_same_string_and_a_long_one_is_cut_without_half_a_pair()
    {
        var full = new string('x', FailureReason.MaxLength);
        FailureReason.Storable(full).ShouldBeSameAs(full);

        var cut = FailureReason.Storable(new string('x', FailureReason.MaxLength - 2) + "\U0001F600 and more");
        cut.Length.ShouldBe(FailureReason.MaxLength);
        cut.ShouldEndWith("x\uFFFD…");
    }
}
