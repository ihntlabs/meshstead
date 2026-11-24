using System.Net;
using Meshstead.Connections;

namespace Meshstead.Tools.Git;

/// <summary>
/// The production upstream transport for the Git broker: for each request, web_fetch's guarded handler (no proxy, no redirect,
/// no cookies, no credentials, every connection opened through the guarded connector, no connection reused), with automatic
/// decompression forced off - an encoded Git response must pass as encoded bytes with its matching representation headers, never
/// be silently transformed while keeping an old length. HTTP/1.1 exact is set per request by
/// <see cref="GitSmartRequest"/>; the sandbox-side grammar guarantees the provider's host is the only one these requests build.
/// </summary>
public sealed class GuardedGitUpstreamTransport(GuardedConnector connector) : IGitUpstreamTransport
{
    public HttpMessageHandler Create()
    {
        var handler = GuardedConnectionTransport.CreateHandler(connector, []);
        handler.AutomaticDecompression = DecompressionMethods.None;
        return handler;
    }
}
