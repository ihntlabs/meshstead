using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Meshstead.GuestAgent;
using Meshstead.GuestProtocol;
using Microsoft.Win32.SafeHandles;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The agent's own stream over a connected socket (<c>FdStream</c>: blocking libc reads and writes, what the agent wraps each vsock
/// connection in), with no KVM: over a unix socket pair, as the agent's connection code sees it.
/// </summary>
public sealed partial class FdStreamTests
{
    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int socketpair(int domain, int type, int protocol, int* fds);

    /// <summary>The agent's side as an FdStream, the peer's as a plain socket stream.</summary>
    private static unsafe (Stream Agent, NetworkStream Peer) Pair()
    {
        var fds = stackalloc int[2];
        socketpair(1 /* AF_UNIX */, 1 /* SOCK_STREAM */ | 0x80000 /* SOCK_CLOEXEC */, 0, fds).ShouldBe(0);
        var agent = new FdStream(new SafeFileHandle(fds[0], ownsHandle: true));
        var peer = new Socket(new SafeSocketHandle(fds[1], ownsHandle: true));
        return (agent, new NetworkStream(peer, ownsSocket: true));
    }

    [Fact]
    public async Task bytes_cross_both_ways_and_a_close_ends_the_read()
    {
        var (agent, peer) = Pair();
        await using (agent)
        await using (peer)
        {
            await peer.WriteAsync("ping"u8.ToArray());
            var buffer = new byte[16];
            (await agent.ReadAtLeastAsync(buffer, 4)).ShouldBe(4);
            await agent.WriteAsync("pong"u8.ToArray());
            (await peer.ReadAtLeastAsync(buffer, 4)).ShouldBe(4);
            peer.Socket.Shutdown(SocketShutdown.Send);
            (await agent.ReadAsync(buffer)).ShouldBe(0);
        }
    }

    /// <summary>Cancelling a read that is waiting on a silent peer shuts the socket, which ends the read at once.</summary>
    [Fact]
    public async Task cancelling_a_read_ends_it()
    {
        var (agent, peer) = Pair();
        await using (agent)
        await using (peer)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var clock = Stopwatch.StartNew();
            // Bounded: a read the cancel does not end is a failure here (a TimeoutException), not a hung run.
            await Should.ThrowAsync<OperationCanceledException>(agent.ReadAsync(new byte[16], cancel.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
            // The peer sees the shutdown.
            (await peer.ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(2))).ShouldBe(0);
        }
    }

    /// <summary>The agent's connection closes a peer that never sends its first frame, at the first-frame limit (here 300 ms).</summary>
    [Fact]
    public async Task a_silent_peer_is_closed_at_the_first_frame_limit()
    {
        var (agent, peer) = Pair();
        await using (peer)
        {
            var binding = new BootBinding(BootSecret.Create());
            var clock = Stopwatch.StartNew();
            var run = new Connection(agent, binding, _ => throw new InvalidOperationException("nothing may start"),
                new GuestHello(GuestWire.Version, WorkspaceState.Ok), firstFrameLimit: TimeSpan.FromMilliseconds(300)).RunAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3));
            (await peer.ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(2))).ShouldBe(0, "the peer was not closed");
        }
    }
}
