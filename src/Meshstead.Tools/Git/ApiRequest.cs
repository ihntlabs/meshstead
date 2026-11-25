using System.Globalization;
using System.Net;

namespace Meshstead.Tools.Git;

/// <summary>
/// A classified API request: the admitted host it is for, the one canonical upstream HTTPS URI (its path and query exactly as the
/// workspace wrote them), the repository its path names (lower case, null for none) and the operation it counts as, whether it came as a
/// path (<see cref="OriginForm"/>: down the socket) rather than through the proxy, and whether the workspace asked for a local
/// <c>100-continue</c>.
/// </summary>
public sealed record ApiTarget(string Host, Uri UpstreamUri, string? Repository, GitOperation Operation, bool OriginForm, bool ExpectContinue);

/// <summary>
/// The API classifier: decides whether one bounded workspace head is a request the broker signs for an admitted API host, and builds the
/// upstream request for it. There is no list of operations: the checks are of form, so that what was checked is what is sent and the
/// credential can reach nothing but that host. The request is HTTP/1.1, one of six methods, for the admitted host on 443 - as the proxy's
/// absolute form <c>http://host:443/...</c>, or as a path with its one <c>Host</c> - with no userinfo, fragment or backslash and no
/// <c>.</c> or <c>..</c> segment, encoded or not. Any method may have a body or none: no framing header is no body, otherwise exactly one
/// valid length or a sole <c>chunked</c>. The workspace's credential is dropped and never forwarded, a cookie refuses the request, and
/// hop-by-hop, proxy and steering headers are dropped; every other header passes as it came. No byte of a body is read here. Every
/// refusal is the one fixed sentence: no request text is ever echoed.
/// </summary>
public static class ApiRequest
{
    /// <summary>The one refusal sentence, the same words the wire's <c>ApiRefused</c> answer uses.</summary>
    public const string Refused = "the request is not one the signed route takes";

    /// <summary>The longest owner or repository name recorded; a longer one is not a name.</summary>
    private const int MaxName = 100;

    /// <summary>
    /// Classifies <paramref name="head"/> for <paramref name="admittedHost"/> (lower case, as the gate admitted it), or refuses it, with
    /// both results null. <paramref name="bodySource"/> supplies a body after the head's over-read bytes; it is not read here.
    /// </summary>
    public static bool TryCreate(GitRequestHead head, Stream bodySource, string admittedHost, out ApiTarget? target, out HttpRequestMessage? request)
    {
        ArgumentNullException.ThrowIfNull(head);
        ArgumentNullException.ThrowIfNull(bodySource);
        ArgumentException.ThrowIfNullOrEmpty(admittedHost);
        target = null;
        request = null;

        if (head.Version != "HTTP/1.1" || head.Method is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE")) return false;
        if (!TryTarget(head.Target, admittedHost, out var originForm, out var pathAndQuery)) return false;
        if (!TryHeaders(head, admittedHost, originForm, out var headers)) return false;
        // With no body, a byte behind the head is another request: refused, rather than left to be read as one.
        if (headers.Length is null or 0 && !headers.Chunked && head.After.Length > 0) return false;
        if (UpstreamUri(admittedHost, pathAndQuery) is not { } upstream) return false;

        var message = new HttpRequestMessage(new HttpMethod(head.Method), upstream)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        HttpContent? content = headers.Chunked ? GitRequestContent.ForChunked(head.After, bodySource)
            : headers.Length is { } length ? GitRequestContent.ForLength(head.After, bodySource, length)
            : null;
        foreach (var (name, value) in headers.Forward)
        {
            if (message.Headers.TryAddWithoutValidation(name, value)) continue;
            // A content header (a GET may carry a Content-Type) needs a content to ride on: an empty one is a body of no bytes.
            content ??= new ByteArrayContent([]);
            content.Headers.TryAddWithoutValidation(name, value);
        }
        message.Content = content;
        // Consumed locally, never a workspace value: the upstream request pins the flag off and carries no Expect header.
        message.Headers.ExpectContinue = false;

        var path = pathAndQuery.IndexOf('?') is var q and >= 0 ? pathAndQuery[..q] : pathAndQuery;
        var operation = path == "/graphql" ? GitOperation.GraphQl
            : head.Method is "GET" or "HEAD" ? GitOperation.ApiRead
            : GitOperation.ApiWrite;
        target = new ApiTarget(admittedHost, upstream, RepositoryOf(path), operation, originForm, headers.ExpectContinue);
        request = message;
        return true;
    }

    /// <summary>
    /// The upstream URI for a path and query that passed <see cref="IsTarget"/>, or null when they do not make one at
    /// <paramref name="host"/>. The path and query are never normalised, so what was checked is what is sent.
    /// </summary>
    internal static Uri? UpstreamUri(string host, string pathAndQuery) =>
        Uri.TryCreate($"https://{host}{pathAndQuery}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.Host == host && uri.Port == 443 && uri.UserInfo.Length == 0
            ? uri
            : null;

    /// <summary>Whether a path and query may be sent with a credential: a path, printable ASCII, no fragment or backslash, and no <c>.</c>
    /// or <c>..</c> segment of the path, encoded or not, behind a slash or an encoded one.</summary>
    internal static bool IsTarget(string pathAndQuery)
    {
        if (!pathAndQuery.StartsWith('/') || !pathAndQuery.All(c => c is > ' ' and <= '~' and not ('#' or '\\'))) return false;
        var q = pathAndQuery.IndexOf('?');
        var path = (q < 0 ? pathAndQuery : pathAndQuery[..q])
            .Replace("%2e", ".", StringComparison.OrdinalIgnoreCase)
            .Replace("%2f", "/", StringComparison.OrdinalIgnoreCase)
            .Replace("%5c", "/", StringComparison.OrdinalIgnoreCase);
        return !path.Split('/').Any(s => s is "." or "..");
    }

    // The proxy's form, http://{host}:443 and a path, or a path alone (whose host is its Host header's, checked with the headers).
    private static bool TryTarget(string target, string host, out bool originForm, out string pathAndQuery)
    {
        originForm = target.StartsWith('/');
        pathAndQuery = target;
        if (originForm) return !target.StartsWith("//", StringComparison.Ordinal) && IsTarget(target);

        const string scheme = "http://";
        if (!target.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;
        var rest = target[scheme.Length..];
        // The authority is compared whole, so no userinfo, port or spelling but the one can stand in it.
        var authority = $"{host}:443";
        if (!rest.StartsWith(authority, StringComparison.Ordinal)) return false;
        pathAndQuery = rest[authority.Length..];
        return IsTarget(pathAndQuery);
    }

    private sealed record Headers(long? Length, bool Chunked, bool ExpectContinue, IReadOnlyList<KeyValuePair<string, string>> Forward);

    private static bool TryHeaders(GitRequestHead head, string host, bool originForm, out Headers headers)
    {
        headers = null!;
        // A Connection header nominates further names as hop-by-hop, wherever it stands.
        var nominated = head.Headers.Where(h => h.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase))
            .SelectMany(h => h.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var hosts = 0;
        string? length = null, coding = null, encoding = null;
        var expectContinue = false;
        var forward = new List<KeyValuePair<string, string>>();
        foreach (var header in head.Headers)
        {
            var (name, value) = (header.Key.ToLowerInvariant(), header.Value.Trim(' '));
            switch (name)
            {
                case "host":
                    hosts++;
                    if (value != host && value != $"{host}:443") return false;
                    continue;
                case "cookie":
                    return false;
                case "content-length":
                    if (length is not null) return false;
                    length = value;
                    continue;
                case "transfer-encoding":
                    if (coding is not null) return false;
                    coding = value;
                    continue;
                case "content-encoding":
                    if (encoding is not null) return false;
                    encoding = value;
                    if (!value.Equals("gzip", StringComparison.OrdinalIgnoreCase) && !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) return false;
                    break;
                case "expect":
                    expectContinue |= value.Equals("100-continue", StringComparison.OrdinalIgnoreCase);
                    continue;
                // The workspace's credential is never forwarded: the gate attaches the connection's own.
                case "authorization":
                case "connection":
                case "keep-alive":
                case "te":
                case "trailer":
                case "upgrade":
                    continue;
            }
            if (name.StartsWith("proxy-", StringComparison.Ordinal) || nominated.Contains(name)) continue;
            forward.Add(header);
        }

        if (originForm && hosts != 1) return false;
        if (length is not null && coding is not null) return false;
        if (coding is not null && !coding.Equals("chunked", StringComparison.OrdinalIgnoreCase)) return false;
        long? declared = null;
        if (length is not null)
        {
            if (length.Length is 0 or > 19 || !length.All(char.IsAsciiDigit)
                || !long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var read)) return false;
            declared = read;
        }
        headers = new Headers(declared, coding is not null, expectContinue, forward);
        return true;
    }

    // The audit identity: the owner and repository of /repos/{owner}/{repository}, in one spelling; null where the path names none.
    private static string? RepositoryOf(string path)
    {
        var segments = path.Split('/');
        if (segments.Length < 4 || segments[1] != "repos") return null;
        var (owner, name) = (segments[2], segments[3]);
        if (name.EndsWith(".git", StringComparison.Ordinal)) name = name[..^4];
        return IsName(owner) && IsName(name) ? $"{owner}/{name}".ToLowerInvariant() : null;
    }

    private static bool IsName(string s) => s.Length is > 0 and <= MaxName && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
