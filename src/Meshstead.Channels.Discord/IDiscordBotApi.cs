namespace Meshstead.Channels.Discord;

/// <summary>Minimal Discord REST v10 transport abstraction.</summary>
public interface IDiscordBotApi
{
    Task<(bool Ok, DiscordBotInfo? Bot, string? Error)> GetMeAsync(string token, CancellationToken ct);
    Task<string> GetGatewayUrlAsync(string token, CancellationToken ct);
    Task<ChannelOutboundResult> SendMessageAsync(
        string token,
        string channelId,
        string content,
        IReadOnlyList<ChannelActionButton>? buttons,
        string? replyToMessageId,
        CancellationToken ct);
    Task EditMessageAsync(string token, string channelId, string messageId, string content, bool clearButtons, CancellationToken ct);
    Task RespondToInteractionAsync(string interactionId, string interactionToken, int callbackType, string? content, bool ephemeral, CancellationToken ct);
    Task DeleteOriginalInteractionResponseAsync(string applicationId, string interactionToken, CancellationToken ct);
    Task SendTypingAsync(string token, string channelId, CancellationToken ct);
    Task RegisterGlobalCommandsAsync(string token, string applicationId, IReadOnlyList<ChannelCommand> commands, CancellationToken ct);
    Task<Stream?> DownloadAttachmentAsync(string url, long maxBytes, CancellationToken ct) =>
        Task.FromResult<Stream?>(null);

    Task<ChannelOutboundResult> SendFileAsync(
        string token,
        string channelId,
        ChannelOutboundFile file,
        string? replyToMessageId,
        CancellationToken ct) =>
        Task.FromResult(new ChannelOutboundResult(
            ChannelSendOutcome.PermanentFailure,
            null,
            null,
            "File sending is not supported."));
}
