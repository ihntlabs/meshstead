using System.Collections.Concurrent;
using Marten;
using Meshstead.Channels;
using Meshstead.Web.Channels.Bridges;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Web.Channels;

/// <summary>
/// Lookup table over registered static <see cref="IMessagingChannel"/> adapters (Telegram, Discord, Slack)
/// and dynamically configured out-of-process <c>bridge-v1</c> channel bridges (<c>bridge:&lt;slug&gt;</c>).
/// </summary>
public sealed class ChannelDirectory(
    IEnumerable<IMessagingChannel> channels,
    IDocumentStore? store = null,
    IBridgeHttpSender? bridgeSender = null,
    TimeProvider? clock = null,
    ILogger<ChannelDirectory>? logger = null)
{
    private readonly Dictionary<string, IMessagingChannel> _byId =
        channels.ToDictionary(c => c.ChannelId, StringComparer.Ordinal);

    private readonly ConcurrentDictionary<(Guid OrgId, string Slug), ChannelBridgeConfig> _bridges = new();
    private readonly ConcurrentDictionary<string, IMessagingChannel> _slugAdapters = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger<ChannelDirectory>.Instance;

    public IReadOnlyList<IMessagingChannel> All { get; } = channels.OrderBy(c => c.ChannelId, StringComparer.Ordinal).ToList();

    /// <summary>Static adapters plus any cached dynamic bridge adapters.</summary>
    public IReadOnlyList<IMessagingChannel> AllWithBridges() =>
        [.. All, .. _bridges.Values
            .OrderBy(c => c.ChannelId, StringComparer.Ordinal)
            .Select(c => new HttpBridgeChannelAdapter(c, bridgeSender!, _clock, _logger))];

    public void UpsertBridge(ChannelBridgeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (bridgeSender is null)
            return;

        if (!config.Enabled || string.IsNullOrEmpty(config.ProtectedSigningSecret))
        {
            _bridges.TryRemove((config.OrgId, config.Slug), out _);
            return;
        }

        _bridges[(config.OrgId, config.Slug)] = config;
    }

    public void RemoveBridge(Guid orgId, string slug) =>
        _bridges.TryRemove((orgId, ChannelBridgeRules.NormalizeSlug(slug)), out _);

    public IMessagingChannel? Find(string channelId)
    {
        if (_byId.TryGetValue(channelId, out var ch))
            return ch;

        if (ChannelBridgeRules.TryParseChannelId(channelId, out var slug) && bridgeSender is not null)
        {
            return _slugAdapters.GetOrAdd(slug, s => HttpBridgeChannelAdapter.CreateOrgScoped(
                channelId,
                s,
                (orgId, ct) => ResolveBridgeConfigAsync(orgId, s, ct),
                bridgeSender,
                _clock,
                _logger));
        }

        return null;
    }

    public bool Has(string channelId) =>
        _byId.ContainsKey(channelId)
        || (ChannelBridgeRules.TryParseChannelId(channelId, out var slug)
            && _bridges.Keys.Any(k => string.Equals(k.Slug, slug, StringComparison.Ordinal)));

    private async Task<ChannelBridgeConfig?> ResolveBridgeConfigAsync(Guid orgId, string slug, CancellationToken ct)
    {
        if (_bridges.TryGetValue((orgId, slug), out var cached) && cached.Enabled)
            return cached;

        if (store is null)
            return null;

        await using var q = store.QuerySession();
        var loaded = await q.Query<ChannelBridgeConfig>()
            .FirstOrDefaultAsync(b => b.OrgId == orgId && b.Slug == slug && b.Enabled, ct);
        if (loaded is not null)
            _bridges[(orgId, slug)] = loaded;
        return loaded;
    }
}
