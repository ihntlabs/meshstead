using Meshstead.Sandbox.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// The runner (<see cref="SandboxRunner"/>) on the microVM backend (<see cref="MicroVmBackend"/>), behind <c>Sandbox:Backend=microvm</c>.
/// Its startup checks (as a hosted service) refuse to start where no machine could run with a bound: <c>/dev/kvm</c> must be the
/// service's to use (<see cref="KvmProbe"/>), and the service's container must cap the memory of the service and all its machines
/// together (<see cref="ContainerBounds"/>); each refusal stops the host with its sentence. Then it makes the backend, the workspace
/// machines and the checkpoints. When the service stops, every machine's VMM ends with it (they are its children).
/// </summary>
sealed class MicroVmSandboxRunner(
    IOptions<SandboxSettings> options,
    EgressSockets egress,
    IRunnerDelays delays,
    TimeProvider time,
    IMicroVmHost vmHost,
    ILogger<MicroVmSandboxRunner> log,
    BackendChoice? choice = null) : SandboxRunner(options, delays, time, log, choice), IHostedService
{
    private MicroVmBackend? _backend;

    /// <summary>The workspaces' network sockets (the tests look at them).</summary>
    internal EgressSockets Egress => egress;

    internal MicroVmBackend Backend => _backend ?? throw new InvalidOperationException("The sandbox runner has not started.");

    public Task StartAsync(CancellationToken ct)
    {
        if (vmHost.KvmProblem(Settings) is { } kvm) throw new InvalidOperationException(kvm);
        var bounds = vmHost.Bounds(Settings);
        if (bounds.Refusal is { } refusal) throw new InvalidOperationException(refusal);
        foreach (var warning in bounds.Warnings) log.LogWarning("{Warning}", warning);
        var backend = new MicroVmBackend(Settings, vmHost.Launcher, Delays, Time, log, vmHost.FreeBytes);
        // Nothing runs yet: a copy a crash cut short (an undo point's, a restore's) goes, and every finished one stays.
        backend.SweepUnfinishedCopies();
        var machines = new WorkspaceMachines(backend, Settings, egress, Delays, Time, log);
        Started(backend, machines, new Checkpoints(Settings, backend.Workspaces, machines, Delays, Time, log), bounds.Warnings);
        _backend = backend;
        return Task.CompletedTask;
    }

    /// <summary>Ends every machine's VMM, as the service's own end would.</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (_backend is { } backend) await backend.DisposeAsync();
    }
}
