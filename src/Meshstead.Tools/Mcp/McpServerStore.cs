using Marten;
using Meshstead.Connections;
using Meshstead.Mcp;

namespace Meshstead.Tools.Mcp;

/// <summary>Persists org-scoped <see cref="McpServer"/> configs and sealed auth secrets via <see cref="SecretBox"/>.</summary>
public sealed class McpServerStore(IDocumentStore store, SecretKey key)
{
    public const string UniqueIndex = "mcp_server_org_slug";

    public static SecretBinding BindOf(McpServer s) =>
        new(s.OrgId, Guid.Empty, s.Id, "mcp-server", s.Slug, [s.Url, s.AuthHeaderName ?? ""]);

    public async Task<IReadOnlyList<McpServer>> ListAsync(OrgId org, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var list = await q.Query<McpServer>()
            .Where(m => m.OrgId == org.Value)
            .ToListAsync(ct);
        return [.. list.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Slug, StringComparer.Ordinal)];
    }

    public async Task<McpServer?> FindBySlugAsync(OrgId org, string slug, CancellationToken ct)
    {
        if (!McpRules.TryNormalizeSlug(slug, out var normalized, out _)) return null;
        await using var q = store.QuerySession();
        return await q.Query<McpServer>()
            .Where(m => m.OrgId == org.Value && m.Slug == normalized)
            .SingleOrDefaultAsync(ct);
    }

    public async Task<(McpServer Server, McpToolSpec Spec)?> FindToolAsync(OrgId org, string toolName, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var servers = await q.Query<McpServer>()
            .Where(m => m.OrgId == org.Value)
            .ToListAsync(ct);
        foreach (var server in servers)
        {
            var spec = server.Tools?.FirstOrDefault(t => string.Equals(t.ToolName, toolName, StringComparison.Ordinal));
            if (spec is not null) return (server, spec);
        }
        return null;
    }

    public async Task<string?> OpenSecretAsync(McpServer server, CancellationToken ct)
    {
        if (server.AuthKind == McpAuthKind.None || server.SecretBlobId is not { } blobId || !key.Present)
            return null;
        await using var q = store.QuerySession();
        var blob = await q.LoadAsync<SecretBlob>(blobId, ct);
        return blob is not null && SecretBox.TryOpen(blob.ToSealed(), BindOf(server), key, out var secret)
            ? secret
            : null;
    }

    public sealed record PreparedUpsert(McpServer Server, SecretBlob? NewBlob, Guid? DeleteOldBlobId, McpServer? Existing)
    {
        public void Execute(IDocumentSession session)
        {
            if (Existing is not null)
                session.Delete(Existing);
            if (DeleteOldBlobId is { } oldBlobId)
                session.Delete<SecretBlob>(oldBlobId);
            if (NewBlob is not null)
                session.Insert(NewBlob);
            session.Insert(Server);
        }
    }

    public async Task<PreparedUpsert> PrepareUpsertAsync(
        OrgId org,
        string slug,
        string name,
        string url,
        McpAuthKind authKind,
        string? authHeaderName,
        string? newSecret,
        bool enabled,
        IReadOnlyList<McpToolSpec> tools,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var existing = await q.Query<McpServer>()
            .Where(m => m.OrgId == org.Value && m.Slug == slug)
            .SingleOrDefaultAsync(ct);

        if (existing is null)
        {
            var count = await q.Query<McpServer>().CountAsync(m => m.OrgId == org.Value, ct);
            if (count >= McpRules.MaxServersPerOrg)
                throw new InvalidOperationException($"At most {McpRules.MaxServersPerOrg} MCP servers are allowed per org.");
        }

        string? plainSecret = null;
        if (authKind != McpAuthKind.None)
        {
            if (!key.Present)
                throw new InvalidOperationException("There is no secrets key, so MCP auth secrets cannot be sealed.");
            if (!string.IsNullOrEmpty(newSecret))
            {
                plainSecret = newSecret;
            }
            else if (existing?.SecretBlobId is { } prevBlobId)
            {
                var oldBlob = await q.LoadAsync<SecretBlob>(prevBlobId, ct);
                if (oldBlob is null || !SecretBox.TryOpen(oldBlob.ToSealed(), BindOf(existing), key, out var kept))
                    throw new InvalidOperationException("The existing auth secret could not be read; enter a new token.");
                plainSecret = kept;
            }
            else
            {
                throw new ArgumentException("Enter a token or secret for the selected authentication type.");
            }
        }

        var next = new McpServer
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            OrgId = org.Value,
            Slug = slug,
            Name = name,
            Url = url,
            Enabled = enabled,
            AuthKind = authKind,
            AuthHeaderName = authKind == McpAuthKind.Header ? authHeaderName : null,
            SecretBlobId = plainSecret is not null ? Guid.NewGuid() : null,
            Tools = [.. tools],
            LastSyncedAt = now,
            LastSyncError = null,
            UpdatedAt = now,
        };

        SecretBlob? newBlob = null;
        if (plainSecret is not null)
        {
            var sealedSecret = SecretBox.Seal(plainSecret, BindOf(next), key);
            newBlob = new SecretBlob
            {
                Id = next.SecretBlobId!.Value,
                OrgId = next.OrgId,
                Owner = Guid.Empty,
                CreatedAt = now,
                WrapNonce = sealedSecret.WrapNonce,
                WrappedDek = sealedSecret.WrappedDek,
                PayloadNonce = sealedSecret.PayloadNonce,
                Payload = sealedSecret.Payload,
            };
        }

        return new PreparedUpsert(next, newBlob, existing?.SecretBlobId, existing);
    }

    public async Task<bool> DeleteAsync(OrgId org, string slug, CancellationToken ct)
    {
        if (!McpRules.TryNormalizeSlug(slug, out var normalized, out _)) return false;
        await using var session = store.LightweightSession();
        var existing = await session.Query<McpServer>()
            .Where(m => m.OrgId == org.Value && m.Slug == normalized)
            .SingleOrDefaultAsync(ct);
        if (existing is null) return false;
        session.Delete(existing);
        if (existing.SecretBlobId is { } blobId)
            session.Delete<SecretBlob>(blobId);
        await session.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<string>> AllSecretsAsync(CancellationToken ct)
    {
        if (!key.Present) return [];
        await using var q = store.QuerySession();
        var servers = await q.Query<McpServer>()
            .Where(m => m.SecretBlobId != null)
            .ToListAsync(ct);
        if (servers.Count == 0) return [];
        var blobIds = servers.Select(s => s.SecretBlobId!.Value).Distinct().ToList();
        var blobs = (await q.LoadManyAsync<SecretBlob>(ct, blobIds)).ToDictionary(b => b.Id);
        var secrets = new List<string>();
        foreach (var s in servers)
        {
            if (s.SecretBlobId is { } blobId && blobs.TryGetValue(blobId, out var blob)
                && SecretBox.TryOpen(blob.ToSealed(), BindOf(s), key, out var plain))
                secrets.Add(plain);
        }
        return secrets;
    }
}

public sealed class McpServerRaceException(Exception inner)
    : Exception("An MCP server with this slug was saved at the same moment.", inner);
