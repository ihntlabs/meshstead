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
    public void every_file_of_the_real_build_context_is_in_the_tag()
    {
        var deploy = Path.Combine(PodmanFixture.RepoRoot(), "deploy");
        var files = SandboxImageBuild.ContextFiles(deploy);
        var copy = NewFolder();
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(copy, file))!);
            File.Copy(Path.Combine(deploy, file), Path.Combine(copy, file));
        }
        var baseline = SandboxImageBuild.Tag(copy);
        // A copy of the same context: the same tag (what two worktrees share).
        baseline.ShouldBe(SandboxImageBuild.Tag(deploy));

        // The Dockerfile, the forwarder script and every file the image copies in from deploy/workspace are in the context the
        // build tars (every one the folder holds, so a file left out of the hash would be left out of the build too); each one changes the tag.
        files.ShouldContain("egress-forwarder.py");
        var workspace = Directory.GetFiles(Path.Combine(deploy, "workspace"), "*", SearchOption.AllDirectories)
            .Select(f => "workspace/" + Path.GetRelativePath(Path.Combine(deploy, "workspace"), f).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal);
        files.Skip(2).Take(workspace.Count()).ShouldBe(workspace);
        // Then the microVM guest kit's scripts, which the image copies in from deploy/vm (the folder's other files are host scripts).
        files.Skip(2 + workspace.Count()).ShouldBe(["vm/guest-init", "vm/guest-sleep", "vm/guest-busy"]);
        files.Count.ShouldBe(2 + workspace.Count() + 3);
        // A file in a subfolder is in the context too (the machine's container settings).
        files.ShouldContain("workspace/containers/containers.conf");
        files.Count(f => f.StartsWith("workspace/", StringComparison.Ordinal)).ShouldBeGreaterThan(5);
        foreach (var file in files)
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
