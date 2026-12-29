using System.Net;

namespace Meshstead.Tools;

/// <summary>Gives <c>web_search</c> the invoker its searches are sent through. Tests replace it.</summary>
public interface ISearchTransport
{
    HttpMessageInvoker Create();
}

/// <summary>
/// The production transport: one shared, bare <see cref="HttpMessageInvoker"/> (no <see cref="HttpClient"/>, which would add
/// default headers and a timeout of its own) over one <see cref="SocketsHttpHandler"/> built by
/// <see cref="AdminGuardedConnector"/>. The handler:
/// <list type="bullet">
/// <item>follows no redirect (with redirects on, .NET drops only <c>Authorization</c> on the way, so Brave's
/// <c>X-Subscription-Token</c> would go to whatever host a 3xx named);</item>
/// <item>keeps no cookie (it is shared by every org), ignores system proxies (so <c>HTTP_PROXY</c>/<c>HTTPS_PROXY</c> cannot
/// bypass DNS pinning), and sends no credentials;</item>
/// <item>decompresses every answer, so the adapters' cap of 1 MB counts the bytes an answer becomes, not what it took on
/// the wire;</item>
/// <item>gives a connection 10 s, and renews pooled connections every 2 minutes, so a service that moved is found again;</item>
/// <item>drains nothing (<c>MaxResponseDrainSize = 0</c>, as <c>web_fetch</c>'s): an answer left unread, such as one over the cap,
/// closes its connection rather than being read on to its end;</item>
/// <item>pins DNS on every connect via <see cref="AdminGuardedConnector.ConnectAsync"/>, refusing metadata, link-local,
/// reserved, shared Compose-bridge subnets (when <c>FloorFromInterfaces: true</c>), and <c>MESHSTEAD_HOST_ADDRESSES</c>
/// (matching what <see cref="AdminUrlGuard"/> enforces at save time), while allowing explicit loopback
/// (<c>localhost</c>, <c>127.0.0.1</c>, <c>::1</c>), container host gateways, and other LAN machines.</item>
/// </list>
/// The 15 s limit on an answer is the tool's own (<c>web_search</c>).
/// </summary>
public sealed class SearchTransport : ISearchTransport, IDisposable
{
    private readonly Lazy<SocketsHttpHandler> _handler;
    private readonly Lazy<HttpMessageInvoker> _invoker;

    public SearchTransport() : this(new DnsHostResolver(), GuardFloor.None)
    {
    }

    public SearchTransport(IHostResolver resolver, GuardFloor floor)
    {
        var connector = new AdminGuardedConnector(resolver, floor);
        _handler = new(() => connector.CreateHandler(TimeSpan.FromSeconds(10)));
        _invoker = new(() => new HttpMessageInvoker(_handler.Value, disposeHandler: true));
    }

    /// <summary>The handler every search goes through, as built (exposed so that tests can check how).</summary>
    public SocketsHttpHandler Handler => _handler.Value;

    public HttpMessageInvoker Create() => _invoker.Value;

    public void Dispose()
    {
        if (_invoker.IsValueCreated) _invoker.Value.Dispose();
        else if (_handler.IsValueCreated) _handler.Value.Dispose();
    }
}
