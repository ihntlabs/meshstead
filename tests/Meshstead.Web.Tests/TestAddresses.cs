using System.Net;

namespace Meshstead.Web.Tests;

/// <summary>
/// Client addresses for requests that pass the password routes' per-address limit: each call answers a new one from 198.18.0.0/15
/// (set aside for benchmarking, so never a real peer), and the limiter lives as long as the host, so a test that takes its own
/// address never shares a budget with another test.
/// </summary>
public static class TestAddresses
{
    private static int _next;

    public static IPAddress Next()
    {
        var n = Interlocked.Increment(ref _next);
        if (n >= 1 << 17) throw new InvalidOperationException("198.18.0.0/15 is used up.");
        return new IPAddress([198, (byte)(18 + (n >> 16)), (byte)(n >> 8), (byte)n]);
    }
}
