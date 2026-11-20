using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The backend this installation runs, and why: <see cref="Isolation"/> is what <c>/status</c> says (<see cref="SandboxIsolation"/>) and
/// <see cref="Reason"/> the one sentence behind it.
/// </summary>
internal sealed record BackendChoice(bool IsMicroVm, string Reason)
{
    public string Isolation => IsMicroVm ? SandboxIsolation.MicroVm : SandboxIsolation.Containers;
}

/// <summary>
/// <c>Sandbox:Backend</c>, one value for the whole installation (never per room or chat: the backends store workspaces differently):
/// <c>containers</c> runs containers; <c>microvm</c> runs microVMs when every doctor check passes and otherwise refuses to start with
/// the failing check's sentence, never falling back; <c>auto</c> runs microVMs when every check passes and otherwise runs containers,
/// saying the sentence as the reason. Chosen once, before the service is built.
/// </summary>
internal static class BackendSelection
{
    public const string ContainersChosen = "Workspaces run as containers because the sandbox is set to containers (Sandbox:Backend).";
    public const string MicroVmChosen = "Every microVM check passed on this computer.";
    public static string DoctorFailed(Exception e) =>
        $"The microVM checks stopped on an unexpected error ({e.GetType().Name}: {e.Message}). Run deploy/vm/setup.sh again, and read the sandbox's log.";
    public const string UnknownBackend = $"{SandboxSettings.Section}:{nameof(SandboxSettings.Backend)} must be auto, containers or microvm.";

    /// <summary>
    /// The choice for <paramref name="settings"/>; <paramref name="doctor"/> (the microVM doctor: null when every check passes, else the first
    /// failing sentence) is asked only when microVMs are wanted. A value that names no backend
    /// chooses containers here and stops the start in the settings' own validation, with its sentence.
    /// </summary>
    public static async Task<BackendChoice> ChooseAsync(SandboxSettings settings, Func<SandboxSettings, CancellationToken, Task<string?>> doctor, CancellationToken ct)
    {
        var backend = settings.Backend ?? "";
        if (string.Equals(backend, SandboxSettings.BackendContainers, StringComparison.OrdinalIgnoreCase)) return Decide(backend, null);
        if (!string.Equals(backend, SandboxSettings.BackendAuto, StringComparison.OrdinalIgnoreCase) && !settings.IsMicroVm) return new BackendChoice(false, UnknownBackend);
        string? problem;
        try
        {
            problem = await doctor(settings, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The doctor's own catches name the failures it expects; anything else (a file it may not read) is a failed check too, so
            // `auto` falls back with a sentence and `microvm` does not start, exactly as for a check that failed in the usual way.
            problem = DoctorFailed(e);
        }
        return Decide(backend, problem);
    }

    /// <summary>
    /// The rule itself. <paramref name="problem"/> is the doctor's first failing sentence (null: every check passed). <c>microvm</c> with
    /// a problem throws it, so the service does not start; <c>auto</c> with one chooses containers for that reason.
    /// </summary>
    public static BackendChoice Decide(string backend, string? problem)
    {
        if (string.Equals(backend, SandboxSettings.BackendContainers, StringComparison.OrdinalIgnoreCase)) return new BackendChoice(false, ContainersChosen);
        if (problem is null) return new BackendChoice(true, MicroVmChosen);
        if (string.Equals(backend, SandboxSettings.BackendMicroVm, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(problem);
        return new BackendChoice(false, problem);
    }
}
