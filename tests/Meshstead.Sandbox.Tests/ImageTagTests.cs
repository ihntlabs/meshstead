using System.Text.RegularExpressions;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// The runtime image's test tag is a hash of the build context, so worktrees with the same context share one image and
/// worktrees with different contexts never replace each other's. No container is involved.
/// </summary>
public sealed class ImageTagTests : IDisposable
{
    private readonly List<string> _folders = [];

    public void Dispose()
    {
        foreach (var folder in _folders) Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void the_tag_names_the_repository_and_twelve_hex_digits()
    {
        Regex.IsMatch(SandboxImageBuild.Tag(Context("a", "b")), "^localhost/meshstead-sandbox-runtime:test-[0-9a-f]{12}$").ShouldBeTrue();
        PodmanFixture.Image.ShouldBe(SandboxImageBuild.Tag(Path.Combine(PodmanFixture.RepoRoot(), "deploy")));
    }

    [Fact]
    public void the_same_context_gets_the_same_tag_in_any_order()
    {
        var one = new Dictionary<string, byte[]> { ["Dockerfile"] = [1, 2], ["script.py"] = [3] };
        var two = new Dictionary<string, byte[]> { ["script.py"] = [3], ["Dockerfile"] = [1, 2] };
        SandboxImageBuild.Tag(one).ShouldBe(SandboxImageBuild.Tag(two));
    }

    [Fact]
    public void different_contexts_get_different_tags()
    {
        var tags = new[]
        {
            SandboxImageBuild.Tag(Context("FROM a", "print(1)")),
            SandboxImageBuild.Tag(Context("FROM b", "print(1)")), // another Dockerfile
            SandboxImageBuild.Tag(Context("FROM a", "print(2)")), // another script
            SandboxImageBuild.Tag(new Dictionary<string, byte[]> { ["Dockerfile"] = "FROM a"u8.ToArray() }), // a file fewer
            SandboxImageBuild.Tag(new Dictionary<string, byte[]> { ["Dockerfile"] = "FROM a"u8.ToArray(), ["script.py"] = "print(1)"u8.ToArray(), ["more"] = [] }), // a file more
            SandboxImageBuild.Tag(new Dictionary<string, byte[]> { ["Dockerfile"] = "FROM a"u8.ToArray(), ["renamed.py"] = "print(1)"u8.ToArray() }), // a name
        };
        tags.Distinct().Count().ShouldBe(tags.Length);
    }

    [Fact]
    public void bytes_moved_between_a_name_and_a_content_change_the_tag()
    {
        SandboxImageBuild.Tag(new Dictionary<string, byte[]> { ["a"] = "bc"u8.ToArray() })
            .ShouldNotBe(SandboxImageBuild.Tag(new Dictionary<string, byte[]> { ["ab"] = "c"u8.ToArray() }));
        SandboxImageBuild.Tag(new Dictionary<string, byte[]> { ["a"] = "x"u8.ToArray(), ["b"] = "y"u8.ToArray() })
            .ShouldNotBe(SandboxImageBuild.Tag(new Dictionary<string, byte[]> { ["a"] = "xb"u8.ToArray(), ["y"] = []}));
    }

    [Fact]
    public void every_file_of_the_real_build_context_is_in_the_tag()
    {
        var deploy = Path.Combine(PodmanFixture.RepoRoot(), "deploy");
        var copy = NewFolder();
        foreach (var file in SandboxImageBuild.ContextFiles) File.Copy(Path.Combine(deploy, file), Path.Combine(copy, file));
        var baseline = SandboxImageBuild.Tag(copy);
        // A copy of the same context: the same tag (what two worktrees share).
        baseline.ShouldBe(SandboxImageBuild.Tag(deploy));

        // The forwarder script and the Dockerfile are both in the context the build tars; each one changes the tag.
        SandboxImageBuild.ContextFiles.ShouldContain("egress-forwarder.py");
        foreach (var file in SandboxImageBuild.ContextFiles)
        {
            var path = Path.Combine(copy, file);
            var original = File.ReadAllBytes(path);
            File.WriteAllBytes(path, [.. original, .. "\n# changed\n"u8.ToArray()]);
            SandboxImageBuild.Tag(copy).ShouldNotBe(baseline, file);
            File.WriteAllBytes(path, original);
            SandboxImageBuild.Tag(copy).ShouldBe(baseline, file);
        }
    }

    private static Dictionary<string, byte[]> Context(string dockerfile, string script) => new()
    {
        ["Dockerfile"] = System.Text.Encoding.UTF8.GetBytes(dockerfile),
        ["script.py"] = System.Text.Encoding.UTF8.GetBytes(script),
    };

    private string NewFolder()
    {
        var folder = Path.Join(Path.GetTempPath(), "mstest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        _folders.Add(folder);
        return folder;
    }
}
