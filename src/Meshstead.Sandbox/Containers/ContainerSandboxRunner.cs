using Docker.DotNet;
using Meshstead.Sandbox.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Containers;

/// <summary>
/// The runner (<see cref="SandboxRunner"/>) on the container backend (<see cref="PodmanBackend"/>). Its startup checks (as a hosted
/// service, <see cref="ContainersDoctor"/>) refuse any engine but rootless Podman that can apply the memory and pids limits; then it
/// makes the seal, the backend, the workspace machines and the checkpoints.
/// </summary>
sealed class ContainerSandboxRunner(
    IDockerClient docker,
    IOptions<SandboxSettings> options,
    IOptions<ContainerSettings> container,
    IEngineInfo engine,
    EgressSockets egress,
    IRunnerDelays delays,
    TimeProvider time,
    ILogger<ContainerSandboxRunner> log,
    BackendChoice? choice = null) : SandboxRunner(options, delays, time, log, choice), IHostedService
{
    private SealFlags? _seal;

    internal SealFlags Seal => _seal ?? throw new InvalidOperationException("The sandbox runner has not started.");
    /// <summary>The workspaces' network sockets (the tests look at them).</summary>
    internal EgressSockets Egress => egress;
    /// <summary>Where those sockets are for containers; <see cref="ContainerEgressPlacement.HostFolder"/> is the folder Podman binds.</summary>
    internal ContainerEgressPlacement Placement => egress.Placement as ContainerEgressPlacement
        ?? throw new InvalidOperationException("The workspaces' network sockets are not placed for containers.");

    /// <summary>The startup checks (<see cref="ContainersDoctor"/>). Each failure stops the host with a message that names the fix.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        var check = await new ContainersDoctor(engine, container.Value, log).CheckAsync(ct);
        var placement = Placement;
        _seal = new SealFlags(Settings, check.CpuLimit, check.Profile, placement);
        var backend = new PodmanBackend(docker, Settings, _seal, placement, Delays, Time, log);
        var machines = new WorkspaceMachines(backend, Settings, egress, Delays, Time, log);
        Started(backend, machines, new Checkpoints(Settings, backend.Workspaces, machines, Delays, Time, log), check.Warnings);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
