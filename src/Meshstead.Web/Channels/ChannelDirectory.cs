using Meshstead.Channels;

namespace Meshstead.Web.Channels;

/// <summary>Lookup table over registered <see cref="IMessagingChannel"/> adapters.</summary>
public sealed class ChannelDirectory(IEnumerable<IMessagingChannel> channels)
{
    private readonly Dictionary<string, IMessagingChannel> _byId =
        channels.ToDictionary(c => c.ChannelId, StringComparer.Ordinal);

    public IReadOnlyList<IMessagingChannel> All { get; } = channels.OrderBy(c => c.ChannelId, StringComparer.Ordinal).ToList();

    public IMessagingChannel? Find(string channelId) =>
        _byId.TryGetValue(channelId, out var ch) ? ch : null;

    public bool Has(string channelId) => _byId.ContainsKey(channelId);
}
