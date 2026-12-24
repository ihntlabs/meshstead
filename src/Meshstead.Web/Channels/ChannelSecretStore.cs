using Marten;
using Meshstead.Channels;
using Meshstead.Secrets;

namespace Meshstead.Web.Channels;

/// <summary>
/// Loads and unprotects configured channel secrets (org bots, optional per-agent bots, and
/// out-of-process <c>bridge-v1</c> signing secrets) and exposes them via <see cref="IKnownSecrets"/>
/// so credentials are scrubbed everywhere.
/// </summary>
public sealed class ChannelSecretStore(IDocumentStore store, ISecretProtector protector) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var batch = q.CreateBatchQuery();
        var configsTask = batch.Query<ChannelConfig>()
            .Where(c => c.ProtectedSecret != null || c.ProtectedAppSecret != null)
            .ToList();
        var bridgesTask = batch.Query<ChannelBridgeConfig>()
            .Where(b => b.ProtectedSigningSecret != null)
            .ToList();
        await batch.Execute(ct);

        var configs = await configsTask;
        var bridges = await bridgesTask;

        var secrets = new List<string>(configs.Count * 2 + bridges.Count);
        foreach (var cfg in configs)
        {
            if (cfg.ProtectedSecret is not null && protector.TryUnprotect(cfg.ProtectedSecret, out var secret) && !string.IsNullOrEmpty(secret))
                secrets.Add(secret);
            if (cfg.ProtectedAppSecret is not null && protector.TryUnprotect(cfg.ProtectedAppSecret, out var appSecret) && !string.IsNullOrEmpty(appSecret))
                secrets.Add(appSecret);
        }
        foreach (var bridge in bridges)
        {
            if (bridge.ProtectedSigningSecret is not null && protector.TryUnprotect(bridge.ProtectedSigningSecret, out var signingSecret) && !string.IsNullOrEmpty(signingSecret))
                secrets.Add(signingSecret);
        }
        return secrets;
    }

    public async Task<(ChannelBridgeConfig Config, string Secret)?> TryResolveBridgeAsync(Guid orgId, string slug, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var cfg = await q.Query<ChannelBridgeConfig>()
            .FirstOrDefaultAsync(b => b.OrgId == orgId && b.Slug == slug, ct);
        return UnprotectBridgeIfEnabled(cfg);
    }

    public async Task<IReadOnlyList<(ChannelBridgeConfig Config, string Secret)>> ListActiveBridgesBySlugAsync(string slug, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var configs = await q.Query<ChannelBridgeConfig>()
            .Where(b => b.Slug == slug && b.Enabled && b.ProtectedSigningSecret != null)
            .ToListAsync(ct);

        var result = new List<(ChannelBridgeConfig, string)>(configs.Count);
        foreach (var cfg in configs)
        {
            if (UnprotectBridgeIfEnabled(cfg) is { } hit)
                result.Add(hit);
        }
        return result;
    }

    public async Task<(ChannelConfig Config, string Secret)?> TryGetOrgActiveAsync(Guid orgId, string channelId, CancellationToken ct)
    {
        if (ChannelBridgeRules.TryParseChannelId(channelId, out var slug))
        {
            var bridge = await TryResolveBridgeAsync(orgId, slug, ct);
            return bridge is { } hit
                ? (ToSyntheticChannelConfig(hit.Config), ChannelBridgeSecretEnvelope.Pack(hit.Config.OrgId, hit.Secret))
                : null;
        }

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
        if (ChannelBridgeRules.IsBridgeChannelId(channelId))
            return null;

        await using var q = store.QuerySession();
        var cfg = await q.LoadAsync<ChannelConfig>(ChannelIds.AgentConfigId(orgId, channelId, agentId), ct);
        return UnprotectIfEnabled(cfg);
    }

    /// <summary>
    /// Chooses an activated per-agent bot for private-room messages with that agent when configured,
    /// otherwise falls back to the org-wide bot (or bridge signing secret for <c>bridge:&lt;slug&gt;</c>).
    /// </summary>
    public async Task<(ChannelConfig Config, string Secret, bool IsDedicatedAgentBot)?> TryResolveBotForDeliveryAsync(
        Guid orgId,
        string channelId,
        ChannelAccount account,
        string? agentId,
        bool isPrivateRoom,
        CancellationToken ct)
    {
        if (ChannelBridgeRules.TryParseChannelId(channelId, out var slug))
        {
            var bridge = await TryResolveBridgeAsync(orgId, slug, ct);
            return bridge is { } hit
                ? (ToSyntheticChannelConfig(hit.Config), ChannelBridgeSecretEnvelope.Pack(hit.Config.OrgId, hit.Secret), false)
                : null;
        }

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
        if (ChannelBridgeRules.TryParseChannelId(channelId, out var slug))
        {
            var bridges = await ListActiveBridgesBySlugAsync(slug, ct);
            return [.. bridges.Select(b => (ToSyntheticChannelConfig(b.Config), ChannelBridgeSecretEnvelope.Pack(b.Config.OrgId, b.Secret)))];
        }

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

    /// <summary>
    /// Projects a <see cref="ChannelBridgeConfig"/> into a synthetic <see cref="ChannelConfig"/>
    /// so link-code issuance and inbound processing reuse the exact same pipeline.
    /// </summary>
    internal static ChannelConfig ToSyntheticChannelConfig(ChannelBridgeConfig bridge) => new()
    {
        Id = bridge.Id,
        OrgId = bridge.OrgId,
        ChannelId = bridge.ChannelId,
        Enabled = bridge.Enabled,
        // Keep HasTopicsEnabled false so SendChannelDeliveryHandler skips CreateTopicAsync RPCs;
        // inbound externalThreadId routing in ChannelInboundProcessor still works whenever supplied.
        HasTopicsEnabled = false,
        ProtectedSecret = bridge.ProtectedSigningSecret,
        SecretLast4 = bridge.SigningSecretLast4,
        BotHandle = bridge.DisplayName,
        UpdatedAt = bridge.UpdatedAt,
        UpdatedBy = bridge.UpdatedBy,
    };

    private (ChannelConfig Config, string Secret)? UnprotectIfEnabled(ChannelConfig? cfg)
    {
        if (cfg is not { Enabled: true } || string.IsNullOrEmpty(cfg.ProtectedSecret))
            return null;

        return protector.TryUnprotect(cfg.ProtectedSecret, out var secret) && !string.IsNullOrEmpty(secret)
            ? (cfg, secret)
            : null;
    }

    private (ChannelBridgeConfig Config, string Secret)? UnprotectBridgeIfEnabled(ChannelBridgeConfig? cfg)
    {
        if (cfg is not { Enabled: true } || string.IsNullOrEmpty(cfg.ProtectedSigningSecret))
            return null;

        return protector.TryUnprotect(cfg.ProtectedSigningSecret, out var secret) && !string.IsNullOrEmpty(secret)
            ? (cfg, secret)
            : null;
    }
}
