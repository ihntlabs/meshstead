namespace Meshstead.GuestAgent;

/// <summary>
/// What the agent does with each accepted vsock connection: one from a peer other than the host (<see cref="AcceptFilter"/>), or
/// one more than <see cref="Max"/> open at once, is closed unread; any other is served on its own task, and counts as open until
/// that task ends. The agent's accept loop calls nothing else.
/// </summary>
public sealed class Admission(Func<Stream, Task> serve, int max = Admission.DefaultMax)
{
    /// <summary>The most connections open at once (one that never sends is closed after 10 s anyway).</summary>
    public const int DefaultMax = 256;

    private int _open;

    public int Max => max;
    public int Open => Volatile.Read(ref _open);

    /// <summary>Serves <paramref name="stream"/> or closes it; returns the task that serves it (null when it was closed).</summary>
    public Task? Handle(Stream stream, uint peerCid)
    {
        if (!AcceptFilter.Allows(peerCid))
        {
            stream.Dispose();
            return null;
        }
        if (Interlocked.Increment(ref _open) > max)
        {
            Interlocked.Decrement(ref _open);
            stream.Dispose();
            return null;
        }
        return Task.Run(async () =>
        {
            try { await serve(stream); }
            finally { Interlocked.Decrement(ref _open); }
        });
    }
}
