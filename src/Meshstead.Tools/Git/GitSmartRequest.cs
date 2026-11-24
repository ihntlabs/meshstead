using System.Net;
using Meshstead.Connections;

namespace Meshstead.Tools.Git;

/// <summary>
/// A brokered request's classified target: which provider admitted it, which operation it carries, whether it is a discovery or a
/// service POST, the audit repository identity, the one canonical upstream HTTPS URI, and whether the workspace asked for a local
/// <c>100-continue</c> (never forwarded upstream).
/// </summary>
public sealed record GitRequestTarget(
    IGitConnectionKind Provider,
    GitOperation Operation,
    bool Discovery,
    string Repository,
    Uri UpstreamUri,
    bool ExpectContinue);

/// <summary>
/// The Git smart-HTTP classifier: decides whether one bounded workspace head is exactly one of the spec's four rows - fetch/push
/// discovery and upload/receive-pack POST - and builds the upstream request for it. The target must be HTTP/1.1 absolute-form
/// <c>http://provider:443</c> with no userinfo or fragment, no encoded separators, dot segments, suffixes, or extra query; the
/// upstream <see cref="System.Net.Http.HttpRequestMessage"/> is HTTP/1.1 exact against the one canonical HTTPS URI, carries the
/// header allowlist (Git-Protocol and Accept-Encoding unchanged, Content-Encoding only gzip/identity, Expect consumed locally,
/// workspace Host replaced, caller Authorization/Cookie refused), and attaches a <see cref="GitRequestContent"/> for a service POST.
/// Discovery has no content, and a pipelined byte after it refuses the request. Every refusal is one fixed sentence: no request
/// text is ever echoed.
/// </summary>
public static class GitSmartRequest
{
    /// <summary>The one refusal sentence, the same words the wire's <c>GitRefused</c> answer uses.</summary>
    public const string NotAllowlisted = "the request is not an allowlisted Git smart-HTTP operation";

    /// <summary>
    /// Classifies <paramref name="head"/> for <paramref name="provider"/>, or refuses it. On acceptance <paramref name="target"/>
    /// and <paramref name="request"/> are set and the caller attaches the credential; on refusal they are null and
    /// <paramref name="refusal"/> is the fixed sentence. <paramref name="bodySource"/> supplies the POST body after the head's
    /// over-read bytes; it is not read during classification.
    /// </summary>
    public static bool TryCreate(
        GitRequestHead head,
        Stream bodySource,
        IGitConnectionKind provider,
        out GitRequestTarget? target,
        out HttpRequestMessage? request,
        out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(head);
        ArgumentNullException.ThrowIfNull(bodySource);
        ArgumentNullException.ThrowIfNull(provider);
        target = null;
        request = null;
        refusal = null;

        if (head.Version != "HTTP/1.1" ||
            !TryTarget(head.Target, provider.GitHost, out var operation, out var discovery, out var upstream, out var repository))
        {
            refusal = NotAllowlisted;
            return false;
        }

        // The row is its method too: discovery is GET, a service POST is POST.
        if (head.Method != (discovery ? "GET" : "POST"))
        {
            refusal = NotAllowlisted;
            return false;
        }

        // One pass over the headers: workspace Authorization/Cookie refuse the request; framing headers are collected for
        // validation; the allowlist is gathered for forwarding; everything else - Host, Connection, Upgrade,
        // Proxy-Authorization, anything unknown - is dropped without a verdict.
        string? contentLength = null;
        var contentLengths = 0;
        string? transferEncoding = null;
        var transferEncodings = 0;
        string? contentEncoding = null;
        var contentEncodings = 0;
        string? contentType = null;
        var contentTypes = 0;
        var expectContinue = false;
        var forward = new List<KeyValuePair<string, string>>();
        foreach (var (name, value) in head.Headers)
        {
            switch (name.ToLowerInvariant())
            {
                case "authorization":
                case "cookie":
                    refusal = NotAllowlisted;
                    return false;
                case "content-length":
                    contentLengths++;
                    contentLength = value;
                    break;
                case "transfer-encoding":
                    transferEncodings++;
                    transferEncoding = value;
                    break;
                case "content-encoding":
                    contentEncodings++;
                    contentEncoding = value;
                    break;
                case "content-type":
                    contentTypes++;
                    contentType = value;
                    break;
                case "expect":
                    if (value.Equals("100-continue", StringComparison.OrdinalIgnoreCase)) expectContinue = true;
                    break;
                case "accept":
                case "accept-encoding":
                case "git-protocol":
                case "user-agent":
                case "cache-control":
                case "pragma":
                case "if-modified-since":
                case "if-none-match":
                    forward.Add(new KeyValuePair<string, string>(name.ToLowerInvariant(), value));
                    break;
            }
        }

        // Discovery is bodyless and contentless: any framing, media type, or coding - or a pipelined byte - is not the row.
        if (discovery && (contentLengths > 0 || transferEncodings > 0 || contentTypes > 0 || contentEncodings > 0 || head.After.Length > 0))
        {
            refusal = NotAllowlisted;
            return false;
        }

        long length = 0;
        var chunked = false;
        if (!discovery)
        {
            // A service POST names its media type exactly and frames its body with exactly one valid Content-Length or a
            // final, sole chunked coding; ambiguous or conflicting framing is refused.
            if (contentTypes != 1 ||
                contentType != (operation == GitOperation.Fetch
                    ? "application/x-git-upload-pack-request"
                    : "application/x-git-receive-pack-request"))
            {
                refusal = NotAllowlisted;
                return false;
            }

            if (contentLengths > 0 && transferEncodings > 0)
            {
                refusal = NotAllowlisted;
                return false;
            }

            if (contentLengths > 1 || transferEncodings > 1)
            {
                refusal = NotAllowlisted;
                return false;
            }

            if (contentEncodings > 1)
            {
                refusal = NotAllowlisted;
                return false;
            }

            if (contentEncoding != null &&
                !contentEncoding.Equals("gzip", StringComparison.OrdinalIgnoreCase) &&
                !contentEncoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
            {
                refusal = NotAllowlisted;
                return false;
            }

            if (contentLengths == 1)
            {
                if (contentLength!.Length == 0 || contentLength.Length > 19 || !contentLength.All(char.IsAsciiDigit) ||
                    !long.TryParse(contentLength, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out length))
                {
                    refusal = NotAllowlisted;
                    return false;
                }
            }
            else if (transferEncodings == 1)
            {
                if (!transferEncoding!.Equals("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    refusal = NotAllowlisted;
                    return false;
                }

                chunked = true;
            }
            else
            {
                refusal = NotAllowlisted;
                return false;
            }
        }

        var message = new HttpRequestMessage(new HttpMethod(head.Method), upstream)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        foreach (var (name, value) in forward)
            message.Headers.TryAddWithoutValidation(name, value);
        // Consumed locally, never a workspace value: the upstream request pins the flag off and carries no Expect header.
        message.Headers.ExpectContinue = false;

        if (!discovery)
        {
            var content = chunked
                ? GitRequestContent.ForChunked(head.After, bodySource)
                : GitRequestContent.ForLength(head.After, bodySource, length);
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            if (contentEncoding != null) content.Headers.TryAddWithoutValidation("Content-Encoding", contentEncoding);
            message.Content = content;
        }

        target = new GitRequestTarget(provider, operation, discovery, repository, upstream, expectContinue);
        request = message;
        return true;
    }

    /// <summary>
    /// Whether <paramref name="target"/> is one of the four rows for <paramref name="host"/>: HTTP absolute-form, no userinfo or
    /// fragment, the canonical host with an explicit 443, a path of two owner/repository-name segments under <c>info/refs</c> or a
    /// service name with no suffix, and - for discovery - exactly the expected <c>service</c> query. No percent-encoding or dot
    /// segment survives the name grammar. On acceptance the one canonical HTTPS URI is built from the validated pieces, so
    /// validation and forwarding cannot disagree, and the audit repository is the lowercased owner/repository without one optional
    /// <c>.git</c>.
    /// </summary>
    private static bool TryTarget(
        string target, string host,
        out GitOperation operation, out bool discovery, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? upstream, out string repository)
    {
        operation = GitOperation.Fetch;
        discovery = false;
        upstream = null;
        repository = "";

        if (target.Contains('#')) return false;
        const string scheme = "http://";
        if (!target.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;
        var rest = target[scheme.Length..];
        var slash = rest.IndexOf('/');
        if (slash < 0) return false;
        var authority = rest[..slash];
        var pathAndQuery = rest[slash..];

        // No userinfo ever: an '@' in the authority is refused, not parsed around.
        if (authority.Contains('@')) return false;
        var colon = authority.IndexOf(':');
        if (colon < 0) return false;
        var name = authority[..colon];
        var portText = authority[(colon + 1)..];
        // The provider's host is one canonical DNS spelling; the port is exactly 443 in decimal, no leading zero games.
        if (name != host) return false;
        if (portText.Length is 0 or > 5 || portText[0] == '0' || !portText.All(char.IsAsciiDigit)) return false;
        if (int.Parse(portText, System.Globalization.CultureInfo.InvariantCulture) != 443) return false;

        var q = pathAndQuery.IndexOf('?');
        var query = q >= 0 ? pathAndQuery[(q + 1)..] : null;
        var path = q >= 0 ? pathAndQuery[..q] : pathAndQuery;
        if (path.Length == 0 || path[0] != '/') return false;
        var segments = path[1..].Split('/');
        if (segments.Any(s => s.Length == 0 || !s.All(IsNameChar) || s is "." or "..")) return false;

        string service;
        if (segments.Length == 4 && segments[2] == "info" && segments[3] == "refs")
        {
            discovery = true;
            if (query is null) return false;
            service = query switch
            {
                "service=git-upload-pack" => "git-upload-pack",
                "service=git-receive-pack" => "git-receive-pack",
                _ => "",
            };
            if (service.Length == 0) return false;
        }
        else if (segments.Length == 3 && query is null)
        {
            service = segments[2] switch
            {
                "git-upload-pack" => "git-upload-pack",
                "git-receive-pack" => "git-receive-pack",
                _ => "",
            };
            if (service.Length == 0) return false;
        }
        else
        {
            return false;
        }

        operation = service == "git-upload-pack" ? GitOperation.Fetch : GitOperation.Push;
        var repo = segments[1];
        if (repo.EndsWith(".git", StringComparison.Ordinal)) repo = repo[..^4];
        if (repo.Length == 0) return false;
        repository = string.Concat(segments[0], "/", repo).ToLowerInvariant();
        upstream = new Uri($"https://{host}{path}{(discovery ? "?" + query : "")}");
        return true;
    }

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.';
}
