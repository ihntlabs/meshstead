using Meshstead.Tools;

namespace Meshstead.Connections;

/// <summary>Where a connection's requests go out: a handler for each use of a connection. Tests replace it.</summary>
public interface IConnectionTransport
{
    /// <summary>
    /// A new handler for one use of a connection (one tool call, or one check of a candidate), disposed with the client that holds it. A
    /// request to the host and port of one of <paramref name="destinations"/> connects only as that destination allows
    /// (<see cref="GuardedConnector.ConnectListedAsync"/>); any other request connects only to public addresses
    /// (<see cref="GuardedConnector.ConnectAsync"/>). Both hold every address to the floor.
    /// </summary>
    HttpMessageHandler Create(IReadOnlyList<ApprovedDestination> destinations);
}

/// <summary>
/// The production transport: for each use, a handler with <c>web_fetch</c>'s settings (<see cref="WebFetchTool.CreateHandler"/>: no
/// proxy, no redirects followed, no cookies, no credentials, certificates validated as the system does), every connection opened through
/// <paramref name="connector"/>, and no connection reused, so the check runs for every request. A handler is never shared between uses:
/// a pooled handler may hand a connection opened for one request to another request waiting for the same host and port, and the
/// connection was checked for the first request's destination, not the second's.
/// </summary>
public sealed class GuardedConnectionTransport(GuardedConnector connector) : IConnectionTransport
{
    public HttpMessageHandler Create(IReadOnlyList<ApprovedDestination> destinations) => CreateHandler(connector, destinations);

    /// <summary>The handler <see cref="Create"/> builds, as a <see cref="SocketsHttpHandler"/> (exposed so that tests can check how).</summary>
    public static SocketsHttpHandler CreateHandler(GuardedConnector connector, IReadOnlyList<ApprovedDestination> destinations)
    {
        ArgumentNullException.ThrowIfNull(destinations);
        var handler = WebFetchTool.CreateHandler(connector);
        handler.PooledConnectionLifetime = TimeSpan.Zero;
        handler.ConnectCallback = (c, ct) =>
        {
            var host = GuardedConnector.NormaliseHost(c.DnsEndPoint.Host);
            var listed = destinations.FirstOrDefault(d => d.Host == host && d.Port == c.DnsEndPoint.Port);
            return listed is not null
                ? connector.ConnectListedAsync(c.DnsEndPoint.Host, c.DnsEndPoint.Port, listed, ct)
                : connector.ConnectAsync(c.DnsEndPoint.Host, c.DnsEndPoint.Port, ct);
        };
        return handler;
    }
}
