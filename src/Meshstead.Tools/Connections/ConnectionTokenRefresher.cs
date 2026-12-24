using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Connections;

public sealed record ConnectionTokenRefreshResult(
    string AccessToken,
    string? RefreshToken,
    int? ExpiresInSeconds);

public sealed class ConnectionTokenRefreshException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Performs an OAuth <c>grant_type=refresh_token</c> exchange for a <see cref="Connection"/>.
/// Implemented in <c>Meshstead.Web</c> via <c>IOAuthCodeExchanger</c>.
/// </summary>
public interface IConnectionOAuthRefresher
{
    Task<ConnectionTokenRefreshResult> RefreshAccessTokenAsync(
        string tokenEndpoint,
        string clientId,
        string clientSecret,
        string refreshToken,
        CancellationToken ct);
}

/// <summary>
/// Creates lazy, single-flight <see cref="IEphemeralSecretSource"/> instances backed by <see cref="ConnectionStore"/>
/// and <see cref="EphemeralSecretRefresher"/>. Never logs or returns secret values in error messages.
/// </summary>
public sealed class ConnectionTokenRefresher(
    IServiceScopeFactory scopes,
    IOAuthClientResolver oauthClients,
    IEnumerable<IConnectionKind> kinds,
    IConnectionOAuthRefresher oauthRefresher,
    EphemeralSecretRefresher refresher,
    TimeProvider? time = null,
    ILogger<ConnectionTokenRefresher>? logger = null)
{
    private readonly EphemeralSecretRefresher _refresher = refresher;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ILogger _log = logger ?? NullLogger<ConnectionTokenRefresher>.Instance;
    private readonly Dictionary<string, IOAuthConnectionKind> _oauthKinds = kinds
        .OfType<IOAuthConnectionKind>()
        .ToDictionary(k => k.Id, StringComparer.OrdinalIgnoreCase);

    public static string KeyFor(Guid connectionId) => $"connection:{connectionId:N}";

    /// <summary>Returns an <see cref="IEphemeralSecretSource"/> for <paramref name="connection"/>.</summary>
    public IEphemeralSecretSource CreateSource(Connection connection, string? initialAccessToken = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var seed = !string.IsNullOrEmpty(initialAccessToken)
            ? new EphemeralSecretValue(initialAccessToken, connection.AccessTokenExpiresAt)
            : null;
        return new Source(
            this,
            KeyFor(connection.Id),
            new OrgId(connection.OrgId),
            new PersonId(connection.Owner),
            connection.Id,
            seed);
    }

    public void Invalidate(Guid connectionId) => _refresher.Invalidate(KeyFor(connectionId));

    private async Task<EphemeralSecretResult> RefreshFromStoreAsync(
        OrgId org,
        PersonId owner,
        Guid connectionId,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ConnectionStore>();

        var latest = await store.FindAsync(org, owner, connectionId, ct);
        if (latest is null)
            return EphemeralSecretResult.Fail("The connected account was removed.");
        if (latest.ReconnectRequired)
            return EphemeralSecretResult.Fail(latest.LastRefreshError ?? "Reconnect required in Settings → Integrations.");

        var now = _time.GetUtcNow();
        var currentAccess = await store.SecretOfAsync(latest, ct);
        if (!string.IsNullOrEmpty(currentAccess)
            && (latest.AccessTokenExpiresAt is null || latest.AccessTokenExpiresAt.Value - now > EphemeralSecretRefresher.RefreshSkew))
        {
            return EphemeralSecretResult.Ok(currentAccess, latest.AccessTokenExpiresAt);
        }

        var refreshToken = await store.RefreshTokenOfAsync(latest, ct);
        if (string.IsNullOrEmpty(refreshToken))
        {
            if (!string.IsNullOrEmpty(currentAccess)
                && (latest.AccessTokenExpiresAt is null || latest.AccessTokenExpiresAt.Value > now))
            {
                return EphemeralSecretResult.Ok(currentAccess, latest.AccessTokenExpiresAt);
            }

            const string missingMsg = "The connected account token expired and has no refresh token; reconnect in Settings → Integrations.";
            await store.MarkReconnectRequiredAsync(org, owner, connectionId, missingMsg, CancellationToken.None);
            return EphemeralSecretResult.Fail(missingMsg);
        }

        if (!_oauthKinds.TryGetValue(latest.Kind, out var oauthKind))
        {
            const string unsupportedMsg = "This connection does not support automatic token refresh; reconnect in Settings → Integrations.";
            await store.MarkReconnectRequiredAsync(org, owner, connectionId, unsupportedMsg, CancellationToken.None);
            return EphemeralSecretResult.Fail(unsupportedMsg);
        }

        var client = await oauthClients.ResolveAsync(latest.OrgId, oauthKind.OAuth.Id, ct);
        if (client is null)
        {
            const string unconfiguredMsg = "OAuth credentials are not configured for this connection.";
            await store.MarkReconnectRequiredAsync(org, owner, connectionId, unconfiguredMsg, CancellationToken.None);
            return EphemeralSecretResult.Fail(unconfiguredMsg);
        }

        ConnectionTokenRefreshResult refreshed;
        try
        {
            // Do not cancel a rotating refresh-token exchange mid-flight once dispatched.
            refreshed = await oauthRefresher.RefreshAccessTokenAsync(
                oauthKind.OAuth.TokenEndpoint,
                client.ClientId,
                client.ClientSecret,
                refreshToken,
                CancellationToken.None);
        }
        catch (ConnectionTokenRefreshException ex)
        {
            var err = ConnectionStore.SanitizeRefreshError(ex.Message);
            await store.MarkReconnectRequiredAsync(org, owner, connectionId, err, CancellationToken.None);
            _log.LogWarning("Connection token refresh failed for {ConnectionId} ({Kind}): {Code}",
                connectionId, latest.Kind, ex.Code);
            return EphemeralSecretResult.Fail(err);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            const string err = "Token refresh failed unexpectedly; reconnect in Settings → Integrations.";
            await store.MarkReconnectRequiredAsync(org, owner, connectionId, err, CancellationToken.None);
            _log.LogWarning("Connection token refresh threw {ErrorType} for {ConnectionId} ({Kind})",
                ex.GetType().Name, connectionId, latest.Kind);
            return EphemeralSecretResult.Fail(err);
        }

        var refreshedAt = _time.GetUtcNow();
        DateTimeOffset? newExpiresAt = refreshed.ExpiresInSeconds is { } secs and > 0
            ? refreshedAt.AddSeconds(secs)
            : null;

        var committed = await store.CommitRefreshAsync(
            latest,
            refreshed.AccessToken,
            refreshed.RefreshToken,
            newExpiresAt,
            refreshedAt,
            CancellationToken.None);
        if (committed is null)
            return EphemeralSecretResult.Fail("The connected account was removed or replaced.");

        return EphemeralSecretResult.Ok(refreshed.AccessToken, newExpiresAt);
    }

    private sealed class Source(
        ConnectionTokenRefresher owner,
        string key,
        OrgId org,
        PersonId person,
        Guid connectionId,
        EphemeralSecretValue? seed) : IEphemeralSecretSource
    {
        public string Key => key;

        public ValueTask<EphemeralSecretResult> ResolveAsync(CancellationToken ct) =>
            owner._refresher.GetOrRefreshAsync(
                key,
                seed,
                token => owner.RefreshFromStoreAsync(org, person, connectionId, token),
                ct);

        public override string ToString() => $"ConnectionTokenSource({key})";
    }
}
