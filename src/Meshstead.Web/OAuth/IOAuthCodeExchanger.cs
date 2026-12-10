using System.Net.Http.Headers;
using System.Text.Json;

namespace Meshstead.Web.OAuth;

public sealed record OAuthTokenExchangeResult(
    string AccessToken,
    string? RefreshToken,
    int? ExpiresInSeconds);

public interface IOAuthCodeExchanger
{
    Task<OAuthTokenExchangeResult> ExchangeAuthorizationCodeAsync(
        string tokenEndpoint,
        string clientId,
        string clientSecret,
        string code,
        string redirectUri,
        string? codeVerifier,
        CancellationToken ct);

    Task<string?> FetchGoogleAccountEmailAsync(
        string accessToken,
        bool tryGmailProfile,
        CancellationToken ct);
}

public sealed class OAuthExchangeException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class HttpOAuthCodeExchanger(IHttpClientFactory httpFactory) : IOAuthCodeExchanger
{
    private const string GmailProfileUrl = "https://gmail.googleapis.com/gmail/v1/users/me/profile";
    private const string GoogleUserInfoUrl = "https://openidconnect.googleapis.com/v1/userinfo";

    public async Task<OAuthTokenExchangeResult> ExchangeAuthorizationCodeAsync(
        string tokenEndpoint,
        string clientId,
        string clientSecret,
        string code,
        string redirectUri,
        string? codeVerifier,
        CancellationToken ct)
    {
        var http = httpFactory.CreateClient("oauth-connect");
        var parameters = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["redirect_uri"] = redirectUri,
        };
        if (!string.IsNullOrWhiteSpace(codeVerifier))
            parameters["code_verifier"] = codeVerifier;

        using var form = new FormUrlEncodedContent(parameters);
        using var req = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint) { Content = form };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd("Meshstead");

        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new OAuthExchangeException("provider_unreachable", "Could not reach the OAuth provider to complete sign-in.");
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                throw new OAuthExchangeException("token_exchange_failed", "The OAuth provider rejected the authorization code.");

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(err.GetString()))
                throw new OAuthExchangeException("token_exchange_failed", "The OAuth provider rejected the authorization code.");

            var access = root.TryGetProperty("access_token", out var at) && at.ValueKind == JsonValueKind.String ? at.GetString() : null;
            if (string.IsNullOrWhiteSpace(access))
                throw new OAuthExchangeException("token_exchange_failed", "The OAuth provider did not return an access token.");

            var refresh = root.TryGetProperty("refresh_token", out var rt) && rt.ValueKind == JsonValueKind.String ? rt.GetString() : null;
            int? expiresIn = root.TryGetProperty("expires_in", out var ex) && ex.TryGetInt32(out var secs) ? secs : null;
            return new OAuthTokenExchangeResult(access, string.IsNullOrWhiteSpace(refresh) ? null : refresh, expiresIn);
        }
    }

    public async Task<string?> FetchGoogleAccountEmailAsync(string accessToken, bool tryGmailProfile, CancellationToken ct)
    {
        var http = httpFactory.CreateClient("oauth-connect");
        if (tryGmailProfile)
        {
            var gmailEmail = await TryFetchEmailFieldAsync(http, GmailProfileUrl, "emailAddress", accessToken, ct);
            if (!string.IsNullOrWhiteSpace(gmailEmail)) return gmailEmail;
        }
        return await TryFetchEmailFieldAsync(http, GoogleUserInfoUrl, "email", accessToken, ct);
    }

    private static async Task<string?> TryFetchEmailFieldAsync(
        HttpClient http,
        string url,
        string field,
        string accessToken,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty(field, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString()?.Trim();
            return null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
