using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meshstead.Connections;
using Meshstead.Mcp;

namespace Meshstead.Tools.Mcp;

public sealed record McpOAuthDiscoveryResult(
    string? ResourceMetadataUrl,
    string AuthorizationServerIssuer,
    string AuthorizationEndpoint,
    string TokenEndpoint,
    string? RegistrationEndpoint,
    string? DefaultScopes,
    string? RevocationEndpoint = null);

public sealed record McpOAuthRegistrationResult(
    string ClientId,
    string? ClientSecret);

public sealed record McpOAuthTokenExchangeResult(
    string AccessToken,
    string? RefreshToken,
    int? ExpiresInSeconds,
    string? Scope,
    string? TokenType);

public sealed class McpOAuthDiscoveryException(string message) : Exception(message);

public sealed class McpOAuthExchangeException(string errorCode, string message, bool isInvalidGrant) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
    public bool IsInvalidGrant { get; } = isInvalidGrant;
}

public interface IMcpOAuthClient
{
    Task<McpOAuthDiscoveryResult> DiscoverAsync(Uri mcpEndpoint, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct);

    Task<McpOAuthRegistrationResult> RegisterClientAsync(
        Uri registrationEndpoint,
        Uri callbackUri,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct);

    Task<McpOAuthTokenExchangeResult> ExchangeCodeAsync(
        Uri tokenEndpoint,
        string clientId,
        string? clientSecret,
        string code,
        Uri redirectUri,
        string codeVerifier,
        string resource,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct);

    Task<McpOAuthTokenExchangeResult> RefreshTokenAsync(
        Uri tokenEndpoint,
        string clientId,
        string? clientSecret,
        string refreshToken,
        string resource,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct);

    Task<OAuthRevocationOutcome> RevokeTokenAsync(
        Uri revocationEndpoint,
        string? clientId,
        string? clientSecret,
        string token,
        string? tokenTypeHint,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct);
}

/// <summary>
/// SSRF-guarded OAuth 2.1 client for MCP servers implementing RFC 9728 (Protected Resource Metadata),
/// RFC 8414 (Authorization Server Metadata + OIDC fallback), RFC 7591 (Dynamic Client Registration),
/// PKCE S256, and RFC 8707 resource indicators.
/// </summary>
public sealed partial class McpOAuthClient(IConnectionTransport transport) : IMcpOAuthClient
{
    private const int MaxResponseBytes = 1_048_576;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    [GeneratedRegex(@"([a-zA-Z_][a-zA-Z0-9_-]*)\s*=\s*(?:""([^""]*)""|([^\s,]+))")]
    private static partial Regex WwwAuthParamRegex();

    public async Task<McpOAuthDiscoveryResult> DiscoverAsync(
        Uri mcpEndpoint,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct)
    {
        using var http = CreateClient(destinations);
        var canonicalResource = McpRules.CanonicalResourceUri(mcpEndpoint);

        // 1. Probe MCP endpoint to inspect 401 WWW-Authenticate (RFC 9728).
        string? resourceMetadataUrl = null;
        string? challengeScope = null;
        try
        {
            using var probeReq = new HttpRequestMessage(HttpMethod.Post, mcpEndpoint)
            {
                Content = new StringContent(
                    """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"meshstead","version":"1.0"}}}""",
                    Encoding.UTF8,
                    "application/json"),
            };
            probeReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            probeReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var probeRes = await SendAsync(http, probeReq, ct);
            if (probeRes.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                (resourceMetadataUrl, challengeScope) = ParseWwwAuthenticate(probeRes.Headers.WwwAuthenticate);
        }
        catch (McpOAuthDiscoveryException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Fall through to well-known probes if initial POST probe fails cleanly, unless transport refused SSRF.
            if (ex is FetchRefusedException fre)
                throw new McpOAuthDiscoveryException($"The MCP endpoint could not be reached securely: {fre.Message}");
        }

        // 2. Fetch RFC 9728 Protected Resource Metadata.
        JsonDocument? prmDoc = null;
        string? resolvedPrmUrl = null;
        var prmCandidates = BuildPrmCandidates(mcpEndpoint, resourceMetadataUrl);
        foreach (var candidate in prmCandidates)
        {
            if (!McpRules.TryNormalizeUrl(candidate, out var candidateUri, out _)) continue;
            prmDoc = await TryFetchJsonAsync(http, candidateUri, ct);
            if (prmDoc is not null)
            {
                resolvedPrmUrl = candidateUri.ToString();
                break;
            }
        }

        string? asIssuerCandidate = null;
        string? prmScopes = null;
        if (prmDoc is not null)
        {
            using (prmDoc)
            {
                var root = prmDoc.RootElement;
                if (root.TryGetProperty("resource", out var resProp) && resProp.ValueKind == JsonValueKind.String)
                {
                    var prmResource = resProp.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(prmResource)
                        && !ResourceMatches(prmResource, canonicalResource, mcpEndpoint))
                    {
                        throw new McpOAuthDiscoveryException(
                            "OAuth Protected Resource Metadata 'resource' does not match the configured MCP server URL.");
                    }
                }

                if (root.TryGetProperty("authorization_servers", out var authServers)
                    && authServers.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in authServers.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        {
                            asIssuerCandidate = item.GetString()!.Trim();
                            break;
                        }
                    }
                }

                if (root.TryGetProperty("scopes_supported", out var scopesEl) && scopesEl.ValueKind == JsonValueKind.Array)
                {
                    var scopes = scopesEl.EnumerateArray()
                        .Where(s => s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString()))
                        .Select(s => s.GetString()!.Trim())
                        .ToList();
                    if (scopes.Count > 0)
                        prmScopes = string.Join(' ', scopes);
                }
            }
        }

        var issuerBase = asIssuerCandidate ?? mcpEndpoint.GetLeftPart(UriPartial.Authority);
        if (!McpRules.TryNormalizeUrl(issuerBase, out var issuerUri, out var issuerErr))
            throw new McpOAuthDiscoveryException($"Discovered authorization server URL is invalid: {issuerErr}");

        // 3. Fetch RFC 8414 Authorization Server Metadata (with OIDC discovery fallback).
        JsonDocument? asDoc = null;
        foreach (var metaUrl in BuildAsMetadataCandidates(issuerUri))
        {
            if (!McpRules.TryNormalizeUrl(metaUrl, out var metaUri, out _)) continue;
            asDoc = await TryFetchJsonAsync(http, metaUri, ct);
            if (asDoc is not null) break;
        }

        if (asDoc is null)
            throw new McpOAuthDiscoveryException(
                "Could not discover OAuth 2.1 Authorization Server Metadata (RFC 8414 / OpenID Connect) for this MCP server.");

        using (asDoc)
        {
            var root = asDoc.RootElement;
            var metaIssuer = ReadRequiredString(root, "issuer", "Authorization server metadata is missing 'issuer'.");
            if (asIssuerCandidate is not null && !string.Equals(metaIssuer, asIssuerCandidate, StringComparison.Ordinal))
            {
                throw new McpOAuthDiscoveryException(
                    $"Authorization server metadata issuer \"{metaIssuer}\" does not match \"{asIssuerCandidate}\".");
            }

            var authEndpointRaw = ReadRequiredString(root, "authorization_endpoint", "Authorization server metadata is missing 'authorization_endpoint'.");
            var tokenEndpointRaw = ReadRequiredString(root, "token_endpoint", "Authorization server metadata is missing 'token_endpoint'.");
            var regEndpointRaw = root.TryGetProperty("registration_endpoint", out var regProp) && regProp.ValueKind == JsonValueKind.String
                ? regProp.GetString()?.Trim()
                : null;

            if (!McpRules.TryNormalizeUrl(authEndpointRaw, out var authUri, out var authErr))
                throw new McpOAuthDiscoveryException($"Invalid authorization_endpoint: {authErr}");
            if (!IsSecureAuthEndpoint(authUri, destinations))
                throw new McpOAuthDiscoveryException("OAuth authorization_endpoint must use https:// (except approved local loopback).");

            if (!McpRules.TryNormalizeUrl(tokenEndpointRaw, out var tokenUri, out var tokenErr))
                throw new McpOAuthDiscoveryException($"Invalid token_endpoint: {tokenErr}");

            string? normalizedReg = null;
            if (!string.IsNullOrWhiteSpace(regEndpointRaw))
            {
                if (!McpRules.TryNormalizeUrl(regEndpointRaw, out var regUri, out var regErr))
                    throw new McpOAuthDiscoveryException($"Invalid registration_endpoint: {regErr}");
                normalizedReg = regUri.ToString();
            }

            string? normalizedRev = null;
            var revEndpointRaw = root.TryGetProperty("revocation_endpoint", out var revProp) && revProp.ValueKind == JsonValueKind.String
                ? revProp.GetString()?.Trim()
                : null;
            if (!string.IsNullOrWhiteSpace(revEndpointRaw)
                && McpRules.TryNormalizeUrl(revEndpointRaw, out var revUri, out _)
                && IsSecureAuthEndpoint(revUri, destinations))
            {
                normalizedRev = revUri.ToString();
            }

            if (root.TryGetProperty("code_challenge_methods_supported", out var methodsEl)
                && methodsEl.ValueKind == JsonValueKind.Array)
            {
                var supportsS256 = methodsEl.EnumerateArray()
                    .Any(m => m.ValueKind == JsonValueKind.String && string.Equals(m.GetString(), "S256", StringComparison.Ordinal));
                if (!supportsS256)
                    throw new McpOAuthDiscoveryException("Authorization server does not advertise PKCE S256 support.");
            }

            var defaultScopes = !string.IsNullOrWhiteSpace(challengeScope) ? challengeScope : prmScopes;
            return new McpOAuthDiscoveryResult(
                resolvedPrmUrl,
                metaIssuer,
                authUri.ToString(),
                tokenUri.ToString(),
                normalizedReg,
                defaultScopes,
                normalizedRev);
        }
    }

    public async Task<McpOAuthRegistrationResult> RegisterClientAsync(
        Uri registrationEndpoint,
        Uri callbackUri,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct)
    {
        using var http = CreateClient(destinations);
        var payload = JsonSerializer.Serialize(new
        {
            client_name = "Meshstead",
            redirect_uris = new[] { callbackUri.ToString() },
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none",
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, registrationEndpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var res = await SendAsync(http, req, ct);
        var body = await ReadCappedStringAsync(res.Content, ct);
        if (!res.IsSuccessStatusCode)
            throw new McpOAuthDiscoveryException($"Dynamic Client Registration failed with HTTP {(int)res.StatusCode}.");

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("client_id", out var cidEl) || cidEl.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(cidEl.GetString()))
            {
                throw new McpOAuthDiscoveryException("Dynamic Client Registration response did not include 'client_id'.");
            }
            var clientSecret = root.TryGetProperty("client_secret", out var secEl) && secEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(secEl.GetString())
                ? secEl.GetString()
                : null;
            return new McpOAuthRegistrationResult(cidEl.GetString()!.Trim(), clientSecret);
        }
        catch (JsonException)
        {
            throw new McpOAuthDiscoveryException("Dynamic Client Registration returned invalid JSON.");
        }
    }

    public Task<McpOAuthTokenExchangeResult> ExchangeCodeAsync(
        Uri tokenEndpoint,
        string clientId,
        string? clientSecret,
        string code,
        Uri redirectUri,
        string codeVerifier,
        string resource,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct)
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri.ToString(),
            ["client_id"] = clientId,
            ["code_verifier"] = codeVerifier,
            ["resource"] = resource,
        };
        if (!string.IsNullOrEmpty(clientSecret))
            form["client_secret"] = clientSecret;

        return PostTokenAsync(tokenEndpoint, form, destinations, ct);
    }

    public Task<McpOAuthTokenExchangeResult> RefreshTokenAsync(
        Uri tokenEndpoint,
        string clientId,
        string? clientSecret,
        string refreshToken,
        string resource,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct)
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = clientId,
            ["resource"] = resource,
        };
        if (!string.IsNullOrEmpty(clientSecret))
            form["client_secret"] = clientSecret;

        return PostTokenAsync(tokenEndpoint, form, destinations, ct);
    }

    public async Task<OAuthRevocationOutcome> RevokeTokenAsync(
        Uri revocationEndpoint,
        string? clientId,
        string? clientSecret,
        string token,
        string? tokenTypeHint,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || !IsSecureAuthEndpoint(revocationEndpoint, destinations))
            return OAuthRevocationOutcome.PermanentFailure;

        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["token"] = token,
        };
        if (!string.IsNullOrWhiteSpace(tokenTypeHint))
            form["token_type_hint"] = tokenTypeHint;
        if (!string.IsNullOrWhiteSpace(clientId))
            form["client_id"] = clientId;
        if (!string.IsNullOrWhiteSpace(clientSecret))
            form["client_secret"] = clientSecret;

        using var http = CreateClient(destinations);
        using var req = new HttpRequestMessage(HttpMethod.Post, revocationEndpoint)
        {
            Content = new FormUrlEncodedContent(form),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd("Meshstead");

        HttpResponseMessage res;
        try
        {
            res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OAuthRevocationTransientException("OAuth revocation endpoint timed out.");
        }
        catch (FetchRefusedException)
        {
            return OAuthRevocationOutcome.PermanentFailure;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new OAuthRevocationTransientException("Could not reach OAuth revocation endpoint.");
        }

        using (res)
        {
            return OAuthRevocationHttp.ClassifyStatus(res.StatusCode);
        }
    }

    private async Task<McpOAuthTokenExchangeResult> PostTokenAsync(
        Uri tokenEndpoint,
        Dictionary<string, string> form,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct)
    {
        using var http = CreateClient(destinations);
        using var req = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage res;
        try
        {
            res = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpOAuthExchangeException("timeout", "OAuth token endpoint timed out.", isInvalidGrant: false);
        }
        catch (FetchRefusedException ex)
        {
            throw new McpOAuthExchangeException("ssrf_refused", $"OAuth token endpoint could not be reached securely: {ex.Message}", isInvalidGrant: false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new McpOAuthExchangeException("network_error", "Could not reach OAuth token endpoint.", isInvalidGrant: false);
        }

        using (res)
        {
            var body = await ReadCappedStringAsync(res.Content, ct);
            JsonDocument? doc = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(body))
                    doc = JsonDocument.Parse(body);
            }
            catch (JsonException) { }

            using (doc)
            {
                if (!res.IsSuccessStatusCode)
                {
                    var errCode = doc is not null && doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                        ? e.GetString() ?? $"http_{(int)res.StatusCode}"
                        : $"http_{(int)res.StatusCode}";
                    var errDesc = doc is not null && doc.RootElement.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String
                        ? McpTextSanitizer.Sanitize(d.GetString())
                        : null;
                    var isInvalidGrant = string.Equals(errCode, "invalid_grant", StringComparison.OrdinalIgnoreCase);
                    throw new McpOAuthExchangeException(
                        errCode,
                        string.IsNullOrWhiteSpace(errDesc) ? $"OAuth token request failed ({errCode})." : errDesc,
                        isInvalidGrant);
                }

                if (doc is null || !doc.RootElement.TryGetProperty("access_token", out var atEl)
                    || atEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(atEl.GetString()))
                {
                    throw new McpOAuthExchangeException("invalid_response", "OAuth token endpoint did not return access_token.", isInvalidGrant: false);
                }

                var root = doc.RootElement;
                var rt = root.TryGetProperty("refresh_token", out var rtEl) && rtEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(rtEl.GetString())
                    ? rtEl.GetString()
                    : null;
                int? expiresIn = root.TryGetProperty("expires_in", out var expEl) && expEl.ValueKind == JsonValueKind.Number
                    && expEl.TryGetInt32(out var secs) && secs > 0
                    ? secs
                    : null;
                var scope = root.TryGetProperty("scope", out var scEl) && scEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(scEl.GetString())
                    ? scEl.GetString()!.Trim()
                    : null;
                var tokenType = root.TryGetProperty("token_type", out var ttEl) && ttEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(ttEl.GetString())
                    ? ttEl.GetString()!.Trim()
                    : "Bearer";

                return new McpOAuthTokenExchangeResult(atEl.GetString()!, rt, expiresIn, scope, tokenType);
            }
        }
    }

    private HttpClient CreateClient(IReadOnlyList<ApprovedDestination> destinations) =>
        new(transport.Create(destinations), disposeHandler: true)
        {
            Timeout = RequestTimeout,
        };

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpOAuthDiscoveryException("Timed out contacting OAuth metadata endpoint.");
        }
        catch (FetchRefusedException ex)
        {
            throw new McpOAuthDiscoveryException($"OAuth endpoint could not be reached securely: {ex.Message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new McpOAuthDiscoveryException("Could not reach OAuth endpoint.");
        }
    }

    private static async Task<JsonDocument?> TryFetchJsonAsync(HttpClient http, Uri uri, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var res = await SendAsync(http, req, ct);
            if (!res.IsSuccessStatusCode) return null;
            var body = await ReadCappedStringAsync(res.Content, ct);
            if (string.IsNullOrWhiteSpace(body)) return null;
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<string> ReadCappedStringAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > MaxResponseBytes)
                throw new McpOAuthDiscoveryException($"OAuth metadata/token response exceeded {MaxResponseBytes:N0} bytes.");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static (string? ResourceMetadataUrl, string? Scope) ParseWwwAuthenticate(
        HttpHeaderValueCollection<AuthenticationHeaderValue> headers)
    {
        string? resourceMetadata = null;
        string? scope = null;
        foreach (var header in headers)
        {
            if (!string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(header.Parameter))
                continue;

            foreach (Match m in WwwAuthParamRegex().Matches(header.Parameter))
            {
                var key = m.Groups[1].Value;
                var val = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
                if (string.Equals(key, "resource_metadata", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                    resourceMetadata ??= val.Trim();
                else if (string.Equals(key, "scope", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                    scope ??= val.Trim();
            }
        }
        return (resourceMetadata, scope);
    }

    private static IReadOnlyList<string> BuildPrmCandidates(Uri mcpEndpoint, string? explicitUrl)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitUrl))
            list.Add(explicitUrl);
        var origin = mcpEndpoint.GetLeftPart(UriPartial.Authority);
        var path = mcpEndpoint.AbsolutePath.TrimEnd('/');
        if (!string.IsNullOrEmpty(path) && path != "/")
            list.Add($"{origin}/.well-known/oauth-protected-resource{path}");
        list.Add($"{origin}/.well-known/oauth-protected-resource");
        return list;
    }

    private static IReadOnlyList<string> BuildAsMetadataCandidates(Uri issuerUri)
    {
        var origin = issuerUri.GetLeftPart(UriPartial.Authority);
        var path = issuerUri.AbsolutePath.TrimEnd('/');
        if (!string.IsNullOrEmpty(path) && path != "/")
        {
            return
            [
                $"{origin}/.well-known/oauth-authorization-server{path}",
                $"{origin}/.well-known/openid-configuration{path}",
                $"{origin}{path}/.well-known/openid-configuration",
            ];
        }
        return
        [
            $"{origin}/.well-known/oauth-authorization-server",
            $"{origin}/.well-known/openid-configuration",
        ];
    }

    private static bool ResourceMatches(string prmResource, string canonicalMcp, Uri mcpEndpoint)
    {
        if (!McpRules.TryNormalizeUrl(prmResource, out var prmUri, out _))
            return false;
        var canonicalPrm = McpRules.CanonicalResourceUri(prmUri);
        if (string.Equals(canonicalPrm, canonicalMcp, StringComparison.Ordinal))
            return true;
        // Allow origin-level PRM resource when MCP endpoint is mounted under that same origin.
        return string.Equals(prmUri.GetLeftPart(UriPartial.Authority), mcpEndpoint.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(prmUri.AbsolutePath.Trim('/'));
    }

    private static bool IsSecureAuthEndpoint(Uri authUri, IReadOnlyList<ApprovedDestination> destinations)
    {
        if (authUri.Scheme == Uri.UriSchemeHttps) return true;
        if (authUri.IsLoopback && destinations.Count > 0) return true;
        return false;
    }

    private static string ReadRequiredString(JsonElement root, string property, string errorMessage)
    {
        if (!root.TryGetProperty(property, out var prop) || prop.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(prop.GetString()))
        {
            throw new McpOAuthDiscoveryException(errorMessage);
        }
        return prop.GetString()!.Trim();
    }
}
