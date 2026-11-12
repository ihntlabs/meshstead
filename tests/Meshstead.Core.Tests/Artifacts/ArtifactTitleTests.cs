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

        ArtifactTitles.Clean("x‮gnp.exe", "f.txt").ShouldNotContain('‮');
        ArtifactTitles.Clean("x‮gnp.exe", "f.txt").ShouldBe("xgnp.exe");

        // C1 controls and each of the hidden ranges.
        foreach (var c in new[] { '\u0085', '\u009F', '​', '‏', '‪', '‭', '⁠', '⁤', '⁦', '⁩', '﻿', '\0', '\u007F' })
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
        ArtifactTitles.Clean("​‮", "plot.png").ShouldBe("plot.png");
        ArtifactTitles.Clean("", "a\r\nb/c.png").ShouldBe("ab-c.png");
        ArtifactTitles.Clean(null, "").ShouldBe("file");
        ArtifactTitles.Clean(null, " ​ ").ShouldBe("file");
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
}
