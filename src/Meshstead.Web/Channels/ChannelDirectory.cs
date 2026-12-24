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

    private readonly ConcurrentDictionary<string, IMessagingChannel> _bridges = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger<ChannelDirectory>.Instance;

    public IReadOnlyList<IMessagingChannel> All { get; } = channels.OrderBy(c => c.ChannelId, StringComparer.Ordinal).ToList();

    /// <summary>Static adapters plus any cached dynamic bridge adapters.</summary>
    public IReadOnlyList<IMessagingChannel> AllWithBridges() =>
        [.. All, .. _bridges.Values.OrderBy(c => c.ChannelId, StringComparer.Ordinal)];

    public void UpsertBridge(ChannelBridgeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (bridgeSender is null)
            return;

        if (!config.Enabled || string.IsNullOrEmpty(config.ProtectedSigningSecret))
        {
            _bridges.TryRemove(config.ChannelId, out _);
            return;
        }

        _bridges[config.ChannelId] = new HttpBridgeChannelAdapter(config, bridgeSender, _clock, _logger);
    }

    public void RemoveBridge(string channelId) =>
        _bridges.TryRemove(channelId, out _);

    public IMessagingChannel? Find(string channelId)
    {
        if (_byId.TryGetValue(channelId, out var ch))
            return ch;

        if (ChannelBridgeRules.TryParseChannelId(channelId, out var slug))
        {
            if (_bridges.TryGetValue(channelId, out var cached))
                return cached;

            if (store is not null && bridgeSender is not null)
                return HttpBridgeChannelAdapter.CreateLazy(channelId, slug, store, bridgeSender, _clock, _logger);
        }

        return null;
    }

    public bool Has(string channelId) =>
        _byId.ContainsKey(channelId) || _bridges.ContainsKey(channelId);
}
