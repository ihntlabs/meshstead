using System.Text.Json.Serialization;
using Meshstead.Connections;
using Meshstead.Tools;

namespace Meshstead.Web.Connections;

/// <summary>
/// The body of <c>PUT /api/me/connections/{kind}</c>: the candidate secret (and, for an address kind, the target address),
/// write-only. Never prints the secret in <see cref="ToString"/> so logs, envelopes, and spans never capture the token.
/// </summary>
public sealed record ServiceConnectionInput(string Secret, string? Address = null)
{
    public override string ToString() => nameof(ServiceConnectionInput);
}

/// <summary>
/// What <c>GET /api/me/connections</c> answers for one registered non-Git connection kind: the card's server-rendered text
/// (display name, secret field label/help/link, optional address field label/help) and, where the caller has connected it,
/// the connected state (id, canonical origin for address kinds, account name, timestamp). Never holds a secret.
/// </summary>
public sealed record ServiceConnectionView(
    Guid? Id,
    string Kind,
    string DisplayName,
    string SecretLabel,
    string SecretHelp,
    string? HelpUrl,
    string? AddressLabel,
    string? AddressHelp,
    string? Address,
    string? Account,
    DateTimeOffset? ConnectedAt,
    [property: JsonPropertyName("oauth"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConnectionOAuthView? OAuth = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReconnectRequired = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DateTimeOffset? AccessTokenExpiresAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasRefreshToken = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? LastRefreshError = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ConnectedViaOAuth = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SupportsUpstreamRevocation = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConnectedAppsUrl = null)
{
    /// <summary>Builds the card view for <paramref name="kind"/> and optional <paramref name="connection"/>.</summary>
    public static ServiceConnectionView Of(IConnectionKind kind, Connection? connection, ConnectionOAuthView? oauth = null)
    {
        var oauthKind = kind as IOAuthConnectionKind;
        var connectedViaOAuth = connection?.ConnectedViaOAuth ?? false;
        var isOAuthConnection = connection is not null && (connection.ConnectedViaOAuth || connection.RefreshTokenBlobId is not null);
        var supportsUpstreamRevocation = isOAuthConnection
            && oauthKind is not null
            && !string.IsNullOrWhiteSpace(oauthKind.OAuth.RevocationEndpoint)
            && (oauthKind.OAuth.RevocationProtocol != OAuthRevocationProtocol.GitHubAppToken || oauth?.Available == true);
        var connectedAppsUrl = isOAuthConnection
            ? oauthKind?.OAuth.ConnectedAppsUrl
            : null;

        return new(
            connection?.Id,
            kind.Id,
            kind.DisplayName,
            kind.SecretLabel,
            kind.SecretHelp,
            kind.HelpUrl,
            kind.AddressLabel,
            kind.AddressHelp,
            kind.Hosts.Count == 0 ? connection?.Origins.FirstOrDefault() : null,
            connection?.Account,
            connection?.ConnectedAt,
            oauth,
            connection?.ReconnectRequired ?? false,
            connection?.AccessTokenExpiresAt,
            connection?.RefreshTokenBlobId is not null,
            connection?.LastRefreshError,
            connectedViaOAuth,
            supportsUpstreamRevocation,
            connectedAppsUrl);
    }
}

/// <summary>
/// What <c>PUT /api/me/connections/{kind}</c>'s loader supplies the handler: the validated kind, parsed address origin (when
/// the kind asks for an address), check result, any earlier connection to replace, and any newly approved local-network
/// destination and its audit row to insert atomically.
/// </summary>
public sealed record ServiceConnectionPlan(
    IConnectionKind Kind,
    Origin? AddressOrigin,
    ConnectionCheck Check,
    Connection? Earlier,
    InternalDestination? NewDestination,
    DestinationAudit? DestinationAudit);
