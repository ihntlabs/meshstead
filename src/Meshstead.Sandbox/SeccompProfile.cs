using System.Reflection;
using System.Security.Cryptography;

namespace Meshstead.Sandbox;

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

    static readonly Lazy<SeccompProfile> EmbeddedProfile = new(Load);

    /// <summary>The embedded resource <c>Meshstead.Sandbox.seccomp.json</c>, loaded once.</summary>
    public static SeccompProfile Embedded => EmbeddedProfile.Value;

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

    static SeccompProfile Load()
    {
        using var stream = typeof(SeccompProfile).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The embedded resource " + ResourceName + " is missing.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return new SeccompProfile(memory.ToArray());
    }
}
