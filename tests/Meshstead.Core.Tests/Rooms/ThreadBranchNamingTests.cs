using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Rooms;

public class ThreadBranchNamingTests
{
    [Theory]
    [InlineData(null, "Branched conversation")]
    [InlineData("", "Branched conversation")]
    [InlineData("   ", "Branched conversation")]
    [InlineData("New conversation", "Branched conversation")]
    [InlineData("new conversation", "Branched conversation")]
    [InlineData("Release notes", "Release notes (branch)")]
    [InlineData("Release notes (branch)", "Release notes (branch)")]
    [InlineData("  Release notes (BRANCH)  ", "Release notes (branch)")]
    [InlineData(" (branch) ", "Branched conversation")]
    public void default_title_handles_empty_default_and_existing_suffix(string? input, string expected)
    {
        ThreadBranchNaming.DefaultTitleFor(input).ShouldBe(expected);
    }

    [Fact]
    public void default_title_never_splits_utf16_surrogate_pair()
    {
        // "abc" (3) + "😀" (2 UTF-16 chars) + "def" (3) = 8 chars
        var source = "abc\U0001F600def";
        // maxLength = 4 + 9 (" (branch)".Length) = 13 -> base budget = 4, which lands inside "😀"
        var result = ThreadBranchNaming.DefaultTitleFor(source, maxLength: 13);

        result.ShouldBe("abc (branch)");
        result.Length.ShouldBeLessThanOrEqualTo(13);
        System.Text.Rune.TryGetRuneAt(result, 0, out _).ShouldBeTrue();
        result.Any(char.IsSurrogate).ShouldBeFalse();
    }

    [Fact]
    public void default_title_handles_tight_max_lengths()
    {
        ThreadBranchNaming.DefaultTitleFor("Hello", maxLength: 0).ShouldBe("");
        ThreadBranchNaming.DefaultTitleFor("Hello", maxLength: 5).ShouldBe("(bran");
        ThreadBranchNaming.DefaultTitleFor("New conversation", maxLength: 8).ShouldBe("Branched");
    }
}
