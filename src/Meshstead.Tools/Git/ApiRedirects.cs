using System.Net;

namespace Meshstead.Tools.Git;

/// <summary>
/// Where a redirect hop to a host that is not signed goes out: a fresh handler for the one request, whose connection is the workspace
/// connection <c>hop</c> itself, dialled by the gate. Tests replace it so nothing reaches the network.
/// </summary>
public interface IApiHopTransport
{
    /// <summary>A new handler for the hop's one request, disposed with the client that holds it. <paramref name="hop"/> has been admitted;
    /// the handler dials it (<see cref="EgressDialer.DialAsync"/>), which opens it or records why not.</summary>
    HttpMessageHandler Create(EgressConnection hop, CancellationToken stopping);
}

/// <summary>The production hop transport: verified TLS over the gate's own dial. No proxy, redirect, cookie, credential, decompression, reuse
/// or trace header.</summary>
public sealed class EgressHopTransport(EgressDialer dialer) : IApiHopTransport
{
    public HttpMessageHandler Create(EgressConnection hop, CancellationToken stopping) => CreateHandler(hop, stopping);

    /// <summary>The handler <see cref="Create"/> builds, as a <see cref="SocketsHttpHandler"/> (exposed so that tests can check how).</summary>
    public SocketsHttpHandler CreateHandler(EgressConnection hop, CancellationToken stopping) => new()
    {
        UseProxy = false,
        Proxy = null,
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        PreAuthenticate = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.Zero,
        ConnectTimeout = TimeSpan.FromSeconds(dialer.ConnectSeconds),
        // A redirect's own body is closed, not read to its end.
        MaxResponseDrainSize = 0,
        ActivityHeadersPropagator = null,
        ConnectCallback = async (context, ct) =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
            var (upstream, answer) = await dialer.DialAsync(hop, context.DnsEndPoint.Host, context.DnsEndPoint.Port, stop.Token);
            // The code only: the host may be one that is never written down.
            return upstream ?? throw new IOException($"the hop was refused: {answer.Refused}");
        },
    };
}

/// <summary>
/// The rules of a provider's redirect (pure): which answers the broker follows, where to, and what a hop to a host that is not signed
/// carries. A provider answers a log or an artifact with a redirect to a signed address elsewhere, so the core follows it itself: the
/// workspace's client would send it down the same socket, where the plain-http rule refuses every other host.
/// </summary>
public static class ApiRedirects
{
    /// <summary>The most redirects followed for one request.</summary>
    public const int Max = 3;

    /// <summary>The fixed sentence of the 502 a redirect that could not be followed answers; no upstream text is ever echoed.</summary>
    public const string Refused = "the provider's redirect could not be followed";

    private static readonly string[] CarriedUnsigned = ["Accept", "Accept-Encoding", "Range"];

    /// <summary>
    /// Where <paramref name="response"/>, the answer to a <paramref name="method"/> request for <paramref name="current"/>, sends a
    /// <c>GET</c> or <c>HEAD</c> next; null when the answer is passed on as it is: another method or status, or no one readable
    /// <c>Location</c>. The target is not judged here (<see cref="HopHost"/>). An absolute ASCII one keeps its path and query exactly as
    /// the provider wrote them, since a signed address may not survive a rewrite; a fragment is never part of a request.
    /// </summary>
    public static Uri? Next(HttpMethod method, HttpResponseMessage response, Uri current)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(current);
        if (method != HttpMethod.Get && method != HttpMethod.Head) return null;
        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return null;
        if (!response.Headers.NonValidated.TryGetValues("Location", out var values) || values.Count != 1) return null;
        var location = values.ToString().Trim();
        if (location.IndexOf('#') is var fragment and >= 0) location = location[..fragment];
        if (location.Length == 0) return null;

        if (!HasScheme(location))
            // The request's own target may hold a path no canonical URI would, so the base is read afresh.
            return Uri.TryCreate(current.OriginalString, UriKind.Absolute, out var from) && Uri.TryCreate(from, location, out var relative) ? relative : null;
        var path = location.IndexOf("://", StringComparison.Ordinal) is var at and >= 0 ? location.IndexOfAny(['/', '?', '\\'], at + 3) : -1;
        var raw = path >= 0 && location[path] == '/' && location.All(c => c is > ' ' and <= '~');
        return Uri.TryCreate(location, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = raw }, out var absolute) ? absolute : null;
    }

    /// <summary>The host of a target a hop may be made to - <c>https</c> on 443, no userinfo, a name or an IPv4 address - in lower case and
    /// ASCII, as the gate and the resolver take it; null for any other target.</summary>
    public static string? HopHost(Uri next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next.Scheme != Uri.UriSchemeHttps || next.Port != EgressDecision.HttpsPort || next.UserInfo.Length > 0) return null;
        if (next.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4)) return null;
        var host = next.IdnHost.ToLowerInvariant();
        return host.Length is > 0 and <= Meshstead.Sandbox.Protocol.EgressWire.MaxHostLength
            && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? host : null;
    }

    /// <summary>The request of a hop to a host that is not signed: no credential, and no workspace header but three.</summary>
    public static HttpRequestMessage Unsigned(HttpMethod method, Uri next, GitRequestHead head)
    {
        ArgumentNullException.ThrowIfNull(head);
        var request = new HttpRequestMessage(method, next) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        foreach (var (name, value) in head.Headers)
            if (CarriedUnsigned.Contains(name, StringComparer.OrdinalIgnoreCase)) request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    /// <summary>The workspace's head as a hop to the signed <paramref name="host"/> is checked: its own headers, without a body's and with
    /// that host, for <paramref name="pathAndQuery"/>.</summary>
    public static GitRequestHead Signed(GitRequestHead head, string host, string pathAndQuery)
    {
        ArgumentNullException.ThrowIfNull(head);
        return new GitRequestHead(head.Method, pathAndQuery, head.Version,
        [
            new("Host", host),
            .. head.Headers.Where(h => !h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                && !h.Key.Equals("Expect", StringComparison.OrdinalIgnoreCase)
                && !h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                && !h.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)),
        ], default);
    }

    private static bool HasScheme(string location)
    {
        var colon = location.IndexOf(':');
        return colon > 0 && location.IndexOfAny(['/', '?', '\\']) is var stop && (stop < 0 || colon < stop) && Uri.CheckSchemeName(location[..colon]);
    }
}
