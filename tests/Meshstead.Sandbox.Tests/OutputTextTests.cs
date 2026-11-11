using System.Text;

namespace Meshstead.Sandbox.Tests;

public class OutputTextTests
{
    [Fact]
    public void utf8_is_decoded_as_it_is()
    {
        OutputText.Decode("héllo ✓ 𝄞"u8, cut: false).ShouldBe("héllo ✓ 𝄞");
    }

    [Fact]
    public void nuls_are_kept()
    {
        // The API's listing splits on NUL, and a NUL is how it tells a binary file.
        OutputText.Decode("a\0b\0"u8, cut: false).ShouldBe("a\0b\0");
    }

    [Fact]
    public void invalid_utf8_is_replaced_not_thrown()
    {
        OutputText.Decode([0x61, 0xFF, 0x62, 0xC3, 0x28], cut: false).ShouldBe("a�b�(");
    }

    [Fact]
    public void a_character_split_by_the_cut_is_dropped_not_reported_as_damage()
    {
        var bytes = Encoding.UTF8.GetBytes("ab€");   // € is three bytes
        OutputText.Decode(bytes.AsSpan(0, 4), cut: true).ShouldBe("ab");
        OutputText.Decode(bytes.AsSpan(0, 3), cut: true).ShouldBe("ab");
        // Control: the same bytes when nothing was cut are a damaged ending, and say so.
        OutputText.Decode(bytes.AsSpan(0, 4), cut: false).ShouldBe("ab�");
        // And a whole character at the end of a cut is kept.
        OutputText.Decode(bytes, cut: true).ShouldBe("ab€");
    }

    [Fact]
    public void invalid_bytes_before_the_cut_are_still_reported()
    {
        OutputText.Decode([0xFF, 0x61, 0xE2, 0x82], cut: true).ShouldBe("�a");
        OutputText.Decode([0x61, 0xFF], cut: true).ShouldBe("a�");   // 0xFF can begin no character: not a split one
    }

    [Fact]
    public void empty_is_empty()
    {
        OutputText.Decode([], cut: true).ShouldBe("");
    }
}
