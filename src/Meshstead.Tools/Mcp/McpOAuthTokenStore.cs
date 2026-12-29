using System.Text.Json;
using Marten;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Marten;

namespace Meshstead.Tools.Mcp;

/// <summary>
/// Persists per-person <see cref="McpOAuthToken"/> credentials and sealed <see cref="McpOAuthTokenPayload"/> blobs
/// via <see cref="SecretBox"/>, bound to org, person, server URL, AS issuer, and token endpoint origin.
/// </summary>
public sealed class McpOAuthTokenStore(IDocumentStore store, SecretKey key)
{
    public const string UniqueIndex = "mcp_oauth_token_org_person_server";

    public static SecretBinding BindOf(McpOAuthToken token, McpServer server) =>
        new(
            token.OrgId,
            token.PersonId,
            token.Id,
            "mcp-oauth",
            token.ServerSlug,
            [
                server.Url,
                server.OAuth?.AuthorizationServerIssuer ?? "",
                OriginOf(server.OAuth?.TokenEndpoint),
            ]);

    private static string OriginOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : "";

    public async Task<McpOAuthToken?> FindAsync(OrgId org, PersonId person, Guid serverId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.Query<McpOAuthToken>()
            .Where(t => t.OrgId == org.Value && t.PersonId == person.Value && t.ServerId == serverId)
            .SingleOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<McpOAuthToken>> ListForPersonAsync(OrgId org, PersonId person, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.Query<McpOAuthToken>()
            .Where(t => t.OrgId == org.Value && t.PersonId == person.Value)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<McpOAuthToken>> ListForServerAsync(OrgId org, Guid serverId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.Query<McpOAuthToken>()
            .Where(t => t.OrgId == org.Value && t.ServerId == serverId)
            .ToListAsync(ct);
    }

    public async Task<McpOAuthTokenPayload?> OpenPayloadAsync(McpOAuthToken token, McpServer server, CancellationToken ct)
    {
        if (!key.Present || token.SecretBlobId == Guid.Empty) return null;
        await using var q = store.QuerySession();
        var blob = await q.LoadAsync<SecretBlob>(token.SecretBlobId, ct);
        if (blob is null || !SecretBox.TryOpen(blob.ToSealed(), BindOf(token, server), key, out var json))
            return null;
        return DeserializePayload(json);
    }

    public async Task<IReadOnlyList<IMartenOp>> PrepareReplacementAsync(
        OrgId org,
        PersonId person,
        McpServer server,
        McpOAuthTokenPayload payload,
        string? grantedScopes,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!key.Present)
            throw new InvalidOperationException("There is no secrets key, so OAuth tokens cannot be sealed.");

        await using var q = store.QuerySession();
        var existing = await q.Query<McpOAuthToken>()
            .Where(t => t.OrgId == org.Value && t.PersonId == person.Value && t.ServerId == server.Id)
            .SingleOrDefaultAsync(ct);

        var next = new McpOAuthToken
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            OrgId = org.Value,
            PersonId = person.Value,
            ServerId = server.Id,
            ServerSlug = server.Slug,
            SecretBlobId = Guid.NewGuid(),
            GrantedScopes = grantedScopes,
            AccessTokenExpiresAt = payload.ExpiresAt,
            HasRefreshToken = !string.IsNullOrEmpty(payload.RefreshToken),
            NeedsReconnect = false,
            ConnectedAt = existing?.ConnectedAt ?? now,
            UpdatedAt = now,
            Version = existing?.Version ?? Guid.Empty,
        };

        var blob = SealBlob(next, server, payload, now);
        var ops = new List<IMartenOp>();
        if (existing is not null)
            ops.Add(new DeleteBlobOp(existing.SecretBlobId));
        ops.Add(new InsertBlobOp(blob));
        ops.Add(existing is not null ? new UpdateTokenOp(next) : new InsertTokenOp(next));
        return ops;
    }

    public async Task<McpOAuthToken> CommitRefreshAsync(
        McpOAuthToken current,
        McpServer server,
        McpOAuthTokenPayload nextPayload,
        string? grantedScopes,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!key.Present)
            throw new InvalidOperationException("There is no secrets key, so refreshed OAuth tokens cannot be sealed.");

        var updated = new McpOAuthToken
        {
            Id = current.Id,
            OrgId = current.OrgId,
            PersonId = current.PersonId,
            ServerId = current.ServerId,
            ServerSlug = server.Slug,
            SecretBlobId = Guid.NewGuid(),
            GrantedScopes = grantedScopes ?? current.GrantedScopes,
            AccessTokenExpiresAt = nextPayload.ExpiresAt,
            HasRefreshToken = !string.IsNullOrEmpty(nextPayload.RefreshToken),
            NeedsReconnect = false,
            ConnectedAt = current.ConnectedAt,
            UpdatedAt = now,
            Version = current.Version,
        };

        var newBlob = SealBlob(updated, server, nextPayload, now);
        await using var session = store.LightweightSession();
        session.Delete<SecretBlob>(current.SecretBlobId);
        session.Insert(newBlob);
        // Version-checked Update (never Store) so a concurrent disconnect cannot be resurrected.
        session.Update(updated);
        await session.SaveChangesAsync(ct);
        return updated;
    }

    public async Task MarkNeedsReconnectAsync(McpOAuthToken current, DateTimeOffset now, CancellationToken ct)
    {
        var updated = new McpOAuthToken
        {
            Id = current.Id,
            OrgId = current.OrgId,
            PersonId = current.PersonId,
            ServerId = current.ServerId,
            ServerSlug = current.ServerSlug,
            SecretBlobId = current.SecretBlobId,
            GrantedScopes = current.GrantedScopes,
            AccessTokenExpiresAt = current.AccessTokenExpiresAt,
            HasRefreshToken = current.HasRefreshToken,
            NeedsReconnect = true,
            ConnectedAt = current.ConnectedAt,
            UpdatedAt = now,
            Version = current.Version,
        };

        try
        {
            await using var session = store.LightweightSession();
            session.Update(updated);
            await session.SaveChangesAsync(ct);
        }
        catch (Exception)
        {
            // Ignore concurrency conflict if the user concurrently disconnected or reconnected.
        }
    }

    public static IEnumerable<IMartenOp> RemoveOps(IEnumerable<McpOAuthToken> tokens)
    {
        foreach (var token in tokens)
        {
            yield return MartenOps.Delete<McpOAuthToken>(token.Id);
            if (token.SecretBlobId != Guid.Empty)
                yield return MartenOps.Delete<SecretBlob>(token.SecretBlobId);
        }
    }

    public async Task<bool> StageDeleteForPersonAsync(
        IDocumentSession session,
        OrgId org,
        PersonId person,
        Guid serverId,
        CancellationToken ct)
    {
        var existing = await session.Query<McpOAuthToken>()
            .Where(t => t.OrgId == org.Value && t.PersonId == person.Value && t.ServerId == serverId)
            .SingleOrDefaultAsync(ct);
        if (existing is null) return false;
        session.Delete(existing);
        if (existing.SecretBlobId != Guid.Empty)
            session.Delete<SecretBlob>(existing.SecretBlobId);
        return true;
    }

    public async Task StageDeleteForServerAsync(
        IDocumentSession session,
        OrgId org,
        Guid serverId,
        CancellationToken ct)
    {
        var tokens = await session.Query<McpOAuthToken>()
            .Where(t => t.OrgId == org.Value && t.ServerId == serverId)
            .ToListAsync(ct);
        foreach (var token in tokens)
        {
            session.Delete(token);
            if (token.SecretBlobId != Guid.Empty)
                session.Delete<SecretBlob>(token.SecretBlobId);
        }
    }

    public async Task<IReadOnlyList<string>> AllSecretsAsync(CancellationToken ct)
    {
        if (!key.Present) return [];
        await using var q = store.QuerySession();
        var tokens = await q.Query<McpOAuthToken>().ToListAsync(ct);
        if (tokens.Count == 0) return [];

        var serverIds = tokens.Select(t => t.ServerId).Distinct().ToList();
        var servers = (await q.LoadManyAsync<McpServer>(ct, serverIds)).ToDictionary(s => s.Id);
        var blobIds = tokens.Select(t => t.SecretBlobId).Where(id => id != Guid.Empty).Distinct().ToList();
        var blobs = (await q.LoadManyAsync<SecretBlob>(ct, blobIds)).ToDictionary(b => b.Id);

        var secrets = new List<string>();
        foreach (var token in tokens)
        {
            if (!servers.TryGetValue(token.ServerId, out var server)) continue;
            if (!blobs.TryGetValue(token.SecretBlobId, out var blob)) continue;
            if (!SecretBox.TryOpen(blob.ToSealed(), BindOf(token, server), key, out var json)) continue;
            if (DeserializePayload(json) is not { } payload) continue;
            if (!string.IsNullOrEmpty(payload.AccessToken)) secrets.Add(payload.AccessToken);
            if (!string.IsNullOrEmpty(payload.RefreshToken)) secrets.Add(payload.RefreshToken);
        }
        return secrets;
    }

    private SecretBlob SealBlob(McpOAuthToken token, McpServer server, McpOAuthTokenPayload payload, DateTimeOffset now)
    {
        var json = JsonSerializer.Serialize(payload);
        var sealedSecret = SecretBox.Seal(json, BindOf(token, server), key);
        return new SecretBlob
        {
            Id = token.SecretBlobId,
            OrgId = token.OrgId,
            Owner = token.PersonId,
            CreatedAt = now,
            WrapNonce = sealedSecret.WrapNonce,
            WrappedDek = sealedSecret.WrappedDek,
            PayloadNonce = sealedSecret.PayloadNonce,
            Payload = sealedSecret.Payload,
        };
    }

    private static McpOAuthTokenPayload? DeserializePayload(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<McpOAuthTokenPayload>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class DeleteBlobOp(Guid blobId) : Wolverine.Marten.IMartenOp
    {
        public void Execute(IDocumentSession session) => session.Delete<SecretBlob>(blobId);
    }

    private sealed class InsertBlobOp(SecretBlob blob) : Wolverine.Marten.IMartenOp
    {
        public void Execute(IDocumentSession session) => session.Insert(blob);
    }

    private sealed class InsertTokenOp(McpOAuthToken token) : Wolverine.Marten.IMartenOp
    {
        public void Execute(IDocumentSession session) => session.Insert(token);
    }

    private sealed class UpdateTokenOp(McpOAuthToken token) : Wolverine.Marten.IMartenOp
    {
        public void Execute(IDocumentSession session) => session.Update(token);
    }
}

/// <summary>Feeds all sealed per-person MCP OAuth access and refresh tokens into global secret scrubbing.</summary>
public sealed class McpOAuthKnownSecrets(IServiceScopeFactory scopes) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<McpOAuthTokenStore>().AllSecretsAsync(ct);
    }
}
