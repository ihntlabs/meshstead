using System.Net;

namespace Meshstead.Tools;

/// <summary>
/// The one peer the egress listener serves: the sandbox service, at the host of <c>Meshstead:Sandbox:Url</c> (<c>sandbox</c> in compose,
/// whose address the core's resolver gives on the internal <c>sandbox</c> network). A connection from any other address is closed before it
/// takes a waiting place or is read, so the cap on waiting preambles can only be filled by the sandbox service itself.
/// <list type="bullet">
/// <item>An IP literal is the whole set, never looked up.</item>
/// <item>A name is looked up when first needed and kept. A connection from an address not in the set looks it up again, at most once every
/// <see cref="LookupEvery"/> (so a flood from elsewhere costs one lookup an interval, and a sandbox service that came back on a new address is
/// served within one). A connection that arrives while that is not due, or while a lookup is running, is refused.</item>
/// </list>
/// The lookup is the system's, not the gate's <see cref="IHostResolver"/>: that one answers only the names workspaces ask for.
/// </summary>
public sealed class EgressPeers
{
    /// <summary>The longest a lookup of the sandbox's name may take; a slower one is refused and counts as done.</summary>
    internal static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan LookupEvery = TimeSpan.FromSeconds(5);

    private readonly string _host;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _lookup;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private IReadOnlySet<IPAddress> _addresses;
    private DateTimeOffset? _lookedUpAt;
    private bool _looking;

    /// <param name="host">The sandbox service's host: a name, or an IP literal (brackets around an IPv6 one are taken off).</param>
    public EgressPeers(string host, Func<string, CancellationToken, Task<IPAddress[]>> lookup, TimeProvider time)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        _host = host.TrimStart('[').TrimEnd(']');
        _lookup = lookup;
        _time = time;
        _addresses = IPAddress.TryParse(_host, out var literal) ? new HashSet<IPAddress> { Normal(literal) } : new HashSet<IPAddress>();
        Fixed = literal is not null;
    }

    /// <summary>The sandbox service at <paramref name="sandboxUrl"/>'s host, looked up with the system's resolver.</summary>
    public static EgressPeers ForSandboxUrl(string sandboxUrl, TimeProvider time) =>
        new(new Uri(sandboxUrl.Trim(), UriKind.Absolute).Host, Dns.GetHostAddressesAsync, time);

    /// <summary>True when the host was an IP literal: nothing is ever looked up.</summary>
    internal bool Fixed { get; }

    /// <summary>True when <paramref name="remote"/> is the sandbox service's address. Never throws.</summary>
    public async ValueTask<bool> AllowsAsync(IPAddress remote, CancellationToken stopping)
    {
        var address = Normal(remote);
        lock (_gate)
        {
            if (_addresses.Contains(address)) return true;
            if (Fixed || _looking || (_lookedUpAt is { } at && _time.GetUtcNow() - at < LookupEvery)) return false;
            _looking = true;
        }
        IReadOnlySet<IPAddress>? found = null;
        try
        {
            using var timeout = new CancellationTokenSource(LookupTimeout, _time);
            using var both = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stopping);
            found = (await _lookup(_host, both.Token).WaitAsync(both.Token)).Select(Normal).ToHashSet();
        }
        catch (Exception)
        {
            // Not found, too slow, or stopping: the set stays as it was, and the next lookup waits its interval.
        }
        lock (_gate)
        {
            if (found is not null) _addresses = found;
            _lookedUpAt = _time.GetUtcNow();
            _looking = false;
            return _addresses.Contains(address);
        }
    }

    private static IPAddress Normal(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
