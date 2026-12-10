using System.Collections.Concurrent;
using Meshstead.Connections;
using Meshstead.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Mcp;

public sealed record McpOAuthTokenResolution(string? AccessToken, string? Failure);

/// <summary>
/// Resolves and refreshes per-person OAuth 2.1 access tokens for <see cref="McpServer"/>s.
/// Serializes refresh exchanges per <c>(PersonId, ServerId)</c> so rotating refresh tokens are never double-spent.
/// </summary>
public sealed class McpOAuthTokenManager(
    IServiceScopeFactory scopes,
    IMcpOAuthClient oauthClient,
    TimeProvider clock)
{
    private readonly ConcurrentDictionary<(Guid PersonId, Guid ServerId), SemaphoreSlim> _locks = new();

    public async Task<McpOAuthTokenResolution> GetAccessTokenAsync(
        OrgId org,
        PersonId person,
        McpServer server,
        bool forceRefresh,
        CancellationToken ct)
    {
        if (server.OAuth is not { TokenEndpoint: { } tokenUrlRaw, ClientId: { } clientId }
            || !McpRules.TryNormalizeUrl(tokenUrlRaw, out var tokenEndpoint, out _)
            || !McpRules.TryNormalizeUrl(server.Url, out var mcpEndpoint, out _))
        {
            return new McpOAuthTokenResolution(null, $"MCP server \"{server.Name}\" OAuth configuration is incomplete.");
        }

        var missingMsg = $"You haven't connected your account to MCP server \"{server.Name}\". Connect it in Settings → Integrations → Connections.";
        var reconnectMsg = $"Your \"{server.Name}\" connection expired or was revoked. Reconnect it in Settings → Integrations → Connections.";

        await using var initialScope = scopes.CreateAsyncScope();
        var tokenStore = initialScope.ServiceProvider.GetRequiredService<McpOAuthTokenStore>();
        var token = await tokenStore.FindAsync(org, person, server.Id, ct);
        if (token is null)
            return new McpOAuthTokenResolution(null, missingMsg);
        if (token.NeedsReconnect)
            return new McpOAuthTokenResolution(null, reconnectMsg);

        var payload = await tokenStore.OpenPayloadAsync(token, server, ct);
        if (payload is null || string.IsNullOrEmpty(payload.AccessToken))
            return new McpOAuthTokenResolution(null, reconnectMsg);

        var now = clock.GetUtcNow();
        if (!forceRefresh && (payload.ExpiresAt is null || payload.ExpiresAt > now.AddSeconds(60)))
            return new McpOAuthTokenResolution(payload.AccessToken, null);

        var gate = _locks.GetOrAdd((person.Value, server.Id), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var refreshScope = scopes.CreateAsyncScope();
            var refreshStore = refreshScope.ServiceProvider.GetRequiredService<McpOAuthTokenStore>();
            var serverStore = refreshScope.ServiceProvider.GetRequiredService<McpServerStore>();
            var destinations = refreshScope.ServiceProvider.GetRequiredService<InternalDestinations>();

            var latest = await refreshStore.FindAsync(org, person, server.Id, ct);
            if (latest is null)
                return new McpOAuthTokenResolution(null, missingMsg);
            if (latest.NeedsReconnect)
                return new McpOAuthTokenResolution(null, reconnectMsg);

            var latestPayload = await refreshStore.OpenPayloadAsync(latest, server, ct);
            if (latestPayload is null || string.IsNullOrEmpty(latestPayload.AccessToken))
                return new McpOAuthTokenResolution(null, reconnectMsg);

            now = clock.GetUtcNow();
            // Another concurrent call already refreshed the token while we waited for the lock.
            if (latest.Version != token.Version
                && (latestPayload.ExpiresAt is null || latestPayload.ExpiresAt > now.AddSeconds(60)))
            {
                return new McpOAuthTokenResolution(latestPayload.AccessToken, null);
            }

            if (string.IsNullOrEmpty(latestPayload.RefreshToken))
            {
                if (forceRefresh || (latestPayload.ExpiresAt is not null && latestPayload.ExpiresAt <= now))
                {
                    await refreshStore.MarkNeedsReconnectAsync(latest, now, CancellationToken.None);
                    return new McpOAuthTokenResolution(null, reconnectMsg);
                }
                return new McpOAuthTokenResolution(latestPayload.AccessToken, null);
            }

            var clientSecret = await serverStore.OpenOAuthClientSecretAsync(server, ct);
            IReadOnlyList<ApprovedDestination> approved = [];
            if (await destinations.FindAsync(org, tokenEndpoint.Host, tokenEndpoint.Port, ct) is { Addresses.Count: > 0 } entry)
                approved = [ApprovedDestination.Of(entry)];

            McpOAuthTokenExchangeResult exchanged;
            try
            {
                // Do not cancel a rotating refresh-token exchange mid-flight once dispatched.
                exchanged = await oauthClient.RefreshTokenAsync(
                    tokenEndpoint,
                    clientId,
                    clientSecret,
                    latestPayload.RefreshToken,
                    McpRules.CanonicalResourceUri(mcpEndpoint),
                    approved,
                    CancellationToken.None);
            }
            catch (McpOAuthExchangeException ex) when (ex.IsInvalidGrant)
            {
                await refreshStore.MarkNeedsReconnectAsync(latest, clock.GetUtcNow(), CancellationToken.None);
                return new McpOAuthTokenResolution(null, reconnectMsg);
            }
            catch (McpOAuthExchangeException ex)
            {
                return new McpOAuthTokenResolution(null, $"Could not refresh \"{server.Name}\" OAuth token: {ex.Message}");
            }

            var refreshedNow = clock.GetUtcNow();
            var nextExpiresAt = exchanged.ExpiresInSeconds is { } secs
                ? refreshedNow.AddSeconds(secs)
                : (DateTimeOffset?)null;
            var nextPayload = new McpOAuthTokenPayload(
                exchanged.AccessToken,
                exchanged.RefreshToken ?? latestPayload.RefreshToken,
                nextExpiresAt,
                exchanged.TokenType ?? latestPayload.TokenType);

            await refreshStore.CommitRefreshAsync(
                latest,
                server,
                nextPayload,
                exchanged.Scope ?? latest.GrantedScopes,
                refreshedNow,
                CancellationToken.None);

            return new McpOAuthTokenResolution(nextPayload.AccessToken, null);
        }
        finally
        {
            gate.Release();
        }
    }
}
