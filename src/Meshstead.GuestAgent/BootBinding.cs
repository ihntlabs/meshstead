using Meshstead.GuestProtocol;

namespace Meshstead.GuestAgent;

/// <summary>What a Hello got from the agent.</summary>
public enum HelloAnswer
{
    /// <summary>The boot's secret, and the first Hello to carry it: answered with the agent's Hello.</summary>
    Bound,
    /// <summary>Not the boot's secret: closed with nothing said, and nothing changes (the host's own Hello still binds).</summary>
    WrongSecret,
    /// <summary>
    /// The boot's secret, but after the first: answered AlreadyBound. Only the host's launcher and this guest have the secret, so a
    /// second correct Hello means someone else knows or guessed it: the host treats it as a compromise of the machine.
    /// </summary>
    AlreadyBound,
}

/// <summary>
/// The agent's binding to its boot. The secret comes from the host on a channel only this VM's VMM has: a small read-only disk
/// (serial <c>meshstead-boot</c>) the launcher writes per boot in the machine's own host folder, which landlock gives no other
/// VMM. guest-init makes its device node root's 0600, and the agent reads it once at start and removes the node. The first Hello
/// that carries that secret binds the agent; a Hello with any other secret is ignored; every later connection must open with
/// <see cref="FrameType.Auth"/> and the secret. Kept in memory only.
/// </summary>
public sealed class BootBinding(BootSecret expected)
{
    private int _bound;

    public HelloAnswer Hello(ReadOnlySpan<byte> secret)
    {
        if (!expected.Matches(secret)) return HelloAnswer.WrongSecret;
        return Interlocked.Exchange(ref _bound, 1) == 0 ? HelloAnswer.Bound : HelloAnswer.AlreadyBound;
    }

    /// <summary>True once the host's Hello bound the agent, for <paramref name="secret"/> the boot's secret (constant time).</summary>
    public bool Verify(ReadOnlySpan<byte> secret) => Volatile.Read(ref _bound) == 1 && expected.Matches(secret);
}
