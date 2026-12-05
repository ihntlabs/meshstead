using Marten;
using Meshstead.Channels;
using Meshstead.Secrets;

namespace Meshstead.Web.Channels;

/// <summary>
/// Loads and unprotects configured channel secrets (both org bots and optional per-agent bots)
/// and exposes them via <see cref="IKnownSecrets"/> so bot tokens are scrubbed everywhere.
/// </summary>
public sealed class ChannelSecretStore(IDocumentStore store, ISecretProtector protector) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var configs = await q.Query<ChannelConfig>()
            .Where(c => c.ProtectedSecret != null || c.ProtectedAppSecret != null)
            .ToListAsync(ct);

        var secrets = new List<string>(configs.Count * 2);
        foreach (var cfg in configs)
        {
            if (cfg.ProtectedSecret is not null && protector.TryUnprotect(cfg.ProtectedSecret, out var secret) && !string.IsNullOrEmpty(secret))
                secrets.Add(secret);
            if (cfg.ProtectedAppSecret is not null && protector.TryUnprotect(cfg.ProtectedAppSecret, out var appSecret) && !string.IsNullOrEmpty(appSecret))
                secrets.Add(appSecret);
        }
        return secrets;
    }

    public async Task<(ChannelConfig Config, string Secret)?> TryGetOrgActiveAsync(Guid orgId, string channelId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var cfg = await q.LoadAsync<ChannelConfig>(ChannelIds.ConfigId(orgId, channelId), ct);
        return UnprotectIfEnabled(cfg);
    }

    public async Task<(ChannelConfig Config, string Secret)?> TryGetAgentActiveAsync(
        Guid orgId,
        string channelId,
        string agentId,
        CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var cfg = await q.LoadAsync<ChannelConfig>(ChannelIds.AgentConfigId(orgId, channelId, agentId), ct);
        return UnprotectIfEnabled(cfg);
    }

    /// <summary>
    /// Chooses an activated per-agent bot for private-room messages with that agent when configured,
    /// otherwise falls back to the org-wide bot.
    /// </summary>
    public async Task<(ChannelConfig Config, string Secret, bool IsDedicatedAgentBot)?> TryResolveBotForDeliveryAsync(
        Guid orgId,
        string channelId,
        ChannelAccount account,
        string? agentId,
        bool isPrivateRoom,
        CancellationToken ct)
    {
        if (isPrivateRoom
            && !string.IsNullOrEmpty(agentId)
            && account.ActivatedAgentBots.Contains(agentId, StringComparer.Ordinal))
        {
            var dedicated = await TryGetAgentActiveAsync(orgId, channelId, agentId, ct);
            if (dedicated is { } hit)
                return (hit.Config, hit.Secret, true);
        }

        var orgBot = await TryGetOrgActiveAsync(orgId, channelId, ct);
        if (orgBot is { } org)
            return (org.Config, org.Secret, false);

        return null;
    }

    public async Task<IReadOnlyList<(ChannelConfig Config, string Secret)>> ListActiveAsync(string channelId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var configs = await q.Query<ChannelConfig>()
            .Where(c => c.ChannelId == channelId && c.Enabled && c.ProtectedSecret != null)
            .OrderBy(c => c.AgentId)
            .ToListAsync(ct);

        var result = new List<(ChannelConfig, string)>(configs.Count);
        foreach (var cfg in configs)
        {
            if (UnprotectIfEnabled(cfg) is { } hit)
                result.Add(hit);
        }
        return result;
    }

    public async Task<IReadOnlyList<(ChannelConfig Config, string BotToken, string AppToken)>> ListActiveWithAppSecretAsync(
        string channelId,
        CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var configs = await q.Query<ChannelConfig>()
            .Where(c => c.ChannelId == channelId && c.Enabled && c.ProtectedSecret != null && c.ProtectedAppSecret != null)
            .OrderBy(c => c.AgentId)
            .ToListAsync(ct);

        var result = new List<(ChannelConfig, string, string)>(configs.Count);
        foreach (var cfg in configs)
        {
            if (UnprotectIfEnabled(cfg) is { } hit
                && cfg.ProtectedAppSecret is not null
                && protector.TryUnprotect(cfg.ProtectedAppSecret, out var appSecret)
                && !string.IsNullOrEmpty(appSecret))
            {
                result.Add((hit.Config, hit.Secret, appSecret));
            }
        }
        return result;
    }

    private (ChannelConfig Config, string Secret)? UnprotectIfEnabled(ChannelConfig? cfg)
    {
        if (cfg is not { Enabled: true } || string.IsNullOrEmpty(cfg.ProtectedSecret))
            return null;

        return protector.TryUnprotect(cfg.ProtectedSecret, out var secret) && !string.IsNullOrEmpty(secret)
            ? (cfg, secret)
            : null;
    }
}
