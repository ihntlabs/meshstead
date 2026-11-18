using Meshstead.Turns;

namespace Meshstead.Core.Tests;

/// <summary>A tool result may take a quarter of the model's window, at the 4 characters a token compaction counts with.</summary>
public class ResultCapTests
{
    [Theory]
    [InlineData(32_000, 32_000)]   // the assumed window: a quarter of 32,000 tokens is 8,000 tokens, 32,000 characters
    [InlineData(16_000, 16_000)]
    [InlineData(262_144, 262_144)] // large windows are bounded by the tools module's own 64,000, not here
    [InlineData(8_000, 8_000)]
    public void a_quarter_of_the_window_in_characters(long window, int expected) => ResultCap.For(window).ShouldBe(expected);

    [Theory]
    [InlineData(1_000)]
    [InlineData(0)]
    [InlineData(-5)]
    public void a_tiny_or_unreported_window_never_cuts_below_the_floor(long window)
    {
        ResultCap.For(window).ShouldBe(ResultCap.Floor);
        ResultCap.Floor.ShouldBe(4_000);
    }

    [Fact]
    public void the_share_is_a_quarter_by_the_compaction_estimate()
    {
        // 4 characters a token (CompactionPolicy.Estimate): a result of the cap is a quarter of the window's tokens, never more.
        foreach (var window in new long[] { 16_000, 32_000, 128_000 })
            CompactionPolicy.Estimate(new string('x', ResultCap.For(window))).ShouldBeLessThanOrEqualTo((int)(window / 4));
    }
}
