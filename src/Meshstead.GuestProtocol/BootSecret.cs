using System.Security.Cryptography;

namespace Meshstead.GuestProtocol;

/// <summary>
/// The secret of one boot of one microVM: 32 random bytes the host draws when it starts the VMM. The guest gets it on a small
/// read-only disk only that VM's VMM opens (written per boot in the machine's own host folder, which landlock gives no other VMM,
/// and removed once the guest has answered); the host sends it in its first <see cref="FrameType.Hello"/>, which the agent
/// accepts only with this secret, and every later connection opens with <see cref="FrameType.Auth"/> and it. Never on a kernel
/// command line, in an argv or environment, in a log, or on any disk but that one.
/// </summary>
public sealed class BootSecret
{
    private readonly byte[] _bytes;

    private BootSecret(byte[] bytes) => _bytes = bytes;

    /// <summary>A fresh secret from the system's random source.</summary>
    public static BootSecret Create() => new(RandomNumberGenerator.GetBytes(GuestLimits.SecretBytes));

    /// <summary>A secret as received (the guest's copy of the host's). Exactly <see cref="GuestLimits.SecretBytes"/> bytes.</summary>
    public static BootSecret From(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != GuestLimits.SecretBytes) throw new ArgumentException("A boot secret is 32 bytes.", nameof(bytes));
        return new BootSecret(bytes.ToArray());
    }

    /// <summary>True when <paramref name="candidate"/> is this secret; constant time in its content.</summary>
    public bool Matches(ReadOnlySpan<byte> candidate) =>
        candidate.Length == _bytes.Length && CryptographicOperations.FixedTimeEquals(candidate, _bytes);

    /// <summary>The bytes, for a frame. Callers must not keep or print them.</summary>
    public ReadOnlyMemory<byte> Bytes => _bytes;

    /// <summary>Never the bytes.</summary>
    public override string ToString() => "(a boot secret)";
}
