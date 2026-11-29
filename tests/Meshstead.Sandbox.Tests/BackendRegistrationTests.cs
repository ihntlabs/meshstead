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

    [Fact]
    public void containers_builds_the_container_runner()
    {
        using var app = SandboxHost.CreateBuilder(Args("--Sandbox:Backend=containers", "--Sandbox:Endpoint=unix:///nowhere/podman.sock")).Build();

        app.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<Meshstead.Sandbox.Containers.ContainerSandboxRunner>();
        app.Services.GetRequiredService<IEgressPlacement>().ShouldBeOfType<ContainerEgressPlacement>();
    }

    /// <summary>
    /// <c>auto</c> (the default) on a host that does not give the sandbox <c>/dev/kvm</c>: the runner that runs nothing, a placement that
    /// makes no socket, and no engine, idle reaper or backup scheduler.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("--Sandbox:Backend=auto")]
    public void no_kvm_builds_no_backend(string backend)
    {
        using var app = SandboxHost.CreateBuilder(Args([.. (backend.Length > 0 ? new[] { backend } : []), "--Sandbox:KvmDevice=/nowhere/kvm"])).Build();

        app.Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<NoBackendRunner>();
        app.Services.GetRequiredService<IEgressPlacement>().ShouldBeOfType<NoEgressPlacement>();
        app.Services.GetService<IDockerClient>().ShouldBeNull("no backend was given an engine client");
        app.Services.GetService<SandboxRunner>().ShouldBeNull();
        app.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Select(h => h.GetType().Name).ShouldNotContain(n => n == nameof(IdleReaper) || n == "BackupScheduler");
        Should.NotThrow(() => app.Services.GetRequiredService<IOptions<SandboxSettings>>().Value, "no backend needs no engine endpoint");
    }

    /// <summary>
    /// The microVM service's egress-folder warning (on <c>/status</c>) names the folder as the host sees it, as the operator must fix it
    /// there: <c>Sandbox:EgressDirectoryOnHost</c> (Compose sets it), not the path inside the service's container.
    /// </summary>
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void the_microvm_egress_folder_warning_names_the_host_folder()
    {
        var folder = SandboxEgressArgs.NewFolder();
        File.SetUnixFileMode(folder, (UnixFileMode)Convert.ToInt32("755", 8));
        string[] args =
        [
            $"--Sandbox:Token={new string('t', SandboxSettings.MinTokenLength)}", "--Sandbox:Backend=microvm", "--Sandbox:KvmGid=991",
            $"--Sandbox:EgressDirectory={folder}", "--Sandbox:EgressDirectoryOnHost=/srv/egress", $"--Sandbox:EgressToken={SandboxEgressArgs.Token}", "--Sandbox:EgressCore=core:8091",
        ];
        using var app = SandboxHost.CreateBuilder(args, (_, _) => Task.FromResult<string?>(null)).Build();

        var warnings = app.Services.GetRequiredService<EgressSockets>().Warnings();

        warnings.ShouldHaveSingleItem().ShouldStartWith("The workspace network folder /srv/egress should belong to the sandbox user and be mode 0700; ");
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
    /// it, or hold it, as the service sees it or as the host does. The controls: a sibling whose name only starts like the Podman folder's,
    /// and a folder on the host that is kept.
    /// </summary>
    [Theory]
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
