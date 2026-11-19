using Docker.DotNet.Models;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// Test-only: the flags of a machine that may run containers inside it, as a patch over the private flags
/// <see cref="SealFlags.For"/> makes (the agent-machine plan, Task 1). Task 4 moves them into <see cref="SealFlags"/> as the
/// <c>Machine</c> profile and deletes this file. The patch is the spike's minimal set: <c>SYS_CHROOT</c> (image unpacking and a
/// build's <c>COPY</c> chroot), the machine seccomp profile (<see cref="SeccompProfile.Machine"/>) in place of the pinned one,
/// and <c>unmask=/proc/*</c> (a nested container mounts its own <c>/proc</c>). No other flag changes: still no network, no
/// <c>SYS_ADMIN</c> or <c>NET_ADMIN</c>, no device.
/// </summary>
internal static class MachineProbe
{
    public const string Chroot = "SYS_CHROOT";
    public const string Unmask = "unmask=/proc/*";

    /// <summary>Patches <paramref name="parameters"/> in place, with the machine profile at <paramref name="machineProfileHostPath"/> as Podman sees it.</summary>
    public static CreateContainerParameters Patch(CreateContainerParameters parameters, string machineProfileHostPath)
    {
        var host = parameters.HostConfig!;
        host.CapAdd = [.. host.CapAdd ?? [], Chroot];
        host.SecurityOpt = [.. (host.SecurityOpt ?? []).Where(o => !o.StartsWith("seccomp", StringComparison.Ordinal)),
            "seccomp=" + machineProfileHostPath, Unmask];
        return parameters;
    }
}
