using System.Net;

namespace Meshstead.Tools;

/// <summary>Gives <c>web_search</c> the invoker its searches are sent through. Tests replace it.</summary>
public interface ISearchTransport
{
    HttpMessageInvoker Create();
}

/// <summary>
/// The production transport: one shared, bare <see cref="HttpMessageInvoker"/> (no <see cref="HttpClient"/>, which would add
/// default headers and a timeout of its own) over one <see cref="SocketsHttpHandler"/>. It is not <c>web_fetch</c>'s guarded
/// transport: the admin chooses the service's address, which may be on the LAN, as a model provider's may. The handler:
/// <list type="bullet">
/// <item>follows no redirect (with redirects on, .NET drops only <c>Authorization</c> on the way, so Brave's
/// <c>X-Subscription-Token</c> would go to whatever host a 3xx named);</item>
/// <item>keeps no cookie (it is shared by every org) and sends no credentials;</item>
/// <item>decompresses every answer, so the adapters' cap of 1 MB counts the bytes an answer becomes, not what it took on
/// the wire;</item>
/// <item>gives a connection 10 s, and renews pooled connections every 2 minutes, so a service that moved is found again.</item>
/// </list>
/// The system proxy is honoured. The 15 s limit on an answer is the tool's own (<c>web_search</c>).
/// </summary>
public sealed class SearchTransport : ISearchTransport, IDisposable
{
    private readonly Lazy<SocketsHttpHandler> _handler = new(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PreAuthenticate = false,
        Credentials = null,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    });

    private readonly Lazy<HttpMessageInvoker> _invoker;

    public SearchTransport()
    {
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
