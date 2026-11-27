using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Providers.ChatGpt;

/// <summary>A started device-code sign-in: the code the person types at <see cref="ChatGptAuth.VerificationUrl"/>.</summary>
public sealed record DeviceCode([property: JsonIgnore] string DeviceAuthId, string UserCode, TimeSpan Interval, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"DeviceCode {{ UserCode = {UserCode}, ExpiresAt = {ExpiresAt} }}";
}

/// <summary>An approved device code, ready to be exchanged for tokens.</summary>
public sealed record DeviceApproval([property: JsonIgnore] string AuthorizationCode, [property: JsonIgnore] string CodeVerifier)
{
    public override string ToString() => "DeviceApproval";
}

/// <summary>
/// A completed sign-in: the three tokens and what the id token says about the account. Never serialized or printed;
/// <see cref="ToString"/> names only the email and plan.
/// </summary>
public sealed record SignedIn(
    [property: JsonIgnore] string AccessToken,
    [property: JsonIgnore] string RefreshToken,
    [property: JsonIgnore] string IdToken,
    [property: JsonIgnore] string AccountId,
    DateTimeOffset AccessExpiresAt,
    string? Email,
    string? Plan)
{
    public override string ToString() => $"SignedIn {{ Email = {Email}, Plan = {Plan}, AccessExpiresAt = {AccessExpiresAt} }}";

    /// <summary>Reads the account id, email and plan from the id token and the expiry from the access token's <c>exp</c>.</summary>
    public static SignedIn FromTokens(string access, string refresh, string id)
    {
        var claims = Claims(id);
        var auth = claims.TryGetProperty("https://api.openai.com/auth", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
        var email = Text(claims, "email")
            ?? (claims.TryGetProperty("https://api.openai.com/profile", out var p) && p.ValueKind == JsonValueKind.Object ? Text(p, "email") : null);
        var accountId = auth.ValueKind == JsonValueKind.Object ? Text(auth, "chatgpt_account_id") : null;
        var plan = auth.ValueKind == JsonValueKind.Object ? Text(auth, "chatgpt_plan_type") : null;
        return new SignedIn(access, refresh, id,
            accountId ?? throw new ProviderException("ChatGPT sign-in: the account has no ChatGPT workspace.", ErrorDecision.Fail, null),
            Expiry(access), email, plan);
    }

    /// <summary>The <c>exp</c> of a JWT; a token that can't be read counts as already expired, so it is refreshed.</summary>
    public static DateTimeOffset Expiry(string jwt) =>
        Claims(jwt).TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var s) ? DateTimeOffset.FromUnixTimeSeconds(s) : DateTimeOffset.MinValue;

    private static JsonElement Claims(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return default;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload += new string('=', (4 - payload.Length % 4) % 4);
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.Clone();
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return default;
        }
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>What a refresh answered: each token is optional, and one left out keeps its old value.</summary>
public sealed record RefreshedTokens([property: JsonIgnore] string? AccessToken, [property: JsonIgnore] string? RefreshToken, [property: JsonIgnore] string? IdToken)
{
    public override string ToString() => "RefreshedTokens";
}

/// <summary>One refresh token this product obtained, held only to be revoked. It has nothing to serialize or print.</summary>
public sealed class ChatGptRevocation(string refreshToken)
{
    internal string RefreshToken { get; } = refreshToken;
    public override string ToString() => "ChatGptRevocation";
}

/// <summary>
/// OpenAI's auth server, as the Codex CLI uses it (docs/research/2026-11-27-chatgpt-account-facts.md): device-code
/// sign-in, the exchange, refresh and revoke. Every failure is a <see cref="ProviderException"/> with a fixed message
/// naming the step and the HTTP status only, never a body or an HTTP-stack message, since either could hold a token.
/// </summary>
public sealed class ChatGptAuth(HttpClient http, ILogger<ChatGptAuth>? logger = null)
{
    public const string Issuer = "https://auth.openai.com";
    public const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    public const string VerificationUrl = Issuer + "/codex/device";
    private const string RedirectUri = Issuer + "/deviceauth/callback";

    /// <summary>How long a device code is good for, when the answer doesn't say.</summary>
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RevokeTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] RefusedCodes = ["refresh_token_expired", "refresh_token_reused", "refresh_token_invalidated", "invalid_grant"];
    private readonly ILogger log = logger ?? NullLogger<ChatGptAuth>.Instance;

    public async Task<DeviceCode> StartDeviceCodeAsync(DateTimeOffset now, CancellationToken ct)
    {
        using var response = await SendAsync("starting", HttpMethod.Post, "/api/accounts/deviceauth/usercode", JsonContent.Create(new { client_id = ClientId }), ct);
        if (!response.IsSuccessStatusCode) throw Failed("starting", response.StatusCode);
        var j = await ReadAsync("starting", response, ct);
        var id = Text(j, "device_auth_id");
        var code = Text(j, "user_code") ?? Text(j, "usercode");
        if (id is null || code is null) throw Failed("starting", response.StatusCode);
        var interval = int.TryParse(Text(j, "interval") ?? (j.TryGetProperty("interval", out var i) ? i.ToString() : null), out var s) ? s : 5;
        var expires = DateTimeOffset.TryParse(Text(j, "expires_at"), out var at) ? at : now + CodeLifetime;
        return new DeviceCode(id, code, TimeSpan.FromSeconds(Math.Clamp(interval, 1, 60)), expires);
    }

    /// <summary>The approval once the person has approved the code; null while it is still waiting (403, 404, or any 5xx).</summary>
    public async Task<DeviceApproval?> PollAsync(DeviceCode code, CancellationToken ct)
    {
        using var response = await SendAsync("checking the code", HttpMethod.Post, "/api/accounts/deviceauth/token",
            JsonContent.Create(new { device_auth_id = code.DeviceAuthId, user_code = code.UserCode }), ct);
        var status = (int)response.StatusCode;
        if (status is 403 or 404 || status >= 500) return null;
        if (!response.IsSuccessStatusCode) throw Failed("checking the code", response.StatusCode);
        var j = await ReadAsync("checking the code", response, ct);
        return Text(j, "authorization_code") is { } auth && Text(j, "code_verifier") is { } verifier
            ? new DeviceApproval(auth, verifier)
            : throw Failed("checking the code", response.StatusCode);
    }

    public async Task<SignedIn> ExchangeAsync(DeviceApproval approval, CancellationToken ct)
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = ClientId,
            ["code"] = approval.AuthorizationCode,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = approval.CodeVerifier,
        });
        using var response = await SendAsync("exchange", HttpMethod.Post, "/oauth/token", form, ct);
        if (!response.IsSuccessStatusCode) throw Failed("exchange", response.StatusCode);
        var j = await ReadAsync("exchange", response, ct);
        if (Text(j, "access_token") is not { } access || Text(j, "refresh_token") is not { } refresh || Text(j, "id_token") is not { } id)
            throw Failed("exchange", response.StatusCode);
        return SignedIn.FromTokens(access, refresh, id);
    }

    /// <summary>The new tokens, or null when OpenAI refused the refresh token (expired, reused or revoked): a new sign-in is needed.</summary>
    public async Task<RefreshedTokens?> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        using var response = await SendAsync("refresh", HttpMethod.Post, "/oauth/token",
            JsonContent.Create(new { grant_type = "refresh_token", client_id = ClientId, refresh_token = refreshToken }), ct);
        if ((int)response.StatusCode is 400 or 401 && await RefusedAsync(response, ct)) return null;
        if (!response.IsSuccessStatusCode) throw Failed("refresh", response.StatusCode);
        var j = await ReadAsync("refresh", response, ct);
        return new RefreshedTokens(Text(j, "access_token"), Text(j, "refresh_token"), Text(j, "id_token"));
    }

    /// <summary>Ends the session <paramref name="revocation"/> belongs to. Best effort: a failure is logged without detail and swallowed.</summary>
    public async Task RevokeAsync(ChatGptRevocation revocation, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RevokeTimeout);
        try
        {
            using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, Issuer + "/oauth/revoke")
            {
                Content = JsonContent.Create(new { token = revocation.RefreshToken, token_type_hint = "refresh_token", client_id = ClientId }),
            }, timeout.Token);
            if (!response.IsSuccessStatusCode) log.LogWarning("ChatGPT sign-in: revoke failed ({Status})", (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            log.LogWarning("ChatGPT sign-in: revoke failed (no answer)");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string step, HttpMethod method, string path, HttpContent content, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(new HttpRequestMessage(method, Issuer + path) { Content = content }, ct);
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            throw new ProviderException($"ChatGPT sign-in: {step} failed (no answer)", ErrorDecision.Retry, null);
        }
    }

    private static async Task<JsonElement> ReadAsync(string step, HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : throw Failed(step, response.StatusCode);
        }
        catch (Exception e) when (e is JsonException or HttpRequestException or IOException)
        {
            throw Failed(step, response.StatusCode);
        }
    }

    private static async Task<bool> RefusedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = doc.RootElement;
            var error = root.TryGetProperty("error", out var e) ? e : root;
            var code = error.ValueKind == JsonValueKind.Object ? Text(error, "code") ?? Text(error, "type") : error.ValueKind == JsonValueKind.String ? error.GetString() : null;
            return code is not null && RefusedCodes.Contains(code);
        }
        catch (Exception e) when (e is JsonException or HttpRequestException or IOException)
        {
            return false;
        }
    }

    private static ProviderException Failed(string step, HttpStatusCode status)
    {
        var s = (int)status;
        var decision = s >= 500 || s == 429 ? ErrorDecision.Retry : ErrorDecision.Fail;
        return new ProviderException($"ChatGPT sign-in: {step} failed ({s})", decision, s);
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
