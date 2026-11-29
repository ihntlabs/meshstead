using Docker.DotNet;
using Meshstead.TestSupport;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// What <c>Sandbox:Backend</c> makes the service build (read from its container, never started): <c>microvm</c> the microVM runner and
/// placement, with no engine client and no engine endpoint needed; anything else the container runner, as before; and a value that
/// is none of the three stops the start with a sentence.
/// </summary>
public sealed class BackendRegistrationTests
{
    private static string[] Args(params string[] more) =>
        [$"--Sandbox:Token={new string('t', SandboxSettings.MinTokenLength)}", .. SandboxEgressArgs.For(), .. more];

    [Fact]
    public void microvm_builds_the_microvm_runner_and_no_engine()
    {
        using var app = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=microvm", "--Sandbox:KvmGid=991"), (_, _) => Task.FromResult<string?>(null)).Build();

        app.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<Meshstead.Sandbox.MicroVm.MicroVmSandboxRunner>();
        app.Services.GetRequiredService<SandboxRunner>().ShouldBeSameAs(app.Services.GetRequiredService<ISandboxRunner>(), "the idle reaper's runner is another one");
        app.Services.GetRequiredService<IEgressPlacement>().ShouldBeOfType<Meshstead.Sandbox.MicroVm.VmEgressPlacement>();
        app.Services.GetService<IDockerClient>().ShouldBeNull("the microVM backend was given an engine client");
        Should.NotThrow(() => app.Services.GetRequiredService<IOptions<SandboxSettings>>().Value, "the microVM backend needs no engine endpoint");
    }

    [Theory]
    [InlineData("")]
    [InlineData("--Sandbox:Backend=containers")]
    [InlineData("--Sandbox:Backend=auto")]
    public void anything_else_builds_the_container_runner(string backend)
    {
        using var app = SandboxHost.CreateBuilder(Args([.. (backend.Length > 0 ? new[] { backend } : []), "--Sandbox:Endpoint=unix:///nowhere/podman.sock"])).Build();

        app.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<Meshstead.Sandbox.Containers.ContainerSandboxRunner>();
        app.Services.GetRequiredService<IEgressPlacement>().ShouldBeOfType<ContainerEgressPlacement>();
    }

    [Theory]
    [InlineData("--Sandbox:Backend=containers", "Sandbox:Endpoint is required")]
    [InlineData("--Sandbox:Backend=kata", "Sandbox:Backend must be auto, containers or microvm.")]
    public void a_setting_the_backend_cannot_use_stops_the_start(string settings, string sentence)
    {
        using var app = SandboxHost.CreateBuilder(Args(settings.Split('|'))).Build();
        Should.Throw<OptionsValidationException>(() => app.Services.GetRequiredService<IOptions<SandboxSettings>>().Value).Message.ShouldContain(sentence);
    }

    /// <summary>
    /// The container backend's settings, checked only with its registration: the egress folder may not be the Podman socket's folder, inside
    /// it, or hold it, as the service sees it or as the host does, and the host's path is a full one outside <c>/run</c>. The controls: a
    /// sibling whose name only starts like the Podman folder's, and a folder on the host that is kept.
    /// </summary>
    [Theory]
    [InlineData("a relative folder on the host", "Sandbox:EgressDirectoryOnHost must be a full path (it starts with /), not egress.")]
    [InlineData("a folder on the host under /run", ContainerSettingsCheck.HostDirectoryNotKept)]
    [InlineData("a folder on the host under /var/run", ContainerSettingsCheck.HostDirectoryNotKept)]
    [InlineData("the Podman folder", ContainerSettingsCheck.NestsWithPodman)]
    [InlineData("inside the Podman folder", ContainerSettingsCheck.NestsWithPodman)]
    [InlineData("holding the Podman folder", ContainerSettingsCheck.NestsWithPodman)]
    [InlineData("inside the Podman folder on the host", ContainerSettingsCheck.NestsWithPodman)]
    [InlineData("a sibling of the Podman folder (control)", null)]
    [InlineData("a kept folder on the host (control)", null)]
    public void the_container_backend_refuses_egress_folders_it_cannot_use(string row, string? expected)
    {
        var folder = SandboxEgressArgs.NewFolder();
        var (directory, onHost, endpoint, sharedOnHost) = row switch
        {
            "a relative folder on the host" => (folder, "egress", "unix:///nowhere/podman.sock", ""),
            "a folder on the host under /run" => (folder, "/run/user/1001/meshstead-egress", "unix:///nowhere/podman.sock", ""),
            "a folder on the host under /var/run" => (folder, "/var/run/user/1001/meshstead-egress", "unix:///nowhere/podman.sock", ""),
            "the Podman folder" => (folder, "", $"unix://{folder}/podman.sock", ""),
            "inside the Podman folder" => (Path.Join(folder, "egress"), "", $"unix://{folder}/podman.sock", ""),
            "holding the Podman folder" => (folder, "", $"unix://{folder}/podman/podman.sock", ""),
            "inside the Podman folder on the host" => (folder, "/srv/podman/egress", "unix:///nowhere/podman.sock", "/srv/podman"),
            "a sibling of the Podman folder (control)" => (folder, "", $"unix://{folder}-podman/podman.sock", ""),
            _ => (folder, "/srv/egress", "unix:///nowhere/podman.sock", ""),
        };
        var args = new[]
        {
            $"--Sandbox:Token={new string('t', SandboxSettings.MinTokenLength)}", "--Sandbox:Backend=containers", $"--Sandbox:Endpoint={endpoint}",
            $"--Sandbox:EgressDirectory={directory}", $"--Sandbox:EgressToken={SandboxEgressArgs.Token}", "--Sandbox:EgressCore=core:8091",
            $"--Sandbox:EgressDirectoryOnHost={onHost}", $"--Sandbox:SharedDirectoryOnHost={sharedOnHost}",
        };
        using var app = SandboxHost.CreateBuilder(args).Build();

        if (expected is null)
        {
            Should.NotThrow(() => app.Services.GetRequiredService<IOptions<SandboxSettings>>().Value, row);
            return;
        }
        Should.Throw<OptionsValidationException>(() => app.Services.GetRequiredService<IOptions<SandboxSettings>>().Value).Message.ShouldContain(expected, Case.Sensitive, row);
    }
}
