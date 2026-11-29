using Meshstead.TestSupport;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// <c>deploy/compose.containers.yaml</c>, the frozen opt-in for the Podman backend: it adds the rootless Podman socket's folder and the
/// settings that name it to the default file's sandbox, and nothing else. Files read as written, except the one row that has Compose
/// merge it onto the default (skipped where Docker is not installed).
/// </summary>
public sealed class ContainersComposeTests
{
    private const string PodmanDirSource = "${MESHSTEAD_PODMAN_DIR:?set MESHSTEAD_PODMAN_DIR in .env}";
    private static readonly string Deploy = Path.Combine(RepoRoot(), "deploy");
    private readonly ComposeFile _compose = ComposeFile.Load(Path.Combine(Deploy, "compose.containers.yaml"));

    [Fact]
    public void the_containers_file_holds_the_podman_mount_and_its_settings_only()
    {
        _compose.ServiceNames.ShouldBe(["sandbox"]);
        _compose.Service("sandbox").Children.Keys.Select(k => k.ToString()).ShouldBe(["user", "volumes", "environment"], ignoreOrder: true);
        ComposeFile.IsRoot(_compose.Scalar("sandbox", "user")!).ShouldBeFalse();
        // Writable (the service writes its seccomp profile there), long form (a missing folder fails the start).
        _compose.Mounts("sandbox").ShouldBe([new ComposeFile.Mount(PodmanDirSource, "/run/podman", CreatesHostPath: false, ReadOnly: false)]);
        _compose.Environment("sandbox").ShouldBe(new Dictionary<string, string>
        {
            ["Sandbox__Backend"] = "containers",
            ["Sandbox__Endpoint"] = "unix:///run/podman/podman.sock",
            ["Sandbox__SharedDirectory"] = "/run/podman",
            // The mount's own source, so the two cannot disagree.
            ["Sandbox__SharedDirectoryOnHost"] = PodmanDirSource,
        });
        File.ReadLines(Path.Combine(Deploy, "compose.containers.yaml")).Take(3).ShouldContain(l => l.Contains("frozen", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void merged_onto_the_default_the_sandbox_gets_the_podman_folder_beside_its_own_and_runs_containers()
    {
        Assert.SkipUnless(ComposeConfig.Available, "docker compose is not installed.");
        var sandbox = ComposeConfig.Render(Deploy, ["compose.yaml", "compose.containers.yaml"]).GetProperty("services").GetProperty("sandbox");
        sandbox.GetProperty("user").GetString().ShouldBe("1002:1002");
        sandbox.GetProperty("environment").GetProperty("Sandbox__Backend").GetString().ShouldBe("containers");
        sandbox.GetProperty("environment").GetProperty("Sandbox__EgressDirectoryOnHost").GetString().ShouldBe("/var/lib/meshstead/sandbox");
        sandbox.GetProperty("volumes").EnumerateArray().Select(v => v.GetProperty("target").GetString())
            .ShouldBe(["/run/meshstead-egress", "/etc/localtime", "/run/podman"], ignoreOrder: true);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
