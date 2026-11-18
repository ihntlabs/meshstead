using System.Net;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Egress;

/// <summary>Who the egress listener serves: the sandbox service's address, from its name, looked up at most once an interval.</summary>
public class EgressPeersTests
{
    private static readonly IPAddress Sandbox = IPAddress.Parse("172.23.0.2");
    private static readonly IPAddress Moved = IPAddress.Parse("172.23.0.3");
    // The sandbox network's gateway: what a process on the machine itself connects from.
    private static readonly IPAddress Gateway = IPAddress.Parse("172.23.0.1");

    /// <summary>
    /// A connection from elsewhere costs at most one lookup an interval, however many arrive, and a sandbox service that came back on a new
    /// address is served once the interval has passed. A literal is never looked up.
    /// </summary>
    [Fact]
    public async Task the_sandbox_services_name_is_looked_up_at_most_once_an_interval()
    {
        var time = new ManualTime();
        var lookups = 0;
        IPAddress[] answer = [Sandbox];
        var peers = new EgressPeers("sandbox", (host, _) =>
        {
            host.ShouldBe("sandbox");
            Interlocked.Increment(ref lookups);
            return Task.FromResult(answer);
        }, time);

        (await peers.AllowsAsync(Sandbox, default)).ShouldBeTrue();
        (await peers.AllowsAsync(Sandbox, default)).ShouldBeTrue();
        lookups.ShouldBe(1);

        for (var i = 0; i < 100; i++) (await peers.AllowsAsync(Gateway, default)).ShouldBeFalse();
        lookups.ShouldBe(1);
        time.Advance(EgressPeers.LookupEvery);
        for (var i = 0; i < 100; i++) (await peers.AllowsAsync(Gateway, default)).ShouldBeFalse();
        lookups.ShouldBe(2);

        // The sandbox service comes back on another address: refused until the interval passes, then served; the old one is not kept.
        answer = [Moved];
        (await peers.AllowsAsync(Moved, default)).ShouldBeFalse();
        time.Advance(EgressPeers.LookupEvery);
        (await peers.AllowsAsync(Moved.MapToIPv6(), default)).ShouldBeTrue();
        (await peers.AllowsAsync(Sandbox, default)).ShouldBeFalse();
        lookups.ShouldBe(3);

        // A look-up that fails, or that does not answer within its time, refuses: the set stays as it was.
        var failing = new EgressPeers("sandbox", (_, _) => throw new System.Net.Sockets.SocketException(11001), time);
        (await failing.AllowsAsync(Sandbox, default)).ShouldBeFalse();
        var never = new TaskCompletionSource<IPAddress[]>();
        var silent = new EgressPeers("sandbox", (_, _) => never.Task, time);
        var asking = silent.AllowsAsync(Sandbox, default);
        asking.IsCompleted.ShouldBeFalse();
        time.Advance(EgressPeers.LookupTimeout);
        (await asking.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeFalse();

        var literal = new EgressPeers("127.0.0.1", (_, _) => throw new InvalidOperationException("a literal is looked up"), time);
        (await literal.AllowsAsync(IPAddress.Loopback, default)).ShouldBeTrue();
        (await literal.AllowsAsync(IPAddress.Parse("127.0.0.2"), default)).ShouldBeFalse();
        time.Advance(EgressPeers.LookupEvery);
        (await literal.AllowsAsync(IPAddress.Parse("127.0.0.2"), default)).ShouldBeFalse();
    }
}
