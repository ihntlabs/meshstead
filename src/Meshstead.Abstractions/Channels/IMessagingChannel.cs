using Meshstead.Delivery;

namespace Meshstead.Channels;

/// <summary>
/// Two-way messaging channel contract implemented by in-process adapters (such as Telegram)
/// and shared with future out-of-process HTTP/WebSocket channel bridges.
/// </summary>
public interface IMessagingChannel : IDeliveryChannel
{
    string DisplayName { get; }

    Task<ChannelOutboundResult> SendAsync(string secret, ChannelOutboundMessage message, CancellationToken ct);
    Task UpdateAsync(string secret, ChannelMessageUpdate update, CancellationToken ct);
    Task AnswerInteractionAsync(string secret, string interactionId, string? text, CancellationToken ct);
    Task SendTypingAsync(string secret, string externalSpaceId, string? externalThreadId, CancellationToken ct);
    Task SendDraftAsync(string secret, string externalSpaceId, int draftId, string text, string? externalThreadId, CancellationToken ct);
    Task<string?> CreateTopicAsync(string secret, string externalSpaceId, string title, CancellationToken ct);
    Task SetCommandsAsync(string secret, IReadOnlyList<ChannelCommand> commands, CancellationToken ct);

    Task<Stream?> DownloadAttachmentAsync(string secret, ChannelInboundAttachment attachment, long maxBytes, CancellationToken ct) =>
        Task.FromResult<Stream?>(null);

    Task<ChannelOutboundResult> SendFileAsync(
        string secret,
        string externalSpaceId,
        ChannelOutboundFile file,
        string? replyToExternalMessageId,
        string? externalThreadId,
        CancellationToken ct) =>
        Task.FromResult(new ChannelOutboundResult(
            ChannelSendOutcome.PermanentFailure,
            null,
            null,
            "File sending is not supported by this channel."));
}
