using System.Text.Json.Serialization;
using Meshstead.Connections;

namespace Meshstead.Web.Connections;

/// <summary>
/// The body of PUT /api/me/git/connections/{kind}: the candidate secret, write-only. It never prints the secret: a body that
/// printed its members would put the token in every log, envelope and span that records the message it travelled in.
/// </summary>
public sealed record GitConnectionInput(string Secret)
{
    public override string ToString() => nameof(GitConnectionInput);
}

/// <summary>
/// What GET /api/me/git/connections answers for one registered Git provider: the card's server-rendered text (the kind, its
/// display name, the secret field's label, where to make a secret, the help link) and, where the caller has connected it, the
/// connected state (the connection's id, the account the provider named, when it connected). No token, no token suffix, no
/// fingerprint: an unconnected provider's card holds no id, no account and no time.
/// </summary>
public sealed record OAuthScopeOptionView(string Id, string Label);

public sealed record ConnectionOAuthView(
    bool Available,
    IReadOnlyList<OAuthScopeOptionView> ScopeOptions,
    bool SupportsUpstreamRevocation = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConnectedAppsUrl = null);

public sealed record GitConnectionView(
    Guid? Id, string Kind, string DisplayName, string SecretLabel, string SecretHelp,
    string? HelpUrl, string? Account, DateTimeOffset? ConnectedAt,
    [property: JsonPropertyName("oauth"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConnectionOAuthView? OAuth = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReconnectRequired = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DateTimeOffset? AccessTokenExpiresAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasRefreshToken = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? LastRefreshError = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ConnectedViaOAuth = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SupportsUpstreamRevocation = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConnectedAppsUrl = null)
{
    /// <summary>The card for <paramref name="kind"/>: <paramref name="connection"/>'s state where the caller has connected one.</summary>
    public static GitConnectionView Of(IGitConnectionKind kind, Connection? connection, ConnectionOAuthView? oauth = null)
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
            connection?.Id, kind.Id, kind.DisplayName, kind.SecretLabel, kind.SecretHelp, kind.HelpUrl,
            connection?.Account, connection?.ConnectedAt, oauth,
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
/// What PUT /api/me/git/connections/{kind} answers when the install itself refuses: one fixed sentence per refusal, never the
/// candidate, never anything the provider sent.
/// </summary>
public static class GitConnectionProblems
{
    /// <summary>
    /// 503's title when the install has no usable secrets key: nothing can be sealed, so the connect is refused here, before
    /// the provider is asked anything and before the candidate secret leaves for a check.
    /// </summary>
    public const string NoKey = "Meshstead has no secrets key, so no connection can be stored. An administrator must add one and restart the server.";
}

/// <summary>
/// What PUT's loader supplies the method: the registered Git provider the route named, the answer of the candidate check it ran
/// against the provider, and the caller's earlier connection of the kind (the one the save replaces), loaded through the store.
/// </summary>
public sealed record GitConnectionPlan(IGitConnectionKind Kind, ConnectionCheck Check, Connection? Earlier);
