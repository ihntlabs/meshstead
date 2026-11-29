using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>What makes the workspaces' machines: microVMs, containers, or nothing (workspace tools are off).</summary>
internal enum BackendKind { MicroVm, Containers, None }

/// <summary>
/// The backend this installation runs, and why: <see cref="Isolation"/> is what <c>/status</c> says (<see cref="SandboxIsolation"/>; null for
/// no backend) and <see cref="Reason"/> the one sentence behind it.
/// </summary>
internal sealed record BackendChoice(BackendKind Kind, string Reason)
{
    public string? Isolation => Kind switch
    {
        BackendKind.MicroVm => SandboxIsolation.MicroVm,
        BackendKind.Containers => SandboxIsolation.Containers,
        _ => null,
    };
}

/// <summary>
/// <c>Sandbox:Backend</c>, one value for the whole installation (never per room or chat: the backends store workspaces differently):
/// <c>containers</c> runs containers; <c>microvm</c> runs microVMs when every doctor check passes and otherwise refuses to start with
/// the failing check's sentence; <c>auto</c> runs microVMs when every check passes, runs no backend (workspace tools off, everything else
/// on) when the sandbox is not given <c>/dev/kvm</c>, and otherwise refuses to start as <c>microvm</c> does, so Docker retries. Containers
/// run only when set. Chosen once, before the service is built.
/// </summary>
internal static class BackendSelection
{
    public const string ContainersChosen = "Workspaces run as containers because the sandbox is set to containers (Sandbox:Backend).";
    public const string MicroVmChosen = "Every microVM check passed on this computer.";
    public const string NoKvm = "No KVM here (/dev/kvm is not given to the sandbox), so workspace tools are off. Meshstead runs everything else.";
    public static string DoctorFailed(Exception e) =>
        $"The microVM checks stopped on an unexpected error ({e.GetType().Name}: {e.Message}). Run deploy/setup.sh again, and read the sandbox's log.";
    public const string UnknownBackend = $"{SandboxSettings.Section}:{nameof(SandboxSettings.Backend)} must be auto, containers or microvm.";

    /// <summary>The doctor's sentence for a device that is not there (its first check: the device comes before the VM folder).</summary>
    private const string DeviceMissing = Meshstead.Sandbox.MicroVm.KvmProbe.Unusable;

    /// <summary>
    /// The choice for <paramref name="settings"/>; <paramref name="doctor"/> (the microVM doctor: null when every check passes, else the first
    /// failing sentence) is asked only when microVMs are wanted, and whether the sandbox was given KVM is whether
    /// <see cref="SandboxSettings.KvmDevice"/> is there. A value that names no backend chooses containers here and stops the start in the
    /// settings' own validation, with its sentence.
    /// </summary>
    public static async Task<BackendChoice> ChooseAsync(SandboxSettings settings, Func<SandboxSettings, CancellationToken, Task<string?>> doctor, CancellationToken ct)
    {
        var backend = settings.Backend ?? "";
        if (string.Equals(backend, SandboxSettings.BackendContainers, StringComparison.OrdinalIgnoreCase)) return Decide(backend, null, false);
        if (!string.Equals(backend, SandboxSettings.BackendAuto, StringComparison.OrdinalIgnoreCase) && !settings.IsMicroVm)
            return new BackendChoice(BackendKind.Containers, UnknownBackend);
        string? problem;
        try
        {
            problem = await doctor(settings, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The doctor's own catches name the failures it expects; anything else (a file it may not read) is a failed check too, decided
            // exactly as a check that failed in the usual way.
            problem = DoctorFailed(e);
        }
        return Decide(backend, problem, File.Exists(settings.KvmDevice));
    }

    /// <summary>
    /// The rule itself. <paramref name="problem"/> is the doctor's first failing sentence (null: every check passed). <c>microvm</c> with
    /// a problem throws it, so the service does not start; so does <c>auto</c> with one where <paramref name="kvmGiven"/> (the exit makes
    /// Docker retry); <c>auto</c> with one and no KVM runs no backend, saying so (or the doctor's sentence when the problem is another).
    /// </summary>
    public static BackendChoice Decide(string backend, string? problem, bool kvmGiven)
    {
        if (string.Equals(backend, SandboxSettings.BackendContainers, StringComparison.OrdinalIgnoreCase)) return new BackendChoice(BackendKind.Containers, ContainersChosen);
        if (problem is null) return new BackendChoice(BackendKind.MicroVm, MicroVmChosen);
        if (kvmGiven || string.Equals(backend, SandboxSettings.BackendMicroVm, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(problem);
        return new BackendChoice(BackendKind.None, problem == DeviceMissing ? NoKvm : problem);
    }
}
