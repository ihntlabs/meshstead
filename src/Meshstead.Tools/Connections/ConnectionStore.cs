using Marten;
using Meshstead.Sandbox.Protocol;
using Wolverine.Marten;

namespace Meshstead.Connections;

/// <summary>
/// The one reader and writer of <see cref="Connection"/> and <see cref="SecretBlob"/>. A secret is sealed (<see cref="SecretBox"/>) under a
/// binding built from the connection record, in the same commit that stores the record, so there is never a connection without its blob
/// or a blob without its connection, and a secret opens only for the record it was sealed for, as that record stands now. Without a
/// secrets key (<see cref="SecretKey.Present"/>) nothing is stored and nothing opens.
/// </summary>
public sealed class ConnectionStore(IDocumentStore store, SecretKey key)
{
    /// <summary>
    /// The unique index on (org, owner, kind), under a fixed name, so a writer can tell "the same person connected the same kind at the
    /// same moment" (<see cref="StoreRaces.IsUniqueViolationOn"/>) from any other violation. It leads with the org and the owner, so
    /// finding one connection and listing a person's connections both use it.
    /// </summary>
    public const string UniqueIndex = "connection_org_owner_kind";

    /// <summary>
    /// Connects <paramref name="owner"/>'s <paramref name="kind"/>: seals <paramref name="secret"/> under the new connection and stores both,
    /// replacing the owner's earlier connection of the kind and its blob, in one commit. The origins are the kind's catalog hosts as
    /// <c>https://{host}:443</c> (<paramref name="origins"/> must then be empty), or, for a kind that asks for an address, exactly the one
    /// origin given, which must be as <see cref="Origin.TryParse"/> writes it.
    /// </summary>
    /// <exception cref="ArgumentException">The origins do not fit the kind, or one is not canonical; or the commit name or email is not one (<see cref="CommitIdentity"/>).</exception>
    /// <exception cref="InvalidOperationException">There is no secrets key, or one of a catalog kind's hosts is not a host.</exception>
    /// <exception cref="ConnectionRaceException">The same person's connection of the kind was saved at the same moment, and that one won.</exception>
    public async Task<Connection> SaveAsync(OrgId org, PersonId owner, IConnectionKind kind, string account, IReadOnlyList<Origin> origins, string secret,
        string? commitName, string? commitEmail, CancellationToken ct)
    {
        // The candidate is prepared and sealed before any session opens: what the store can refuse (a bad kind, secret or
        // origins, no key) is refused without the database being asked anything, exactly as this method always behaved.
        var prepared = Prepare(org, owner, kind, account, origins, secret, commitName, commitEmail);
        await using var session = store.LightweightSession();
        var earlier = await session.Query<Connection>()
            .Where(c => c.OrgId == org.Value && c.Owner == owner.Value && c.Kind == kind.Id)
            .SingleOrDefaultAsync(ct);
        prepared.Op(earlier).Execute(session);
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception e) when (StoreRaces.IsUniqueViolationOn(e, UniqueIndex))
        {
            throw new ConnectionRaceException(e);
        }
        return prepared.Connection;
    }

    /// <summary>
    /// The one write a connect is: seals <paramref name="secret"/> under the new connection and builds the op that deletes
    /// <paramref name="earlier"/> and its blob (when one is given) and inserts the new pair, so a replacement lands in one commit
    /// and the unique index still refuses a same-kind race. Pure: it writes nothing; the caller executes the op in its own
    /// transaction (an endpoint returns it, <see cref="SaveAsync"/> executes it). Everything <see cref="SaveAsync"/> checks and
    /// seals is checked and sealed here, so the two never disagree, and the candidate is prepared before the earlier row is read.
    /// </summary>
    /// <exception cref="ArgumentException">The origins do not fit the kind, or one is not canonical; or the commit name or email is not one (<see cref="CommitIdentity"/>).</exception>
    /// <exception cref="InvalidOperationException">There is no secrets key, or one of a catalog kind's hosts is not a host.</exception>
    public ConnectionChange Replacement(OrgId org, PersonId owner, IConnectionKind kind, string account, IReadOnlyList<Origin> origins, string secret,
        string? commitName, string? commitEmail, Connection? earlier)
    {
        var prepared = Prepare(org, owner, kind, account, origins, secret, commitName, commitEmail);
        return new ConnectionChange(prepared.Connection, earlier?.Id, prepared.Op(earlier));
    }

    // Everything a save can be refused for, checked and sealed with no database in sight: what SaveAsync and Replacement share,
    // so the two never disagree about what a candidate is. Throws exactly what SaveAsync always threw, before it asks anything.
    private Prepared Prepare(OrgId org, PersonId owner, IConnectionKind kind, string account, IReadOnlyList<Origin> origins, string secret,
        string? commitName, string? commitEmail)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrEmpty(secret);
        if (!key.Present) throw new InvalidOperationException("There is no secrets key, so no connection can be stored.");
        // What a kind's check answered is what Git will be told, so it is checked here as the sandbox checks it again.
        if (commitName is not null && !CommitIdentity.IsName(commitName)) throw new ArgumentException("The commit name is not usable.", nameof(commitName));
        if (commitEmail is not null && !CommitIdentity.IsEmail(commitEmail)) throw new ArgumentException("The commit email is not usable.", nameof(commitEmail));
        var recorded = OriginsOf(kind, origins);

        var connection = new Connection
        {
            Id = Guid.NewGuid(), OrgId = org.Value, Owner = owner.Value, Kind = kind.Id, Account = account, Origins = recorded,
            CommitName = commitName, CommitEmail = commitEmail, SecretBlobId = Guid.NewGuid(), ConnectedAt = DateTimeOffset.UtcNow,
        };
        var sealedSecret = SecretBox.Seal(secret, connection.Bind(), key);
        var blob = new SecretBlob
        {
            Id = connection.SecretBlobId, OrgId = connection.OrgId, Owner = connection.Owner, CreatedAt = connection.ConnectedAt,
            WrapNonce = sealedSecret.WrapNonce, WrappedDek = sealedSecret.WrappedDek, PayloadNonce = sealedSecret.PayloadNonce, Payload = sealedSecret.Payload,
        };
        return new Prepared(connection, blob);
    }

    /// <summary>A save's candidate: the sealed connection and its blob, and the op that lands the replacement.</summary>
    private sealed record Prepared(Connection Connection, SecretBlob Blob)
    {
        public IMartenOp Op(Connection? earlier) => new ReplacementOp(Connection, Blob, earlier);
    }

    /// <summary>The owner's connection of <paramref name="connectionId"/> in <paramref name="org"/>, or null: there is none, or it is not the owner's.</summary>
    public async Task<Connection?> FindAsync(OrgId org, PersonId owner, Guid connectionId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var connection = await q.LoadAsync<Connection>(connectionId, ct);
        return connection is not null && connection.OrgId == org.Value && connection.Owner == owner.Value ? connection : null;
    }

    /// <summary>The owner's connection of <paramref name="kind"/> in <paramref name="org"/>, or null.</summary>
    public async Task<Connection?> FindAsync(OrgId org, PersonId owner, string kind, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.Query<Connection>()
            .Where(c => c.OrgId == org.Value && c.Owner == owner.Value && c.Kind == kind)
            .SingleOrDefaultAsync(ct);
    }

    /// <summary>The owner's connections in <paramref name="org"/>, by kind (ordinal).</summary>
    public async Task<IReadOnlyList<Connection>> ListAsync(OrgId org, PersonId owner, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var all = await q.Query<Connection>().Where(c => c.OrgId == org.Value && c.Owner == owner.Value).ToListAsync(ct);
        return [.. all.OrderBy(c => c.Kind, StringComparer.Ordinal)];
    }

    /// <summary>True when <paramref name="orgId"/> has at least one connection of <paramref name="kind"/>.</summary>
    public static Task<bool> AnyKindInOrgAsync(IQuerySession session, Guid orgId, string kind, CancellationToken ct) =>
        session.Query<Connection>().AnyAsync(c => c.OrgId == orgId && c.Kind == kind, ct);

    /// <summary>
    /// The connection's secret, or null when it cannot be read: no key, no blob, another key, a blob sealed for another connection, or a
    /// record edited since (its account or origins, its kind, owner or org). Never throws for that.
    /// </summary>
    public async Task<string?> SecretOfAsync(Connection connection, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var blob = await q.LoadAsync<SecretBlob>(connection.SecretBlobId, ct);
        return blob is not null && SecretBox.TryOpen(blob.ToSealed(), connection.Bind(), key, out var secret) ? secret : null;
    }

    /// <summary>The secret of every connection that can be read, in every org. Unreadable ones are skipped.</summary>
    public async Task<IReadOnlyList<string>> AllSecretsAsync(CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var connections = await q.Query<Connection>().ToListAsync(ct);
        var blobs = (await q.LoadManyAsync<SecretBlob>(ct, connections.Select(c => c.SecretBlobId).Distinct().ToList())).ToDictionary(b => b.Id);
        var secrets = new List<string>();
        foreach (var c in connections)
            if (blobs.TryGetValue(c.SecretBlobId, out var blob) && SecretBox.TryOpen(blob.ToSealed(), c.Bind(), key, out var secret))
                secrets.Add(secret);
        return secrets;
    }

    /// <summary>
    /// Deletes the connection and its blob in one commit. False, and nothing deleted, unless <paramref name="connectionId"/> is
    /// <paramref name="owner"/>'s connection in <paramref name="org"/>.
    /// </summary>
    public async Task<bool> RemoveAsync(OrgId org, PersonId owner, Guid connectionId, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var connection = await session.LoadAsync<Connection>(connectionId, ct);
        if (connection is null || connection.OrgId != org.Value || connection.Owner != owner.Value) return false;
        RemoveOp(connection).Execute(session);
        await session.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>The write an endpoint returns to remove <paramref name="connection"/>: the record and its blob, in the endpoint's one commit.</summary>
    public static IMartenOp RemoveOp(Connection connection) => new Removal(connection.Id, connection.SecretBlobId);

    // What Replacement returns: the earlier pair (when there is one) and the new pair in one unit of work, so a replace is one
    // commit and a failed one leaves the first pair standing.
    private sealed class ReplacementOp(Connection connection, SecretBlob blob, Connection? earlier) : IMartenOp
    {
        public void Execute(IDocumentSession session)
        {
            if (earlier is not null)
            {
                session.Delete(earlier);
                session.Delete<SecretBlob>(earlier.SecretBlobId);
            }
            session.Insert(blob);
            session.Insert(connection);
        }
    }

    private sealed class Removal(Guid connectionId, Guid blobId) : IMartenOp
    {
        public void Execute(IDocumentSession session)
        {
            session.Delete<Connection>(connectionId);
            session.Delete<SecretBlob>(blobId);
        }
    }

    // A catalog kind records https on 443 at each of its hosts; a kind that asks for an address records the one it was given. Both
    // are checked, so a caller cannot send a catalog kind's secret anywhere else, nor an address kind's to two places or to none.
    private static List<string> OriginsOf(IConnectionKind kind, IReadOnlyList<Origin> given)
    {
        // That a kind is one of the two shapes is checked once, when its plugin is registered (ToolsServices.AddMeshsteadPlugin).
        var catalog = kind.Hosts.Count > 0;
        if (catalog)
        {
            if (given.Count != 0) throw new ArgumentException($"The origins of {kind.Id} come from its hosts: none are given.", nameof(given));
            return [.. kind.Hosts
                .Select(h => Origin.TryParse($"https://{h}", out var o) ? o.ToString() : throw new InvalidOperationException($"A host of {kind.Id} is not a host."))
                .Distinct().Order(StringComparer.Ordinal)];
        }

        if (given.Count != 1) throw new ArgumentException($"{kind.Id} is connected at exactly one address.", nameof(given));
        // An origin built by hand, not read by TryParse, may not be canonical: reading its text back must give it again.
        if (!Origin.TryParse(given[0].ToString(), out var canonical) || canonical != given[0])
            throw new ArgumentException("The origin is not in canonical form.", nameof(given));
        return [canonical.ToString()];
    }
}
