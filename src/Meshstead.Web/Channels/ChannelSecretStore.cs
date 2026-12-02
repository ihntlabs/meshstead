using Marten;
using Meshstead.Channels;
using Meshstead.Secrets;

namespace Meshstead.Web.Channels;

/// <summary>
/// Loads and unprotects configured channel secrets and exposes them via <see cref="IKnownSecrets"/>
/// so bot tokens are scrubbed from prompts, tool outputs, and <c>web_fetch</c>.
/// </summary>
public sealed class ChannelSecretStore(IDocumentStore store, ISecretProtector protector) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var configs = await q.Query<ChannelConfig>()
            .Where(c => c.ProtectedSecret != null)
            .ToListAsync(ct);

        var secrets = new List<string>(configs.Count);
        foreach (var cfg in configs)
        {
            if (cfg.ProtectedSecret is not null && protector.TryUnprotect(cfg.ProtectedSecret, out var secret) && !string.IsNullOrEmpty(secret))
                secrets.Add(secret);
        }
        return secrets;
    }

    public async Task<(ChannelConfig Config, string Secret)?> TryGetActiveAsync(Guid orgId, string channelId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var cfg = await q.LoadAsync<ChannelConfig>(ChannelIds.ConfigId(orgId, channelId), ct);
        if (cfg is not { Enabled: true } || string.IsNullOrEmpty(cfg.ProtectedSecret))
            return null;

        return protector.TryUnprotect(cfg.ProtectedSecret, out var secret) && !string.IsNullOrEmpty(secret)
            ? (cfg, secret)
            : null;
    }

    public async Task<IReadOnlyList<(ChannelConfig Config, string Secret)>> ListActiveAsync(string channelId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var configs = await q.Query<ChannelConfig>()
            .Where(c => c.ChannelId == channelId && c.Enabled && c.ProtectedSecret != null)
            .ToListAsync(ct);

        var result = new List<(ChannelConfig, string)>(configs.Count);
        foreach (var cfg in configs)
        {
            if (cfg.ProtectedSecret is not null && protector.TryUnprotect(cfg.ProtectedSecret, out var secret) && !string.IsNullOrEmpty(secret))
                result.Add((cfg, secret));
        }
        return result;
    }
}
