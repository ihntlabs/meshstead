using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests;

public class SandboxPathTests
{
    [Theory]
    [InlineData("notes.txt", "notes.txt")]
    [InlineData("a/b/c.py", "a/b/c.py")]
    [InlineData("./a//b/", "a/b")]
    [InlineData("", ".")]
    [InlineData(null, ".")]
    [InlineData("a/./b", "a/b")]
    [InlineData("$(touch pwned).txt", "$(touch pwned).txt")]
    [InlineData("; rm -rf .", "; rm -rf .")]
    public void good_paths_are_normalized(string? path, string expected)
    {
        SandboxPath.TryNormalize(path, out var normalized, out var error).ShouldBeTrue(error);
        normalized.ShouldBe(expected);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/../../b")]
    [InlineData("a/..")]
    [InlineData("/etc/passwd")]
    [InlineData("~/x")]
    [InlineData("a\\b")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    [InlineData("-delete")]
    [InlineData("a/-rf")]
    [InlineData("--")]
    public void paths_that_leave_the_workspace_are_refused(string path)
    {
        SandboxPath.TryNormalize(path, out _, out var error).ShouldBeFalse();
        error.ShouldNotBeEmpty();
    }

    [Fact]
    public void an_overlong_path_is_refused()
    {
        SandboxPath.TryNormalize(new string('a', 513), out _, out var error).ShouldBeFalse();
        error.ShouldNotBeEmpty();
    }

    [Fact]
    public void an_overlong_segment_is_refused()
    {
        SandboxPath.TryNormalize(new string('a', 256), out _, out var error).ShouldBeFalse();
        error.ShouldNotBeEmpty();
    }
}
