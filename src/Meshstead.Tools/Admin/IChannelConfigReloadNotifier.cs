namespace Meshstead.Tools.Admin;

/// <summary>
/// Notifies live channel runners (Telegram polling, Discord gateway, Slack socket mode) after an admin tool
/// updates channel configuration, without coupling <c>Meshstead.Tools</c> to <c>Meshstead.Web</c>.
/// </summary>
public interface IChannelConfigReloadNotifier
{
    void NotifyChannelConfigChanged(string channelId);
}

public sealed class NoChannelConfigReloadNotifier : IChannelConfigReloadNotifier
{
    public void NotifyChannelConfigChanged(string channelId) { }
}
