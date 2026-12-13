using Meshstead.Channels.Discord;
using Meshstead.Channels.Slack;
using Meshstead.Channels.Telegram;
using Meshstead.Tools.Admin;

namespace Meshstead.Web.Channels;

/// <summary>Bridges <see cref="IChannelConfigReloadNotifier"/> from <c>Meshstead.Tools</c> to Wave 3C live channel signals.</summary>
public sealed class ChannelConfigReloadNotifier(
    TelegramPollingSignal telegram,
    DiscordGatewaySignal discord,
    SlackSocketSignal slack) : IChannelConfigReloadNotifier
{
    public void NotifyChannelConfigChanged(string channelId)
    {
        if (string.Equals(channelId, TelegramChannel.Id, StringComparison.OrdinalIgnoreCase))
            telegram.NotifyChanged();
        else if (string.Equals(channelId, DiscordChannel.Id, StringComparison.OrdinalIgnoreCase))
            discord.NotifyChanged();
        else if (string.Equals(channelId, SlackChannel.Id, StringComparison.OrdinalIgnoreCase))
            slack.NotifyChanged();
    }
}
