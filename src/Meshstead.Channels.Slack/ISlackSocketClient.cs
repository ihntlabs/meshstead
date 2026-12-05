namespace Meshstead.Channels.Slack;

/// <summary>Runs one Slack Socket Mode WebSocket session until disconnected or cancelled.</summary>
public interface ISlackSocketClient
{
    Task RunSessionAsync(
        string socketUrl,
        Func<Task> onHello,
        Func<SlackMessageEvent, Task> onMessage,
        Func<SlackInteractionPayload, Task> onInteraction,
        Func<SlackSlashCommandPayload, Task> onSlashCommand,
        CancellationToken ct);
}
