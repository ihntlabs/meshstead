using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;

namespace Meshstead.Secrets;

internal enum SecretSubstitutionLocation
{
    Header = 0,
    Url = 1,
    Body = 2,
}

internal enum SecretPlaceholderCheckResult
{
    Ok = 0,
    NoLease = 1,
    HostMismatch = 2,
    LocationNotAllowed = 3,
}

internal sealed record ParsedSecretRequestHead(
    string Method,
    string PathAndQuery,
    long? DeclaredLength,
    bool Chunked,
    bool ExpectContinue,
    string? ContentType,
    string? ContentEncoding,
    IReadOnlyList<KeyValuePair<string, string>> ForwardHeaders);

/// <summary>
/// Pure helper for validating and substituting host-bound secret placeholders across request targets, headers
/// (including Basic auth base64 credentials), and bounded text bodies.
/// </summary>
internal static class SecretPlaceholderSubstitution
{
    public static bool TrySubstituteText(
        string input,
        string admittedHost,
        IReadOnlyList<SecretInjectionEntry> entries,
        SecretSubstitutionLocation location,
        out string output,
        out SecretPlaceholderCheckResult failure) =>
        TrySubstituteText(
            input, admittedHost, entries, location, resolvedSecrets: null, allowUnresolvedEphemeral: false,
            substitutedValues: null, out output, out failure);

    private static bool TrySubstituteText(
        string input,
        string admittedHost,
        IReadOnlyList<SecretInjectionEntry> entries,
        SecretSubstitutionLocation location,
        IReadOnlyDictionary<string, string>? resolvedSecrets,
        bool allowUnresolvedEphemeral,
        List<string>? substitutedValues,
        out string output,
        out SecretPlaceholderCheckResult failure)
    {
        output = input;
        failure = SecretPlaceholderCheckResult.Ok;
        if (string.IsNullOrEmpty(input) || !input.Contains(UserSecretRules.PlaceholderPrefix, StringComparison.Ordinal))
            return true;

        var current = input;
        foreach (var entry in entries)
        {
            if (!current.Contains(entry.Placeholder, StringComparison.Ordinal))
                continue;
            if (!entry.AllowsHost(admittedHost))
            {
                failure = SecretPlaceholderCheckResult.HostMismatch;
                return false;
            }
            if (!entry.AllowsLocation(location))
            {
                failure = SecretPlaceholderCheckResult.LocationNotAllowed;
                return false;
            }
            if (entry.IsEphemeral)
            {
                if (resolvedSecrets is null || !resolvedSecrets.TryGetValue(entry.Placeholder, out var resolvedValue))
                {
                    if (allowUnresolvedEphemeral) continue;
                    return false;
                }
                current = current.Replace(entry.Placeholder, resolvedValue, StringComparison.Ordinal);
                substitutedValues?.Add(resolvedValue);
            }
            else
            {
                current = current.Replace(entry.Placeholder, entry.RealValue, StringComparison.Ordinal);
                substitutedValues?.Add(entry.RealValue);
            }
        }

        output = current;
        return true;
    }

    private static bool TryDecodeBasicAuth(string headerName, string headerValue, out string decoded)
    {
        decoded = "";
        if (!headerName.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
            || !headerValue.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return false;

        var tokenPart = headerValue[6..].Trim();
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(tokenPart));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static bool TrySubstituteHeaderValue(
        string headerName,
        string headerValue,
        string admittedHost,
        IReadOnlyList<SecretInjectionEntry> entries,
        out string output,
        out SecretPlaceholderCheckResult failure) =>
        TrySubstituteHeaderValue(
            headerName, headerValue, admittedHost, entries, resolvedSecrets: null, allowUnresolvedEphemeral: false,
            substitutedValues: null, substitutedBasicCredentials: null, out output, out failure);

    private static bool TrySubstituteHeaderValue(
        string headerName,
        string headerValue,
        string admittedHost,
        IReadOnlyList<SecretInjectionEntry> entries,
        IReadOnlyDictionary<string, string>? resolvedSecrets,
        bool allowUnresolvedEphemeral,
        List<string>? substitutedValues,
        List<string>? substitutedBasicCredentials,
        out string output,
        out SecretPlaceholderCheckResult failure)
    {
        output = headerValue;
        failure = SecretPlaceholderCheckResult.Ok;

        if (TryDecodeBasicAuth(headerName, headerValue, out var decoded))
        {
            if (!TrySubstituteText(
                    decoded, admittedHost, entries, SecretSubstitutionLocation.Header, resolvedSecrets,
                    allowUnresolvedEphemeral, substitutedValues, out var substitutedDecoded, out failure))
                return false;
            if (!string.Equals(decoded, substitutedDecoded, StringComparison.Ordinal))
            {
                substitutedBasicCredentials?.Add(substitutedDecoded);
                output = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(substitutedDecoded));
                return true;
            }
        }

        return TrySubstituteText(
            headerValue, admittedHost, entries, SecretSubstitutionLocation.Header, resolvedSecrets,
            allowUnresolvedEphemeral, substitutedValues, out output, out failure);
    }

    public static IReadOnlyList<SecretInjectionEntry> FindMatchedEphemeralEntries(
        string pathAndQuery,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? bodyText,
        IReadOnlyList<SecretInjectionEntry> entries)
    {
        List<SecretInjectionEntry>? matched = null;
        HashSet<string>? seen = null;

        void Scan(string? text, SecretSubstitutionLocation location)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains(UserSecretRules.PlaceholderPrefix, StringComparison.Ordinal))
                return;
            foreach (var entry in entries)
            {
                if (!entry.IsEphemeral || !entry.AllowsLocation(location)) continue;
                if (seen?.Contains(entry.Placeholder) == true) continue;
                if (!text.Contains(entry.Placeholder, StringComparison.Ordinal)) continue;
                matched ??= [];
                seen ??= new HashSet<string>(StringComparer.Ordinal);
                seen.Add(entry.Placeholder);
                matched.Add(entry);
            }
        }

        // Ephemeral OAuth entries are strictly header-only; scan headers (and keep location guard on all calls).
        Scan(pathAndQuery, SecretSubstitutionLocation.Url);
        foreach (var (name, value) in headers)
        {
            if (TryDecodeBasicAuth(name, value, out var decoded))
                Scan(decoded, SecretSubstitutionLocation.Header);
            Scan(value, SecretSubstitutionLocation.Header);
        }
        Scan(bodyText, SecretSubstitutionLocation.Body);

        return matched ?? [];
    }

    public static SecretPlaceholderCheckResult ValidateAll(
        string admittedHost,
        string pathAndQuery,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? bodyText,
        IReadOnlyList<SecretInjectionEntry> entries)
    {
        if (entries.Count == 0)
            return SecretPlaceholderCheckResult.NoLease;

        if (!TrySubstituteText(
                pathAndQuery, admittedHost, entries, SecretSubstitutionLocation.Url, resolvedSecrets: null,
                allowUnresolvedEphemeral: true, substitutedValues: null, out _, out var failure)
            && failure != SecretPlaceholderCheckResult.Ok)
            return failure;

        foreach (var (name, value) in headers)
        {
            if (!TrySubstituteHeaderValue(
                    name, value, admittedHost, entries, resolvedSecrets: null, allowUnresolvedEphemeral: true,
                    substitutedValues: null, substitutedBasicCredentials: null, out _, out failure)
                && failure != SecretPlaceholderCheckResult.Ok)
                return failure;
        }

        if (bodyText is not null
            && !TrySubstituteText(
                bodyText, admittedHost, entries, SecretSubstitutionLocation.Body, resolvedSecrets: null,
                allowUnresolvedEphemeral: true, substitutedValues: null, out _, out failure)
            && failure != SecretPlaceholderCheckResult.Ok)
            return failure;

        return SecretPlaceholderCheckResult.Ok;
    }

    public static bool TryBuildUpstreamRequest(
        string admittedHost,
        ParsedSecretRequestHead parsed,
        byte[]? bufferedBodyBytes,
        string? bufferedBodyText,
        Stream bodyStream,
        ReadOnlyMemory<byte> trailingBytes,
        IReadOnlyList<SecretInjectionEntry> entries,
        out HttpRequestMessage? request,
        out Uri? upstreamUri,
        out SecretPlaceholderCheckResult failure,
        out SecretResponseScrubber? responseScrubber,
        IReadOnlyDictionary<string, string>? resolvedSecrets = null)
    {
        request = null;
        upstreamUri = null;
        failure = SecretPlaceholderCheckResult.Ok;
        responseScrubber = null;

        var substitutedValues = new List<string>();
        var substitutedBasicCredentials = new List<string>();

        if (!TrySubstituteText(
                parsed.PathAndQuery, admittedHost, entries, SecretSubstitutionLocation.Url, resolvedSecrets,
                allowUnresolvedEphemeral: false, substitutedValues, out var subPathAndQuery, out failure))
            return false;
        if (subPathAndQuery.IndexOfAny(['\r', '\n']) >= 0)
            return false;

        upstreamUri = ApiRequest.UpstreamUri(admittedHost, subPathAndQuery);
        if (upstreamUri is null)
            return false;

        var message = new HttpRequestMessage(new HttpMethod(parsed.Method), upstreamUri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        HttpContent? content = null;
        if (bufferedBodyText is not null)
        {
            if (!TrySubstituteText(
                    bufferedBodyText, admittedHost, entries, SecretSubstitutionLocation.Body, resolvedSecrets,
                    allowUnresolvedEphemeral: false, substitutedValues, out var subBodyText, out failure))
            {
                message.Dispose();
                return false;
            }
            content = new ByteArrayContent(Encoding.UTF8.GetBytes(subBodyText));
        }
        else if (bufferedBodyBytes is not null)
        {
            content = new ByteArrayContent(bufferedBodyBytes);
        }
        else if (parsed.Chunked)
        {
            content = GitRequestContent.ForChunked(trailingBytes, bodyStream);
        }
        else if (parsed.DeclaredLength is { } len)
        {
            content = GitRequestContent.ForLength(trailingBytes, bodyStream, len);
        }

        foreach (var (name, value) in parsed.ForwardHeaders)
        {
            if (!TrySubstituteHeaderValue(
                    name, value, admittedHost, entries, resolvedSecrets, allowUnresolvedEphemeral: false,
                    substitutedValues, substitutedBasicCredentials, out var subVal, out failure)
                || subVal.IndexOfAny(['\r', '\n']) >= 0)
            {
                content?.Dispose();
                message.Dispose();
                return false;
            }

            if (message.Headers.TryAddWithoutValidation(name, subVal))
                continue;

            content ??= new ByteArrayContent([]);
            content.Headers.TryAddWithoutValidation(name, subVal);
        }

        responseScrubber = SecretResponseScrubber.TryCreate(substitutedValues, substitutedBasicCredentials);
        if (responseScrubber is not null)
        {
            // Ask upstream for uncompressed responses when secrets were substituted so scrubbing stays transparent.
            message.Headers.Remove("Accept-Encoding");
            message.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        }

        message.Content = content;
        message.Headers.ExpectContinue = false;
        request = message;
        return true;
    }
}

/// <summary>
/// Out-of-VM plain-HTTP-to-HTTPS broker for host-bound saved secrets: receives plain HTTP on port 443 from the sandbox proxy,
/// validates that any placeholder belongs to <c>admittedHost</c>, atomically substitutes the real credential under the egress gate,
/// and sends one HTTPS request through <see cref="IGitUpstreamTransport"/> (never following redirects, never leaking across hosts).
/// </summary>
public sealed class SecretHttpBroker(IGitUpstreamTransport transport, TimeProvider time)
{
    public const string UpstreamFailed = "the upstream host could not be reached";
    public const int MaxSubstitutableBodyBytes = 256 * 1024;

    private const string BadRequest = "400 Bad Request";
    private const string Forbidden = "403 Forbidden";
    private const string BadGateway = "502 Bad Gateway";

    public async Task ServeAsync(Stream workspace, EgressConnection connection, TimeSpan idle, CancellationToken stopping)
    {
        var end = EgressEnd.Closed;
        var responded = false;
        var headRead = false;
        var admittedHost = connection.SecretInjectionHost ?? "localhost";
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(stopping, connection.Cut);
        using var quiet = new GitHttpBroker.Quiet(idle, time);
        var io = new GitHttpBroker.CountingStream(workspace, connection, idle, time, quiet);
        var writer = new GitResponseWriter(admittedHost, time, idle, UpstreamFailed);

        try
        {
            io.ApplyIdle = false;
            var head = await GitRequestHeadReader.ReadAsync(io, idle, time, bound.Token);
            io.ApplyIdle = true;
            headRead = head is not null;
            if (head is null)
            {
                GitHttpBroker.RecordRefusal(connection, EgressRefusal.BadRequest);
                await writer.RefuseAsync(io, BadRequest, EgressWire.Says(EgressRefusal.BadRequest), stopping);
                responded = true;
                return;
            }

            if (connection.SecretInjectionHost is null || !TryParseHead(head, admittedHost, out var parsed) || parsed is null)
            {
                GitHttpBroker.RecordRefusal(connection, EgressRefusal.BadRequest);
                await writer.RefuseAsync(io, BadRequest, EgressWire.Says(EgressRefusal.BadRequest), stopping);
                responded = true;
                return;
            }

            byte[]? bufferedBodyBytes = null;
            string? bufferedBodyText = null;
            var bodyBuffered = false;
            if (ShouldBufferBody(parsed))
            {
                if (parsed.ExpectContinue)
                    await writer.WriteContinueAsync(io, stopping);

                var (ok, bodyBytes, _) = await UnattendedGitGuard.ReadBoundedBodyAsync(head, io, MaxSubstitutableBodyBytes, bound.Token);
                if (!ok)
                {
                    GitHttpBroker.RecordRefusal(connection, EgressRefusal.BadRequest);
                    await writer.RefuseAsync(io, BadRequest, EgressWire.Says(EgressRefusal.BadRequest), stopping);
                    responded = true;
                    return;
                }

                bufferedBodyBytes = bodyBytes;
                bufferedBodyText = Encoding.UTF8.GetString(bodyBytes);
                bodyBuffered = true;
            }

            var check = connection.ValidateSecretPlaceholders(admittedHost, parsed.PathAndQuery, parsed.ForwardHeaders, bufferedBodyText);
            if (check == SecretPlaceholderCheckResult.HostMismatch)
            {
                GitHttpBroker.RecordRefusal(connection, EgressRefusal.SecretHostMismatch);
                await writer.RefuseAsync(io, Forbidden, EgressWire.Says(EgressRefusal.SecretHostMismatch), stopping);
                responded = true;
                return;
            }
            if (check == SecretPlaceholderCheckResult.LocationNotAllowed)
            {
                GitHttpBroker.RecordRefusal(connection, EgressRefusal.SecretLocationNotAllowed);
                await writer.RefuseAsync(io, Forbidden, EgressWire.Says(EgressRefusal.SecretLocationNotAllowed), stopping);
                responded = true;
                return;
            }
            if (check == SecretPlaceholderCheckResult.NoLease)
            {
                GitHttpBroker.RecordRefusal(connection, EgressRefusal.HttpNotOpen);
                await writer.RefuseAsync(io, BadGateway, UpstreamFailed, stopping);
                responded = true;
                return;
            }

            Dictionary<string, string>? resolvedSecrets = null;
            var matchedEphemeral = connection.MatchedEphemeralSecretEntries(parsed.PathAndQuery, parsed.ForwardHeaders, bufferedBodyText);
            if (matchedEphemeral.Count > 0)
            {
                resolvedSecrets = new Dictionary<string, string>(matchedEphemeral.Count, StringComparer.Ordinal);
                foreach (var entry in matchedEphemeral)
                {
                    var result = await entry.EphemeralSource!.ResolveAsync(bound.Token);
                    if (!result.Succeeded || result.Secret is null)
                    {
                        GitHttpBroker.RecordRefusal(connection, EgressRefusal.SecretRefreshFailed);
                        await WriteUtf8RefusalAsync(io, BadGateway, EgressWire.Says(EgressRefusal.SecretRefreshFailed), stopping);
                        responded = true;
                        return;
                    }
                    resolvedSecrets[entry.Placeholder] = result.Secret.Value;
                }
            }

            var opened = connection.Open();
            if (opened.Refused is { } why)
            {
                await writer.RefuseAsync(io, BadGateway, EgressWire.Says(why, opened.Figure), stopping);
                responded = true;
                end = connection.End ?? EgressEnd.Closed;
                return;
            }

            if (!connection.TryBuildSubstitutedSecretRequest(
                    admittedHost, parsed, bufferedBodyBytes, bufferedBodyText, io, head.After,
                    out var upstreamRequest, out var upstreamUri, out var failure, out var responseScrubber, resolvedSecrets)
                || upstreamRequest is null
                || upstreamUri is null)
            {
                if (failure == SecretPlaceholderCheckResult.HostMismatch)
                {
                    await writer.RefuseAsync(io, Forbidden, EgressWire.Says(EgressRefusal.SecretHostMismatch), stopping);
                }
                else if (failure == SecretPlaceholderCheckResult.LocationNotAllowed)
                {
                    await writer.RefuseAsync(io, Forbidden, EgressWire.Says(EgressRefusal.SecretLocationNotAllowed), stopping);
                }
                else
                {
                    await writer.RefuseAsync(io, BadGateway, UpstreamFailed, stopping);
                }
                responded = true;
                end = connection.End ?? EgressEnd.Closed;
                return;
            }

            using (upstreamRequest)
            {
                io.GoLive();
                using var client = GitHttpBroker.NewClient(transport.Create());
                if (parsed.ExpectContinue && !bodyBuffered)
                    await writer.WriteContinueAsync(io, stopping);

                HttpResponseMessage response;
                try
                {
                    using var headerWait = CancellationTokenSource.CreateLinkedTokenSource(bound.Token, quiet.Token);
                    response = await client.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, headerWait.Token);
                }
                catch (Exception e) when (e is HttpRequestException or IOException or SocketException or OperationCanceledException
                                              or ObjectDisposedException)
                {
                    if (bound.IsCancellationRequested)
                    {
                        end = GitHttpBroker.EndOf(connection, EgressRefusal.BadRequest, stopping, io, headRead, responded);
                        return;
                    }
                    if (quiet.Lapsed)
                    {
                        end = EgressEnd.Idle;
                        return;
                    }
                    await writer.RefuseAsync(io, BadGateway, UpstreamFailed, stopping);
                    responded = true;
                    return;
                }

                using (response)
                {
                    end = responseScrubber is not null
                        ? await writer.WriteScrubbedAsync(response, upstreamUri, io, upstreamRequest.Method, responseScrubber, bound.Token)
                        : await writer.WriteAsync(response, upstreamUri, io, upstreamRequest.Method, rewriteLocationTo: null, bound.Token);
                    responded = true;
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            end = GitHttpBroker.EndOf(connection, EgressRefusal.BadRequest, stopping, io, headRead, responded);
        }
        finally
        {
            if (responded)
            {
                try
                {
                    await writer.DrainAsync(io, bound.Token);
                }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                }
            }
            connection.Ended(end);
            io.Dispose();
        }
    }

    internal static bool TryParseHead(GitRequestHead head, string admittedHost, out ParsedSecretRequestHead? parsed)
    {
        parsed = null;
        if (head.Version != "HTTP/1.1"
            || head.Method is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS"))
            return false;

        if (!TryTarget(head.Target, admittedHost, out var originForm, out var pathAndQuery))
            return false;

        var nominated = head.Headers
            .Where(h => h.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase))
            .SelectMany(h => h.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var hosts = 0;
        string? lengthText = null;
        string? coding = null;
        string? contentType = null;
        string? contentEncoding = null;
        var expectContinue = false;
        var forward = new List<KeyValuePair<string, string>>();

        foreach (var header in head.Headers)
        {
            var name = header.Key.ToLowerInvariant();
            var value = header.Value.Trim(' ');
            switch (name)
            {
                case "host":
                    hosts++;
                    if (!string.Equals(value, admittedHost, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(value, $"{admittedHost}:443", StringComparison.OrdinalIgnoreCase))
                        return false;
                    continue;
                case "content-length":
                    if (lengthText is not null) return false;
                    lengthText = value;
                    continue;
                case "transfer-encoding":
                    if (coding is not null) return false;
                    coding = value;
                    continue;
                case "content-type":
                    contentType = value;
                    break;
                case "content-encoding":
                    if (contentEncoding is not null) return false;
                    contentEncoding = value;
                    break;
                case "expect":
                    expectContinue |= value.Equals("100-continue", StringComparison.OrdinalIgnoreCase);
                    continue;
                case "connection":
                case "keep-alive":
                case "te":
                case "trailer":
                case "upgrade":
                    continue;
            }
            if (name.StartsWith("proxy-", StringComparison.Ordinal) || nominated.Contains(name))
                continue;
            forward.Add(header);
        }

        if (originForm && hosts != 1) return false;
        if (lengthText is not null && coding is not null) return false;
        if (coding is not null && !coding.Equals("chunked", StringComparison.OrdinalIgnoreCase)) return false;

        long? declaredLength = null;
        if (lengthText is not null)
        {
            if (lengthText.Length is 0 or > 19 || !lengthText.All(char.IsAsciiDigit)
                || !long.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out var len))
                return false;
            declaredLength = len;
        }

        if (declaredLength is null or 0 && coding is null && head.After.Length > 0)
            return false;

        parsed = new ParsedSecretRequestHead(
            head.Method,
            pathAndQuery,
            declaredLength,
            coding is not null,
            expectContinue,
            contentType,
            contentEncoding,
            forward);
        return true;
    }

    internal static async Task WriteUtf8RefusalAsync(Stream workspace, string status, string sentence, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(sentence + "\n");
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await workspace.WriteAsync(head, ct);
        await workspace.WriteAsync(body, ct);
        await workspace.FlushAsync(ct);
    }

    private static bool TryTarget(string target, string host, out bool originForm, out string pathAndQuery)
    {
        originForm = target.StartsWith('/');
        pathAndQuery = target;
        if (originForm)
            return !target.StartsWith("//", StringComparison.Ordinal) && ApiRequest.IsTarget(target);

        const string scheme = "http://";
        if (!target.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = target[scheme.Length..];
        var authority = $"{host}:443";
        if (!rest.StartsWith(authority, StringComparison.OrdinalIgnoreCase))
            return false;
        pathAndQuery = rest[authority.Length..];
        return ApiRequest.IsTarget(pathAndQuery);
    }

    private static bool ShouldBufferBody(ParsedSecretRequestHead parsed)
    {
        var hasBody = parsed.Chunked || parsed.DeclaredLength is > 0;
        if (!hasBody) return false;
        if (parsed.DeclaredLength is > MaxSubstitutableBodyBytes) return false;
        if (!string.IsNullOrEmpty(parsed.ContentEncoding)
            && !parsed.ContentEncoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(parsed.ContentType)) return true;

        var mediaType = parsed.ContentType.Split(';')[0].Trim().ToLowerInvariant();
        return mediaType.StartsWith("text/", StringComparison.Ordinal)
            || mediaType is "application/json" or "application/x-www-form-urlencoded" or "application/xml"
            || mediaType.EndsWith("+json", StringComparison.Ordinal)
            || mediaType.EndsWith("+xml", StringComparison.Ordinal);
    }
}
