using System.Text.Json;
using Marten;
using Meshstead.Connections;
using Meshstead.Mcp;

namespace Meshstead.Tools.Mcp;

/// <summary>Persists org-scoped <see cref="McpServer"/> configs and sealed auth/env secrets via <see cref="SecretBox"/>.</summary>
public sealed class McpServerStore(IDocumentStore store, SecretKey key)
{
    public const string UniqueIndex = "mcp_server_org_slug";

    public static SecretBinding BindOf(McpServer s) => s.Transport switch
    {
        McpTransportKind.Stdio => new(s.OrgId, Guid.Empty, s.Id, "mcp-server", s.Slug,
            ["stdio", s.Command ?? "", string.Join('\0', s.Args ?? [])]),
        _ when s.AuthKind == McpAuthKind.OAuth => new(s.OrgId, Guid.Empty, s.Id, "mcp-oauth-client", s.Slug,
            [s.Url, s.OAuth?.AuthorizationServerIssuer ?? "", s.OAuth?.TokenEndpoint ?? "", s.OAuth?.ClientId ?? ""]),
        _ => new(s.OrgId, Guid.Empty, s.Id, "mcp-server", s.Slug, [s.Url, s.AuthHeaderName ?? ""]),
    };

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
        if (server.Transport != McpTransportKind.Http
            || server.AuthKind is not (McpAuthKind.Bearer or McpAuthKind.Header)
            || server.SecretBlobId is not { } blobId
            || !key.Present)
            return null;
        await using var q = store.QuerySession();
        var blob = await q.LoadAsync<SecretBlob>(blobId, ct);
        return blob is not null && SecretBox.TryOpen(blob.ToSealed(), BindOf(server), key, out var secret)
            ? secret
            : null;
    }

    public async Task<string?> OpenOAuthClientSecretAsync(McpServer server, CancellationToken ct)
    {
        if (server.Transport != McpTransportKind.Http
            || server.AuthKind != McpAuthKind.OAuth
            || server.OAuth?.HasClientSecret != true
            || server.SecretBlobId is not { } blobId
            || !key.Present)
            return null;
        await using var q = store.QuerySession();
        var blob = await q.LoadAsync<SecretBlob>(blobId, ct);
        return blob is not null && SecretBox.TryOpen(blob.ToSealed(), BindOf(server), key, out var secret)
            ? secret
            : null;
    }

    public async Task<IReadOnlyDictionary<string, string>> OpenEnvAsync(McpServer server, CancellationToken ct)
    {
        if (server.Transport != McpTransportKind.Stdio || server.SecretBlobId is not { } blobId)
            return new Dictionary<string, string>(StringComparer.Ordinal);
        if (!key.Present)
            throw new InvalidOperationException("There is no secrets key, so sealed MCP environment variables cannot be opened.");
        await using var q = store.QuerySession();
        var blob = await q.LoadAsync<SecretBlob>(blobId, ct);
        if (blob is null || !SecretBox.TryOpen(blob.ToSealed(), BindOf(server), key, out var json))
            throw new InvalidOperationException($"The saved environment secrets for MCP server \"{server.Name}\" could not be read.");
        return DeserializeEnv(json);
    }

    private static IReadOnlyDictionary<string, string> DeserializeEnv(string json)
    {
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return dict is not null
                ? new Dictionary<string, string>(dict, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    public sealed record PreparedUpsert(
        McpServer Server,
        SecretBlob? NewBlob,
        Guid? DeleteOldBlobId,
        McpServer? Existing,
        bool InvalidateUserTokens = false)
    {
        public void Execute(IDocumentSession session)
        {
            if (DeleteOldBlobId is { } oldBlobId)
                session.Delete<SecretBlob>(oldBlobId);
            if (NewBlob is not null)
                session.Insert(NewBlob);
            if (Existing is not null)
                session.Store(Server);
            else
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
        CancellationToken ct,
        McpTrustLevel? trust = null)
    {
        await using var q = store.QuerySession();
        var existing = await LoadExistingForUpsertAsync(q, org, slug, ct);

        string? plainSecret = null;
        if (authKind != McpAuthKind.None)
        {
            if (!key.Present)
                throw new InvalidOperationException("There is no secrets key, so MCP auth secrets cannot be sealed.");
            if (!string.IsNullOrEmpty(newSecret))
            {
                plainSecret = newSecret;
            }
            else if (existing is { Transport: McpTransportKind.Http, SecretBlobId: { } prevBlobId })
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
            Transport = McpTransportKind.Http,
            Url = url,
            Enabled = enabled,
            AuthKind = authKind,
            AuthHeaderName = authKind == McpAuthKind.Header ? authHeaderName : null,
            SecretBlobId = plainSecret is not null ? Guid.NewGuid() : null,
            Tools = [.. tools],
            Trust = trust ?? existing?.Trust ?? McpTrustLevel.Untrusted,
            DisabledTools = existing?.DisabledTools is { Count: > 0 } dt ? [.. dt] : [],
            ToolEffectOverrides = existing?.ToolEffectOverrides is { Count: > 0 } teo
                ? new Dictionary<string, ToolEffect>(teo, StringComparer.Ordinal)
                : [],
            LastSyncedAt = now,
            LastSyncError = null,
            UpdatedAt = now,
            Version = existing?.Version ?? Guid.Empty,
        };

        var newBlob = SealIfNeeded(next, plainSecret, now);
        var invalidateUserTokens = existing is { AuthKind: McpAuthKind.OAuth };
        return new PreparedUpsert(next, newBlob, existing?.SecretBlobId, existing, invalidateUserTokens);
    }

    public async Task<PreparedUpsert> PrepareOAuthUpsertAsync(
        OrgId org,
        string slug,
        string name,
        string url,
        McpOAuthConfig oauth,
        string? newClientSecret,
        bool enabled,
        IReadOnlyList<McpToolSpec> tools,
        DateTimeOffset now,
        CancellationToken ct,
        McpTrustLevel? trust = null)
    {
        await using var q = store.QuerySession();
        var existing = await LoadExistingForUpsertAsync(q, org, slug, ct);

        var urlChanged = existing is not null && !string.Equals(existing.Url, url, StringComparison.Ordinal);
        var issuerChanged = existing?.OAuth is not null
            && !string.Equals(existing.OAuth.AuthorizationServerIssuer, oauth.AuthorizationServerIssuer, StringComparison.Ordinal);
        var tokenEndpointChanged = existing?.OAuth is not null
            && !string.Equals(existing.OAuth.TokenEndpoint, oauth.TokenEndpoint, StringComparison.Ordinal);
        var clientIdChanged = existing?.OAuth is not null
            && !string.Equals(existing.OAuth.ClientId, oauth.ClientId, StringComparison.Ordinal);

        var identityChanged = urlChanged || issuerChanged || tokenEndpointChanged || clientIdChanged;

        string? plainSecret = null;
        if (!string.IsNullOrEmpty(newClientSecret))
        {
            if (!key.Present)
                throw new InvalidOperationException("There is no secrets key, so OAuth client secrets cannot be sealed.");
            plainSecret = newClientSecret;
        }
        else if (!identityChanged && existing is { Transport: McpTransportKind.Http, AuthKind: McpAuthKind.OAuth, SecretBlobId: { } prevBlobId })
        {
            if (!key.Present)
                throw new InvalidOperationException("There is no secrets key, so existing OAuth client secrets cannot be read.");
            var oldBlob = await q.LoadAsync<SecretBlob>(prevBlobId, ct);
            if (oldBlob is not null && SecretBox.TryOpen(oldBlob.ToSealed(), BindOf(existing), key, out var kept))
                plainSecret = kept;
        }

        oauth.HasClientSecret = plainSecret is not null;

        var next = new McpServer
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            OrgId = org.Value,
            Slug = slug,
            Name = name,
            Transport = McpTransportKind.Http,
            Url = url,
            Enabled = enabled,
            AuthKind = McpAuthKind.OAuth,
            AuthHeaderName = null,
            OAuth = oauth,
            SecretBlobId = plainSecret is not null ? Guid.NewGuid() : null,
            Tools = [.. tools],
            Trust = trust ?? existing?.Trust ?? McpTrustLevel.Untrusted,
            DisabledTools = existing?.DisabledTools is { Count: > 0 } dt ? [.. dt] : [],
            ToolEffectOverrides = existing?.ToolEffectOverrides is { Count: > 0 } teo
                ? new Dictionary<string, ToolEffect>(teo, StringComparer.Ordinal)
                : [],
            LastSyncedAt = existing?.LastSyncedAt,
            LastSyncError = null,
            UpdatedAt = now,
            Version = existing?.Version ?? Guid.Empty,
        };

        var newBlob = SealIfNeeded(next, plainSecret, now);
        var invalidateUserTokens = existing is { AuthKind: McpAuthKind.OAuth } && identityChanged;
        return new PreparedUpsert(next, newBlob, existing?.SecretBlobId, existing, invalidateUserTokens);
    }

    public async Task<PreparedUpsert> PrepareStdioUpsertAsync(
        OrgId org,
        string slug,
        string name,
        string command,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string?>? envUpdates,
        bool enabled,
        IReadOnlyList<McpToolSpec> tools,
        DateTimeOffset now,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? plainEnv = null,
        McpTrustLevel? trust = null)
    {
        await using var q = store.QuerySession();
        var existing = await LoadExistingForUpsertAsync(q, org, slug, ct);
        var resolvedEnv = await ResolveStdioEnvAsync(q, existing, envUpdates, ct);

        var envJson = resolvedEnv.Count > 0 ? JsonSerializer.Serialize(resolvedEnv) : null;
        if (envJson is not null && !key.Present)
            throw new InvalidOperationException("There is no secrets key, so MCP environment variables cannot be sealed.");

        var cleanPlain = new Dictionary<string, string>(StringComparer.Ordinal);
        if (plainEnv is not null)
        {
            foreach (var (k, v) in plainEnv.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                cleanPlain[k] = v;
        }

        var next = new McpServer
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            OrgId = org.Value,
            Slug = slug,
            Name = name,
            Transport = McpTransportKind.Stdio,
            Url = "",
            Enabled = enabled,
            AuthKind = McpAuthKind.None,
            Command = command,
            Args = [.. args],
            EnvKeys = [.. resolvedEnv.Keys.OrderBy(k => k, StringComparer.Ordinal)],
            PlainEnv = cleanPlain,
            SecretBlobId = envJson is not null ? Guid.NewGuid() : null,
            Tools = [.. tools],
            Trust = trust ?? existing?.Trust ?? McpTrustLevel.Untrusted,
            DisabledTools = existing?.DisabledTools is { Count: > 0 } dt ? [.. dt] : [],
            ToolEffectOverrides = existing?.ToolEffectOverrides is { Count: > 0 } teo
                ? new Dictionary<string, ToolEffect>(teo, StringComparer.Ordinal)
                : [],
            LastSyncedAt = now,
            LastSyncError = null,
            UpdatedAt = now,
            Version = existing?.Version ?? Guid.Empty,
        };

        var newBlob = SealIfNeeded(next, envJson, now);
        var invalidateUserTokens = existing is { AuthKind: McpAuthKind.OAuth };
        return new PreparedUpsert(next, newBlob, existing?.SecretBlobId, existing, invalidateUserTokens);
    }

    public async Task<IReadOnlyDictionary<string, string>> ResolveStdioEnvForCheckAsync(
        McpServer? existing,
        IReadOnlyDictionary<string, string?>? envUpdates,
        CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await ResolveStdioEnvAsync(q, existing, envUpdates, ct);
    }

    private async Task<McpServer?> LoadExistingForUpsertAsync(IQuerySession q, OrgId org, string slug, CancellationToken ct)
    {
        var existing = await q.Query<McpServer>()
            .Where(m => m.OrgId == org.Value && m.Slug == slug)
            .SingleOrDefaultAsync(ct);

        if (existing is null)
        {
            var count = await q.Query<McpServer>().CountAsync(m => m.OrgId == org.Value, ct);
            if (count >= McpRules.MaxServersPerOrg)
                throw new InvalidOperationException($"At most {McpRules.MaxServersPerOrg} MCP servers are allowed per org.");
        }

        return existing;
    }

    private async Task<Dictionary<string, string>> ResolveStdioEnvAsync(
        IQuerySession q,
        McpServer? existing,
        IReadOnlyDictionary<string, string?>? envUpdates,
        CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (envUpdates is null || envUpdates.Count == 0)
            return result;

        IReadOnlyDictionary<string, string>? prior = null;
        if (existing is { Transport: McpTransportKind.Stdio, SecretBlobId: { } prevBlobId } && key.Present)
        {
            var oldBlob = await q.LoadAsync<SecretBlob>(prevBlobId, ct);
            if (oldBlob is not null && SecretBox.TryOpen(oldBlob.ToSealed(), BindOf(existing), key, out var keptJson))
                prior = DeserializeEnv(keptJson);
        }

        foreach (var (envKey, envVal) in envUpdates)
        {
            if (!string.IsNullOrEmpty(envVal))
            {
                result[envKey] = envVal;
            }
            else if (prior is not null && prior.TryGetValue(envKey, out var kept) && !string.IsNullOrEmpty(kept))
            {
                result[envKey] = kept;
            }
            else
            {
                throw new ArgumentException($"Enter a value for environment variable \"{envKey}\".");
            }
        }
        return result;
    }

    private SecretBlob? SealIfNeeded(McpServer next, string? plainText, DateTimeOffset now)
    {
        if (plainText is null) return null;
        var sealedSecret = SecretBox.Seal(plainText, BindOf(next), key);
        return new SecretBlob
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
            {
                if (s.Transport == McpTransportKind.Stdio)
                {
                    foreach (var value in DeserializeEnv(plain).Values)
                    {
                        if (!string.IsNullOrEmpty(value))
                            secrets.Add(value);
                    }
                }
                else
                {
                    secrets.Add(plain);
                }
            }
        }
        return secrets;
    }
}

public sealed class McpServerRaceException(Exception inner)
    : Exception("An MCP server with this slug was saved at the same moment.", inner);
