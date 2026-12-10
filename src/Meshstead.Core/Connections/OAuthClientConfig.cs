using Marten;
using Meshstead.Secrets;
using Microsoft.Extensions.Options;

namespace Meshstead.Connections;

public sealed class OAuthAppEntry
{
    public bool Enabled { get; set; }
    public string ClientId { get; set; } = "";
    public string? EncryptedClientSecret { get; set; }
    public string? ClientSecretLast4 { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Per-org admin configuration for OAuth apps keyed by <see cref="OrgId"/> and provider ID.
/// Client secrets are sealed via <see cref="ISecretProtector"/>.
/// </summary>
public sealed class OAuthClientsConfig
{
    public Guid OrgId { get; set; }
    public Dictionary<string, OAuthAppEntry> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset UpdatedAt { get; set; }

    public OAuthAppEntry? EntryOf(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;
        return Apps.TryGetValue(providerId.Trim().ToLowerInvariant(), out var entry) ? entry : null;
    }

    public void SetEntry(string providerId, OAuthAppEntry? entry)
    {
        var key = providerId.Trim().ToLowerInvariant();
        if (entry is null)
            Apps.Remove(key);
        else
            Apps[key] = entry;
    }
}

public sealed class OAuthAppFallbackEntry
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
}

/// <summary>
/// Optional host/env fallback configuration (<c>Meshstead:OAuth:&lt;provider&gt;</c>) used only when
/// the org has not explicitly saved its own entry for that provider.
/// </summary>
public sealed class OAuthClientFallbackOptions
{
    public const string Section = "Meshstead:OAuth";
    public Dictionary<string, OAuthAppFallbackEntry> Providers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public OAuthAppFallbackEntry? EntryOf(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;
        return Providers.TryGetValue(providerId.Trim().ToLowerInvariant(), out var entry) ? entry : null;
    }
}

public sealed record ResolvedOAuthClient(string ClientId, string ClientSecret, string Source);

public interface IOAuthClientResolver
{
    Task<ResolvedOAuthClient?> ResolveAsync(Guid orgId, string providerId, CancellationToken ct);
}

public sealed class OAuthClientResolver(
    IDocumentStore store,
    ISecretProtector protector,
    IOptions<OAuthClientFallbackOptions> fallback) : IOAuthClientResolver
{
    public async Task<ResolvedOAuthClient?> ResolveAsync(Guid orgId, string providerId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;

        await using var query = store.QuerySession();
        var config = await query.LoadAsync<OAuthClientsConfig>(orgId, ct);
        var entry = config?.EntryOf(providerId);
        if (entry is not null)
        {
            if (!entry.Enabled || string.IsNullOrWhiteSpace(entry.ClientId) || string.IsNullOrEmpty(entry.EncryptedClientSecret))
                return null;
            if (!protector.TryUnprotect(entry.EncryptedClientSecret, out var secret) || string.IsNullOrWhiteSpace(secret))
                return null;
            return new ResolvedOAuthClient(entry.ClientId.Trim(), secret, "org");
        }

        var env = fallback.Value.EntryOf(providerId);
        if (env is not null && !string.IsNullOrWhiteSpace(env.ClientId) && !string.IsNullOrWhiteSpace(env.ClientSecret))
            return new ResolvedOAuthClient(env.ClientId.Trim(), env.ClientSecret.Trim(), "env");

        return null;
    }
}
