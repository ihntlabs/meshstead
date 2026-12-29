using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meshstead.Connections;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;

namespace Meshstead.Web.OAuth;

/// <summary>Executes an upstream OAuth token/grant revocation request for a staged <see cref="PendingOAuthRevocation"/>.</summary>
public interface IOAuthTokenRevoker
{
    Task<OAuthRevocationOutcome> RevokeAsync(
        PendingOAuthRevocation revocation,
        PendingOAuthRevocationPayload payload,
        CancellationToken ct);
}

public sealed class HttpOAuthTokenRevoker(
    IHttpClientFactory httpFactory,
    IMcpOAuthClient mcpOAuthClient,
    InternalDestinations destinations) : IOAuthTokenRevoker
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    public async Task<OAuthRevocationOutcome> RevokeAsync(
        PendingOAuthRevocation revocation,
        PendingOAuthRevocationPayload payload,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(revocation.RevocationEndpoint, UriKind.Absolute, out var endpointUri))
            return OAuthRevocationOutcome.PermanentFailure;

        if (revocation.UseGuardedTransport)
            return await RevokeViaGuardedMcpClientAsync(revocation, payload, endpointUri, ct);

        if (!string.Equals(endpointUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return OAuthRevocationOutcome.PermanentFailure;

        if (revocation.Protocol == OAuthRevocationProtocol.GitHubAppToken)
            return await RevokeGitHubAppTokenAsync(payload, endpointUri, ct);

        return await RevokeRfc7009Async(revocation, payload, endpointUri, ct);
    }

    private async Task<OAuthRevocationOutcome> RevokeViaGuardedMcpClientAsync(
        PendingOAuthRevocation revocation,
        PendingOAuthRevocationPayload payload,
        Uri endpointUri,
        CancellationToken ct)
    {
        IReadOnlyList<ApprovedDestination> approved = [];
        if (await destinations.FindAsync(new OrgId(revocation.OrgId), endpointUri.Host, endpointUri.Port, ct) is { Addresses.Count: > 0 } entry)
            approved = [ApprovedDestination.Of(entry)];

        var tokens = CollectDistinctTokens(payload.RefreshToken, payload.AccessToken);
        if (tokens.Count == 0)
            return OAuthRevocationOutcome.PermanentFailure;

        var anyRevoked = false;
        foreach (var (token, hint) in tokens)
        {
            var outcome = await mcpOAuthClient.RevokeTokenAsync(
                endpointUri,
                payload.ClientId,
                payload.ClientSecret,
                token,
                hint,
                approved,
                ct);
            if (outcome == OAuthRevocationOutcome.Revoked)
                anyRevoked = true;
        }

        return anyRevoked ? OAuthRevocationOutcome.Revoked : OAuthRevocationOutcome.PermanentFailure;
    }

    private async Task<OAuthRevocationOutcome> RevokeGitHubAppTokenAsync(
        PendingOAuthRevocationPayload payload,
        Uri endpointUri,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(payload.AccessToken)
            || string.IsNullOrWhiteSpace(payload.ClientId)
            || string.IsNullOrWhiteSpace(payload.ClientSecret))
        {
            return OAuthRevocationOutcome.PermanentFailure;
        }

        var http = httpFactory.CreateClient("oauth-connect");
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{payload.ClientId}:{payload.ClientSecret}"));
        var bodyJson = JsonSerializer.Serialize(new { access_token = payload.AccessToken });

        using var request = new HttpRequestMessage(HttpMethod.Delete, endpointUri)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.ParseAdd("Meshstead");

        return await SendAndClassifyAsync(http, request, ct);
    }

    private async Task<OAuthRevocationOutcome> RevokeRfc7009Async(
        PendingOAuthRevocation revocation,
        PendingOAuthRevocationPayload payload,
        Uri endpointUri,
        CancellationToken ct)
    {
        List<(string Token, string Hint)> tokens;
        if (string.Equals(revocation.ProviderKind, "google", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(payload.RefreshToken))
                tokens = [(payload.RefreshToken, "refresh_token")];
            else if (!string.IsNullOrWhiteSpace(payload.AccessToken))
                tokens = [(payload.AccessToken, "access_token")];
            else
                return OAuthRevocationOutcome.PermanentFailure;
        }
        else
        {
            tokens = CollectDistinctTokens(payload.RefreshToken, payload.AccessToken);
            if (tokens.Count == 0)
                return OAuthRevocationOutcome.PermanentFailure;
        }

        var http = httpFactory.CreateClient("oauth-connect");
        var anyRevoked = false;
        foreach (var (token, hint) in tokens)
        {
            var form = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["token"] = token,
                ["token_type_hint"] = hint,
            };
            if (!string.IsNullOrWhiteSpace(payload.ClientId))
                form["client_id"] = payload.ClientId;
            if (!string.IsNullOrWhiteSpace(payload.ClientSecret))
                form["client_secret"] = payload.ClientSecret;

            using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
            {
                Content = new FormUrlEncodedContent(form),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("Meshstead");

            var outcome = await SendAndClassifyAsync(http, request, ct);
            if (outcome == OAuthRevocationOutcome.Revoked)
                anyRevoked = true;
        }

        return anyRevoked ? OAuthRevocationOutcome.Revoked : OAuthRevocationOutcome.PermanentFailure;
    }

    private static async Task<OAuthRevocationOutcome> SendAndClassifyAsync(
        HttpClient http,
        HttpRequestMessage request,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RequestTimeout);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OAuthRevocationTransientException("OAuth revocation endpoint timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new OAuthRevocationTransientException("Could not reach OAuth revocation endpoint.");
        }

        using (response)
        {
            return OAuthRevocationHttp.ClassifyStatus(response.StatusCode);
        }
    }

    private static List<(string Token, string Hint)> CollectDistinctTokens(string? refreshToken, string? accessToken)
    {
        var list = new List<(string Token, string Hint)>(2);
        if (!string.IsNullOrWhiteSpace(refreshToken))
            list.Add((refreshToken, "refresh_token"));
        if (!string.IsNullOrWhiteSpace(accessToken) && !string.Equals(accessToken, refreshToken, StringComparison.Ordinal))
            list.Add((accessToken, "access_token"));
        return list;
    }
}
