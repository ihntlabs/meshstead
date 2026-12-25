using Meshstead.Secrets;

namespace Meshstead.Core.Tests.Secrets;

public class InvisibleUnicodeTests
{
    [Fact]
    public void collapses_zero_width_split_secret_so_answer_text_masks_it()
    {
        const string split = "token=s\u200Bk-\u200Cproj-\u200D1234567890abcdefghijklmnop\u2060123456";
        var sanitized = InvisibleUnicode.Sanitize(split);

        sanitized.ShouldBe("token=sk-proj-1234567890abcdefghijklmnop123456");
        var cleaned = AnswerText.Clean(sanitized, HeldSecrets.Of([]), out _, out var masked);
        masked.ShouldBeGreaterThan(0);
        cleaned.ShouldNotContain("1234567890abcdefghijklmnop");
    }

    [Fact]
    public void strips_plane_14_tag_runes_and_variation_selectors_supplement()
    {
        const string input = "hello\U000E0001\U000E0041\U000E007F\U000E0100\U000E01EF world";

        InvisibleUnicode.ContainsInvisible(input).ShouldBeTrue();
        InvisibleUnicode.Sanitize(input).ShouldBe("hello world");
    }

    [Fact]
    public void strips_bidi_overrides_isolates_and_direction_marks()
    {
        const string input = "a\u200Eb\u200Fc\u202Ad\u202Be\u202Cf\u202Dg\u202Eh\u2066i\u2067j\u2068k\u2069l";

        InvisibleUnicode.ContainsInvisible(input).ShouldBeTrue();
        InvisibleUnicode.Sanitize(input).ShouldBe("abcdefghijkl");
    }

    [Theory]
    [InlineData("\u180B")]
    [InlineData("\u180C")]
    [InlineData("\u180D")]
    [InlineData("\u180E")]
    [InlineData("\u180F")]
    [InlineData("\u115F")]
    [InlineData("\u1160")]
    [InlineData("\u3164")]
    [InlineData("\uFFA0")]
    [InlineData("\uFEFF")]
    [InlineData("\u00AD")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    public void strips_mongolian_fvs_hangul_fillers_format_and_separators(string hidden)
    {
        var input = $"pre{hidden}post";

        InvisibleUnicode.ContainsInvisible(input).ShouldBeTrue();
        InvisibleUnicode.Sanitize(input).ShouldBe("prepost");
    }

    [Theory]
    [InlineData("\u0000")]
    [InlineData("\u0007")]
    [InlineData("\u0008")]
    [InlineData("\u001B")]
    [InlineData("\u007F")]
    [InlineData("\u0080")]
    [InlineData("\u009F")]
    public void strips_c0_and_c1_controls(string control)
    {
        var input = $"a{control}b";

        InvisibleUnicode.ContainsInvisible(input).ShouldBeTrue();
        InvisibleUnicode.Sanitize(input).ShouldBe("ab");
    }

    [Fact]
    public void preserves_tabs_newlines_carriage_returns_and_surrogate_pair_emojis()
    {
        const string input = "line1\tindented\r\nline2 😀 🚀 🇺🇸 café 日本語";

        InvisibleUnicode.ContainsInvisible(input).ShouldBeFalse();
        var result = InvisibleUnicode.Sanitize(input);
        result.ShouldBeSameAs(input);
    }

    [Fact]
    public void strips_invisible_runes_adjacent_to_surrogate_pair_emojis_without_corrupting_pairs()
    {
        const string input = "😀\U000E0041\u200B🚀\u202E🇺🇸\u3164!";

        InvisibleUnicode.Sanitize(input).ShouldBe("😀🚀🇺🇸!");
    }

    [Fact]
    public void empty_string_is_safe_and_clean()
    {
        InvisibleUnicode.ContainsInvisible(string.Empty).ShouldBeFalse();
        InvisibleUnicode.Sanitize(string.Empty).ShouldBeEmpty();
    }
}
