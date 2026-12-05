using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace Meshstead.Auth;

/// <summary>Discovered OpenID Provider metadata.</summary>
public sealed record OidcDiscoveryDocument(
    string Issuer,
    string AuthorizationEndpoint,
    string TokenEndpoint,
    string JwksUri);

/// <summary>Result of testing OIDC discovery and JWKS reachability.</summary>
public sealed record OidcDiscoveryTestResult(
    bool Reachable,
    int? StatusCode,
    long LatencyMs,
    string? AuthorizationEndpoint,
    string? TokenEndpoint,
    int JwkCount);

/// <summary>
/// Pure .NET OIDC client supporting discovery, JWKS caching, PKCE S256 authorization URLs,
/// authorization code exchange, and ID token validation.
/// </summary>
public sealed class OidcClient(Func<HttpClient> createClient, TimeProvider? clock = null)
{
    public const string HttpClientName = "oidc";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (OidcDiscoveryDocument Doc, DateTimeOffset ExpiresAt)> _discoveryCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (IReadOnlyList<OidcJwk> Keys, DateTimeOffset ExpiresAt)> _jwksCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Validates that <paramref name="url"/> is an absolute HTTPS URL, or HTTP only for localhost / 127.0.0.1 / ::1.
    /// </summary>
    public static bool IsValidEndpointUrl(string? url, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed))
            return false;

        if (!string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Fragment))
            return false;

        if (parsed.Scheme == Uri.UriSchemeHttps)
        {
            uri = parsed;
            return true;
        }

        if (parsed.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(parsed.Host))
        {
            uri = parsed;
            return true;
        }

        return false;
    }

    public static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.Equals("127.0.0.1", StringComparison.Ordinal)
        || host.Equals("::1", StringComparison.Ordinal)
        || host.Equals("[::1]", StringComparison.Ordinal);

    public static string NormalizeIssuer(string issuerUrl) => issuerUrl.Trim().TrimEnd('/');

    public async Task<OidcDiscoveryDocument> DiscoverAsync(string issuerUrl, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!IsValidEndpointUrl(issuerUrl, out _))
            throw new InvalidOperationException("OIDC issuer URL must use https (only localhost / 127.0.0.1 may use http).");

        var normalized = NormalizeIssuer(issuerUrl);
        var now = _clock.GetUtcNow();
        if (!forceRefresh && _discoveryCache.TryGetValue(normalized, out var cached) && cached.ExpiresAt > now)
            return cached.Doc;

        var discoveryUrl = $"{normalized}/.well-known/openid-configuration";
        using var client = createClient();
        using var resp = await client.GetAsync(discoveryUrl, ct);
        resp.EnsureSuccessStatusCode();

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = doc.RootElement;

        var issuer = root.TryGetProperty("issuer", out var issEl) && issEl.ValueKind == JsonValueKind.String
            ? issEl.GetString()
            : null;
        var authz = root.TryGetProperty("authorization_endpoint", out var authEl) && authEl.ValueKind == JsonValueKind.String
            ? authEl.GetString()
            : null;
        var token = root.TryGetProperty("token_endpoint", out var tokEl) && tokEl.ValueKind == JsonValueKind.String
            ? tokEl.GetString()
            : null;
        var jwks = root.TryGetProperty("jwks_uri", out var jwksEl) && jwksEl.ValueKind == JsonValueKind.String
            ? jwksEl.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(issuer)
            || !IsValidEndpointUrl(authz, out _)
            || !IsValidEndpointUrl(token, out _)
            || !IsValidEndpointUrl(jwks, out _))
        {
            throw new InvalidOperationException("OIDC discovery document is missing required endpoints or uses non-HTTPS URLs.");
        }

        var result = new OidcDiscoveryDocument(issuer!, authz!, token!, jwks!);
        _discoveryCache[normalized] = (result, now + CacheTtl);
        return result;
    }

    public async Task<IReadOnlyList<OidcJwk>> GetJwksAsync(string jwksUri, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!IsValidEndpointUrl(jwksUri, out _))
            throw new InvalidOperationException("JWKS URI must use https (only localhost / 127.0.0.1 may use http).");

        var now = _clock.GetUtcNow();
        if (!forceRefresh && _jwksCache.TryGetValue(jwksUri, out var cached) && cached.ExpiresAt > now)
            return cached.Keys;

        using var client = createClient();
        using var resp = await client.GetAsync(jwksUri, ct);
        resp.EnsureSuccessStatusCode();

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var keys = ParseJwks(doc.RootElement);
        _jwksCache[jwksUri] = (keys, now + CacheTtl);
        return keys;
    }

    public static IReadOnlyList<OidcJwk> ParseJwks(JsonElement root)
    {
        if (!root.TryGetProperty("keys", out var keysEl) || keysEl.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<OidcJwk>();
        foreach (var k in keysEl.EnumerateArray())
        {
            if (k.ValueKind != JsonValueKind.Object) continue;
            var kty = GetStr(k, "kty");
            if (string.IsNullOrEmpty(kty)) continue;
            list.Add(new OidcJwk(
                Kty: kty!,
                Kid: GetStr(k, "kid"),
                Use: GetStr(k, "use"),
                Alg: GetStr(k, "alg"),
                N: GetStr(k, "n"),
                E: GetStr(k, "e"),
                Crv: GetStr(k, "crv"),
                X: GetStr(k, "x"),
                Y: GetStr(k, "y")));
        }
        return list;
    }

    public static string BuildAuthorizationUrl(
        OidcDiscoveryDocument discovery,
        string clientId,
        string redirectUri,
        IEnumerable<string> scopes,
        string state,
        string nonce,
        string codeVerifier)
    {
        var challenge = PkceHelper.ComputeS256Challenge(codeVerifier);
        var scopeStr = string.Join(' ', scopes.Where(s => !string.IsNullOrWhiteSpace(s)).DefaultIfEmpty("openid"));

        var separator = discovery.AuthorizationEndpoint.Contains('?') ? '&' : '?';
        var query = string.Join('&',
            $"response_type=code",
            $"client_id={Uri.EscapeDataString(clientId)}",
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}",
            $"scope={Uri.EscapeDataString(scopeStr)}",
            $"state={Uri.EscapeDataString(state)}",
            $"nonce={Uri.EscapeDataString(nonce)}",
            $"code_challenge={Uri.EscapeDataString(challenge)}",
            $"code_challenge_method=S256");

        return $"{discovery.AuthorizationEndpoint}{separator}{query}";
    }

    public async Task<OidcIdTokenClaims> ExchangeCodeAndValidateAsync(
        string issuerUrl,
        string clientId,
        string? clientSecret,
        string code,
        string redirectUri,
        string codeVerifier,
        string expectedNonce,
        CancellationToken ct = default)
    {
        var discovery = await DiscoverAsync(issuerUrl, forceRefresh: false, ct);

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = clientId,
            ["code_verifier"] = codeVerifier,
        };
        if (!string.IsNullOrEmpty(clientSecret))
            form["client_secret"] = clientSecret;

        using var client = createClient();
        using var resp = await client.PostAsync(discovery.TokenEndpoint, new FormUrlEncodedContent(form), ct);
        if (!resp.IsSuccessStatusCode)
            throw new OidcTokenValidationException($"Token endpoint returned HTTP {(int)resp.StatusCode}.");

        using var tokenDoc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var idToken = GetStr(tokenDoc.RootElement, "id_token")
            ?? throw new OidcTokenValidationException("Token response did not include an id_token.");

        var jwks = await GetJwksAsync(discovery.JwksUri, forceRefresh: false, ct);
        try
        {
            return OidcJwtValidator.ValidateIdToken(idToken, jwks, discovery.Issuer, clientId, expectedNonce, _clock);
        }
        catch (OidcTokenValidationException)
        {
            // Key rotation: refresh JWKS once and retry before failing.
            jwks = await GetJwksAsync(discovery.JwksUri, forceRefresh: true, ct);
            return OidcJwtValidator.ValidateIdToken(idToken, jwks, discovery.Issuer, clientId, expectedNonce, _clock);
        }
    }

    public async Task<OidcDiscoveryTestResult> TestDiscoveryAsync(string issuerUrl, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var discovery = await DiscoverAsync(issuerUrl, forceRefresh: true, ct);
            var jwks = await GetJwksAsync(discovery.JwksUri, forceRefresh: true, ct);
            sw.Stop();
            return new OidcDiscoveryTestResult(true, 200, sw.ElapsedMilliseconds, discovery.AuthorizationEndpoint, discovery.TokenEndpoint, jwks.Count);
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            return new OidcDiscoveryTestResult(false, (int?)ex.StatusCode, sw.ElapsedMilliseconds, null, null, 0);
        }
        catch
        {
            sw.Stop();
            return new OidcDiscoveryTestResult(false, null, sw.ElapsedMilliseconds, null, null, 0);
        }
    }

    private static string? GetStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}
