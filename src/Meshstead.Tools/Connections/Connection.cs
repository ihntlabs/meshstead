namespace Meshstead.Connections;

/// <summary>
/// One person's connection of one kind in one org (a home hub on the person's network, a mail account): what it is, who owns it, where its secret may be
/// sent, and which <see cref="SecretBlob"/> holds the secret. It holds no secret. One per org, owner and kind
/// (<see cref="ConnectionStore.UniqueIndex"/>): connecting again replaces it. <see cref="Account"/> and <see cref="Origins"/> are bound into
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

    public Guid SecretBlobId { get; set; }
    public DateTimeOffset ConnectedAt { get; set; }

    /// <summary>What this connection's secret is sealed to, built from the record as it stands now.</summary>
    internal SecretBinding Bind() => new(OrgId, Owner, Id, Kind, Account, Origins);
}

/// <summary>Two connections of one kind were saved for one person at the same moment, and this one lost. The route answers 409 and the card stays.</summary>
public sealed class ConnectionRaceException(Exception inner)
    : Exception("Another connection of this kind was saved for this person at the same moment.", inner);
