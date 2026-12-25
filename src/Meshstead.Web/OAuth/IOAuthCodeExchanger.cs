using System.Net.Http.Headers;
using System.Text.Json;
using Meshstead.Connections;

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

    Task<OAuthTokenExchangeResult> RefreshAccessTokenAsync(
        string tokenEndpoint,
        string clientId,
        string clientSecret,
        string refreshToken,
        CancellationToken ct);

    Task<string?> FetchGoogleAccountEmailAsync(
        string accessToken,
        bool tryGmailProfile,
        CancellationToken ct);
}

public sealed class OAuthCodeExchangerAdapter(IOAuthCodeExchanger exchanger) : IConnectionOAuthRefresher
{
    public async Task<ConnectionTokenRefreshResult> RefreshAccessTokenAsync(
        string tokenEndpoint,
        string clientId,
        string clientSecret,
        string refreshToken,
        CancellationToken ct)
    {
        try
        {
            var result = await exchanger.RefreshAccessTokenAsync(tokenEndpoint, clientId, clientSecret, refreshToken, ct);
            return new ConnectionTokenRefreshResult(result.AccessToken, result.RefreshToken, result.ExpiresInSeconds);
        }
        catch (OAuthExchangeException ex)
        {
            throw new ConnectionTokenRefreshException(ex.Code, ex.Message);
        }
    }
}

public sealed class OAuthExchangeException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class HttpOAuthCodeExchanger(IHttpClientFactory httpFactory) : IOAuthCodeExchanger
{
    private const string GmailProfileUrl = "https://gmail.googleapis.com/gmail/v1/users/me/profile";
    private const string GoogleUserInfoUrl = "https://openidconnect.googleapis.com/v1/userinfo";

    public Task<OAuthTokenExchangeResult> ExchangeAuthorizationCodeAsync(
        string tokenEndpoint,
        string clientId,
        string clientSecret,
        string code,
        string redirectUri,
        string? codeVerifier,
        CancellationToken ct)
    {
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

        return PostTokenRequestAsync(
            tokenEndpoint,
            parameters,
            unreachableMessage: "Could not reach the OAuth provider to complete sign-in.",
            failedCode: "token_exchange_failed",
            failedMessage: "The OAuth provider rejected the authorization code.",
            ct);
    }

    public Task<OAuthTokenExchangeResult> RefreshAccessTokenAsync(
        string tokenEndpoint,
        string clientId,
        string clientSecret,
        string refreshToken,
        CancellationToken ct)
    {
        var parameters = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
        };

        return PostTokenRequestAsync(
            tokenEndpoint,
            parameters,
            unreachableMessage: "Could not reach the OAuth provider to refresh the access token.",
            failedCode: "token_refresh_failed",
            failedMessage: "The connected account token expired and could not be refreshed; reconnect it in Settings → Integrations.",
            ct);
    }

    private async Task<OAuthTokenExchangeResult> PostTokenRequestAsync(
        string tokenEndpoint,
        Dictionary<string, string> parameters,
        string unreachableMessage,
        string failedCode,
        string failedMessage,
        CancellationToken ct)
    {
        var http = httpFactory.CreateClient("oauth-connect");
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
            throw new OAuthExchangeException("provider_unreachable", unreachableMessage);
        }

        using (resp)
        {
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                var errCode = TryReadErrorCode(bytes) ?? failedCode;
                throw new OAuthExchangeException(errCode, failedMessage);
            }

            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(err.GetString()))
                throw new OAuthExchangeException(err.GetString()!, failedMessage);

            var access = root.TryGetProperty("access_token", out var at) && at.ValueKind == JsonValueKind.String ? at.GetString() : null;
            if (string.IsNullOrWhiteSpace(access))
                throw new OAuthExchangeException(failedCode, "The OAuth provider did not return an access token.");

            var refresh = root.TryGetProperty("refresh_token", out var rt) && rt.ValueKind == JsonValueKind.String ? rt.GetString() : null;
            int? expiresIn = root.TryGetProperty("expires_in", out var ex) && ex.TryGetInt32(out var secs) ? secs : null;
            return new OAuthTokenExchangeResult(access, string.IsNullOrWhiteSpace(refresh) ? null : refresh, expiresIn);
        }
    }

    private static string? TryReadErrorCode(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("error", out var err)
                && err.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(err.GetString()))
            {
                var code = err.GetString()!.Trim();
                return code.Length <= 64 ? code : code[..64];
            }
        }
        catch (JsonException)
        {
        }
        return null;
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
