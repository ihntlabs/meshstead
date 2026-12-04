namespace Meshstead.Channels.Discord;

/// <summary>Streams Discord Gateway v10 events for one bot connection.</summary>
public interface IDiscordGatewayClient
{
    Task RunSessionAsync(
        string token,
        string gatewayUrl,
        DiscordGatewaySessionState sessionState,
        Func<DiscordGatewayReady, Task> onReady,
        Func<DiscordMessage, string?, Task> onMessage,
        Func<DiscordInteraction, Task> onInteraction,
        CancellationToken ct);
}

/// <summary>Mutable resume state preserved across transient Discord Gateway reconnects.</summary>
public sealed class DiscordGatewaySessionState
{
    public string? SessionId { get; set; }
    public string? ResumeGatewayUrl { get; set; }
    public long? LastSequence { get; set; }
    public string? BotUserId { get; set; }

    public void Reset()
    {
        SessionId = null;
        ResumeGatewayUrl = null;
        LastSequence = null;
    }
}
