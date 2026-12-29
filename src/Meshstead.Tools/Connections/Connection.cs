namespace Meshstead.Connections;

/// <summary>
/// The one write a connect is: the new <see cref="Connection"/> (whose <see cref="Connection.SecretBlobId"/> names the new
/// <see cref="SecretBlob"/> the op inserts with it), the id of the connection it replaces (<see cref="ReplacedId"/>, null on a
/// first connect) and the op that lands both pairs in one commit. Built by <see cref="ConnectionStore.Replacement"/>; the op is
/// executed by the caller's own transaction (returned from an endpoint, or run by <see cref="ConnectionStore.SaveAsync"/>).
/// </summary>
public sealed record ConnectionChange(Connection Connection, Guid? ReplacedId, Wolverine.Marten.IMartenOp Op);

/// <summary>
/// One person's connection of one kind in one org (a home hub on the person's network, a mail account): what it is, who owns it, where its secret may be
/// sent, and which <see cref="SecretBlob"/> holds the secret. It holds no secret. One per org, owner and kind
/// (<see cref="ConnectionStore.UniqueIndex"/>): connecting again replaces it. <see cref="Account"/>, <see cref="Origins"/> and the commit identity are bound into
/// the sealed secret, so a record edited behind the store's back no longer opens its secret. Read and written only by
/// <see cref="ConnectionStore"/>.
/// </summary>
public sealed class Connection
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid Owner { get; set; }

    /// <summary>The kind's id (<see cref="IConnectionKind.Id"/>).</summary>
    public string Kind { get; set; } = "";

    /// <summary>What the connection shows as, as the kind's check answered it when the secret was connected.</summary>
    public string Account { get; set; } = "";

    /// <summary>The canonical origins (<see cref="Origin.ToString"/>) the secret may be sent to, sorted, once each: <c>https://api.fastmail.com:443</c>, <c>http://10.0.0.20:8123</c>.</summary>
    public List<string> Origins { get; set; } = [];

    /// <summary>The name Git records on a commit made with this connection, as the kind's check answered it. Null for none, and on a connection made before there was one.</summary>
    public string? CommitName { get; set; }

    /// <summary>The email Git records with <see cref="CommitName"/>. Null as that is.</summary>
    public string? CommitEmail { get; set; }

    public Guid SecretBlobId { get; set; }
    public DateTimeOffset ConnectedAt { get; set; }

    /// <summary>Optional sealed refresh-token blob id, bound with <see cref="BindRefresh"/> (distinct from <see cref="Bind"/>).</summary>
    public Guid? RefreshTokenBlobId { get; set; }

    /// <summary>When the current access token expires, if reported by the provider.</summary>
    public DateTimeOffset? AccessTokenExpiresAt { get; set; }

    /// <summary>True when a token refresh failed and the person must reconnect this account.</summary>
    public bool ReconnectRequired { get; set; }

    /// <summary>Concise sanitized summary of the most recent refresh failure (never contains secrets or stack traces).</summary>
    public string? LastRefreshError { get; set; }

    /// <summary>When the access token was last successfully refreshed.</summary>
    public DateTimeOffset? LastRefreshedAt { get; set; }

    /// <summary>True when this connection was created through an OAuth 2.0 flow (as opposed to a manual token/PAT).</summary>
    public bool ConnectedViaOAuth { get; set; }

    [Marten.Schema.Version, System.Text.Json.Serialization.JsonIgnore]
    public Guid Version { get; set; }

    /// <summary>What this connection's secret is sealed to, built from the record as it stands now.</summary>
    internal SecretBinding Bind() => new(OrgId, Owner, Id, Kind, Account, Origins, CommitName, CommitEmail);

    /// <summary>What this connection's refresh token is sealed to, distinct from <see cref="Bind"/> so blobs cannot be swapped.</summary>
    internal SecretBinding BindRefresh() => new(OrgId, Owner, Id, Kind + ":refresh", Account, Origins, CommitName, CommitEmail);
}

/// <summary>
/// Two connections of one kind were saved for one person at the same moment, and this one lost. The route answers 409 and the
/// card stays. <see cref="Race"/> is the fixed sentence the 409 carries (Program's unique-race middleware), never the
/// exception's text.
/// </summary>
public sealed class ConnectionRaceException(Exception inner)
    : Exception(Race, inner)
{
    /// <summary>The fixed race sentence: the 409's title, and the message of every <see cref="ConnectionRaceException"/>.</summary>
    public const string Race = "Another connection of this kind was saved for this person at the same moment.";
}
