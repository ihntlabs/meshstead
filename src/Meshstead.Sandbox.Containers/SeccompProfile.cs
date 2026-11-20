using System.Reflection;
using System.Security.Cryptography;

namespace Meshstead.Sandbox.Containers;

/// <summary>
/// The seccomp profile every container the sandbox starts runs under: Podman's default (containers-common v0.66.0)
/// with user namespaces, the kernel keyring, bpf, userfaultfd, perf events, the mount calls, setns and
/// open_by_handle_at refused, made by Seccomp/make-profile.py. Its file name is its hash, so a changed profile has a new name.
/// Derived from containers/container-libs (https://github.com/containers/container-libs), Apache-2.0: the license text
/// is Seccomp/LICENSE.
/// </summary>
sealed class SeccompProfile
{
    const string ResourceName = "Meshstead.Sandbox.seccomp.json";
    const string MachineResourceName = "Meshstead.Sandbox.seccomp-machine.json";

    static readonly Lazy<SeccompProfile> EmbeddedProfile = new(() => Load(ResourceName));
    static readonly Lazy<SeccompProfile> MachineProfile = new(() => Load(MachineResourceName));

    /// <summary>The embedded resource <c>Meshstead.Sandbox.seccomp.json</c>, loaded once.</summary>
    public static SeccompProfile Embedded => EmbeddedProfile.Value;

    /// <summary>
    /// The profile of a machine that may run containers inside it (<c>make-profile.py --machine</c>, the resource
    /// <c>Meshstead.Sandbox.seccomp-machine.json</c>): the pinned profile with <c>mount</c>, <c>umount2</c>,
    /// <c>pivot_root</c> and <c>setns</c> allowed, and <c>clone</c> and <c>unshare</c> allowed with a new user namespace, but never with a
    /// new cgroup or network namespace (<c>setns</c> naming either type is refused; nstype 0 is allowed, and the only such namespaces a
    /// machine can name are its own, which it cannot join): with a cgroup namespace of its own, root in a nested user namespace
    /// could mount cgroup2 read-write and raise the machine's own limits. Everything else is refused as in <see cref="Embedded"/>. A <see cref="SealProfile.Machine"/> and a <see cref="SealProfile.RoomMachine"/> container run under it.
    /// </summary>
    public static SeccompProfile Machine => MachineProfile.Value;

    SeccompProfile(byte[] bytes)
    {
        Bytes = bytes;
        FileName = FileNameOf(bytes);
    }

    public ReadOnlyMemory<byte> Bytes { get; }

    public string FileName { get; }

    /// <summary><c>seccomp-</c>, the first 16 lowercase hex digits of the bytes' SHA-256, <c>.json</c>.</summary>
    internal static string FileNameOf(ReadOnlySpan<byte> bytes) =>
        "seccomp-" + Convert.ToHexStringLower(SHA256.HashData(bytes))[..16] + ".json";

    static SeccompProfile Load(string resourceName)
    {
        using var stream = typeof(SeccompProfile).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("The embedded resource " + resourceName + " is missing.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return new SeccompProfile(memory.ToArray());
    }
}
