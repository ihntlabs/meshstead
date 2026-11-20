using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Containers;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox;

/// <summary>
/// The runner (<see cref="SandboxRunner"/>) on the container backend (<see cref="PodmanBackend"/>), under the name and with the members it
/// had before the backend seam: a shim, so the registration and the tests are unchanged until the renames. Its startup checks (as a
/// hosted service, <see cref="ContainersDoctor"/>) refuse any engine but rootless Podman that can apply the memory and pids limits; then
/// it makes the seal, the backend, the workspace machines and the checkpoints. Temporary: the renames delete it.
/// </summary>
sealed class PodmanSandboxRunner(
    IDockerClient docker,
    IOptions<SandboxSettings> options,
    IEngineInfo engine,
    EgressSockets egress,
    IRunnerDelays delays,
    TimeProvider time,
    ILogger<PodmanSandboxRunner> log) : SandboxRunner(options, delays, time, log), IHostedService
{
    /// <summary>See <see cref="PodmanBackend.ForwarderLabel"/>.</summary>
    public const string ForwarderLabel = PodmanBackend.ForwarderLabel;

    public static string NoForwarder(string image) => PodmanBackend.NoForwarder(image);

    /// <summary>See <see cref="PodmanBackend.MemoryEvents"/>.</summary>
    internal const string MemoryEvents = PodmanBackend.MemoryEvents;

    /// <summary>See <see cref="PodmanBackend.ContainersLabel"/>.</summary>
    public const string ContainersLabel = PodmanBackend.ContainersLabel;

    /// <summary>See <see cref="PodmanBackend.ImageWarnings"/>.</summary>
    internal static IReadOnlyList<string> ImageWarnings(string image, ImageInspectResponse inspect) => PodmanBackend.ImageWarnings(image, inspect);

    private SealFlags? _seal;
    private PodmanBackend? _backend;
    private WorkspaceContainers? _containers;

    internal SealFlags Seal => _seal ?? throw new InvalidOperationException("The sandbox runner has not started.");
    internal WorkspaceContainers Containers => _containers ?? throw new InvalidOperationException("The sandbox runner has not started.");
    /// <summary>The container lifecycle the workspaces' machines go through.</summary>
    internal PodmanBackend Backend => _backend ?? throw new InvalidOperationException("The sandbox runner has not started.");
    /// <summary>The workspaces' network sockets (the tests look at them).</summary>
    internal EgressSockets Egress => egress;

    /// <summary>The startup checks (<see cref="ContainersDoctor"/>). Each failure stops the host with a message that names the fix.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        var check = await new ContainersDoctor(engine, Settings, log).CheckAsync(ct);
        var placement = egress.Placement as ContainerEgressPlacement
            ?? throw new InvalidOperationException("The workspaces' network sockets are not placed for containers.");
        _seal = new SealFlags(Settings, check.CpuLimit, check.Profile, placement);
        _backend = new PodmanBackend(docker, Settings, _seal, placement, Delays, Time, log);
        _containers = new WorkspaceContainers(_backend, Settings, egress, Delays, Time, log);
        Started(_backend, _containers, new Checkpoints(Settings, _backend.Workspaces, _containers, Delays, Time, log), check.Warnings);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
