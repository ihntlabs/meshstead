using Meshstead.Artifacts;

namespace Meshstead.Core.Tests.Artifacts;

public class ArtifactTitleTests
{
    [Fact]
    public void a_title_cannot_carry_control_or_hidden_characters()
    {
        var crlf = ArtifactTitles.Clean("a\r\nSet-Cookie: x", "f.txt");
        crlf.ShouldNotContain('\r');
        crlf.ShouldNotContain('\n');
        crlf.ShouldBe("aSet-Cookie: x");

        ArtifactTitles.Clean("x\u202Egnp.exe", "f.txt").ShouldNotContain('\u202E');
        ArtifactTitles.Clean("x\u202Egnp.exe", "f.txt").ShouldBe("xgnp.exe");

        // C1 controls and each of the hidden ranges.
        foreach (var c in new[] { '\u0085', '\u009F', '\u200B', '\u200F', '\u202A', '\u202D', '\u2060', '\u2064', '\u2066', '\u2069', '\u2028', '\u2029', '\uFEFF', '\0', '\u007F' })
        {
            ArtifactTitles.Clean($"a{c}b", "f.txt").ShouldBe("ab", $"U+{(int)c:X4}");
        }
    }

    [Fact]
    public void slashes_become_dashes()
    {
        ArtifactTitles.Clean("../etc/passwd", "f.txt").ShouldBe("..-etc-passwd");
        ArtifactTitles.Clean(@"a\b/c", "f.txt").ShouldBe("a-b-c");
    }

    [Fact]
    public void a_blank_title_falls_back_to_the_file_name()
    {
        ArtifactTitles.Clean(null, "plot.png").ShouldBe("plot.png");
        ArtifactTitles.Clean("   ", "plot.png").ShouldBe("plot.png");
        ArtifactTitles.Clean("\u200B\u202E", "plot.png").ShouldBe("plot.png");
        ArtifactTitles.Clean("", "a\r\nb/c.png").ShouldBe("ab-c.png");
        ArtifactTitles.Clean(null, "").ShouldBe("file");
        ArtifactTitles.Clean(null, " \u200B ").ShouldBe("file");
    }

    [Fact]
    public void a_title_is_cut_at_120_without_splitting_a_surrogate_pair()
    {
        ArtifactTitles.Clean(new string('a', 300), "f").Length.ShouldBe(120);
        ArtifactTitles.Clean(new string('a', 120), "f").Length.ShouldBe(120);

        // The emoji is two chars, and the cut at 120 falls between them: it is left out whole.
        var title = new string('a', 119) + "\U0001F600" + "tail";
        var clean = ArtifactTitles.Clean(title, "f");
        clean.ShouldBe(new string('a', 119));
        char.IsHighSurrogate(clean[^1]).ShouldBeFalse();
    }

    [Fact]
    public void a_title_never_ends_in_whitespace_after_the_cut()
    {
        // A space falls at the cut: 119 letters, a space, then more text.
        var clean = ArtifactTitles.Clean(new string('a', 119) + " b" + new string('c', 50), "f");
        clean.ShouldBe(new string('a', 119));
        clean.ShouldNotEndWith(" ");

        // Whitespace that is already inside a short title is kept in the middle.
        ArtifactTitles.Clean("  a b  ", "f").ShouldBe("a b");
    }
}
