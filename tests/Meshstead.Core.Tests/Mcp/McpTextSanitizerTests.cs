using Meshstead.Mcp;

namespace Meshstead.Core.Tests.Mcp;

public class McpTextSanitizerTests
{
    [Fact]
    public void clean_text_returns_same_reference_with_zero_stripped()
    {
        const string input = "Hello, world!\tLine 1\nLine 2\r\nCafé 🚀 日本語";
        var result = McpTextSanitizer.Sanitize(input, out var stripped);
        stripped.ShouldBe(0);
        ReferenceEquals(input, result).ShouldBeTrue();
    }

    [Fact]
    public void null_or_empty_returns_empty()
    {
        McpTextSanitizer.Sanitize(null, out var nullCount).ShouldBe("");
        nullCount.ShouldBe(0);
        McpTextSanitizer.Sanitize("", out var emptyCount).ShouldBe("");
        emptyCount.ShouldBe(0);
    }

    [Fact]
    public void strips_unicode_tags_bidi_zero_width_variation_supplement_and_controls()
    {
        // Unicode tag block ASCII smuggling: "hidden" encoded as U+E0068..U+E006E
        var tagSmuggled = char.ConvertFromUtf32(0xE0068) + char.ConvertFromUtf32(0xE0069);
        // Variation Selectors Supplement: U+E0100
        var varSup = char.ConvertFromUtf32(0xE0100);
        var dirty = $"Safe\u200B \u202Etxt\u2066{tagSmuggled}{varSup}\uFEFF\u00AD\u0000\u0007\u0085!";

        var clean = McpTextSanitizer.Sanitize(dirty, out var stripped);
        clean.ShouldBe("Safe txt!");
        stripped.ShouldBe(11);
    }

    [Fact]
    public void normalizes_unicode_line_and_paragraph_separators_to_newline()
    {
        const string input = "first\u2028second\u2029third";
        var clean = McpTextSanitizer.Sanitize(input, out var stripped);
        clean.ShouldBe("first\nsecond\nthird");
        stripped.ShouldBe(2);
    }
}
