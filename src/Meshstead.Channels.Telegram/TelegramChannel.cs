namespace Meshstead.Channels.Telegram;

/// <summary>Telegram <see cref="IMessagingChannel"/> implementation delegating transport calls to <see cref="ITelegramBotApi"/>.</summary>
public sealed class TelegramChannel(ITelegramBotApi api) : IMessagingChannel
{
    public const string Id = "telegram";

    public string ChannelId => Id;
    public string DisplayName => "Telegram";

    public async Task<ChannelOutboundResult> SendAsync(string secret, ChannelOutboundMessage message, CancellationToken ct)
    {
        var chunks = TelegramFormatter.FormatChunks(
            message.Title,
            message.Body,
            message.Url,
            message.OmitHeader,
            message.OmitUrl);
        if (chunks.Count == 0)
            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, "Message is empty.");

        ChannelOutboundResult lastResult = new(ChannelSendOutcome.PermanentFailure);
        for (var i = 0; i < chunks.Count; i++)
        {
            var isFirst = i == 0;
            var isLast = i == chunks.Count - 1;
            var result = await api.SendMessageAsync(
                secret,
                message.ExternalSpaceId,
                chunks[i],
                isLast ? message.Actions : null,
                isFirst ? message.ReplyToExternalMessageId : null,
                message.ExternalThreadId,
                ct);

            if (result.Outcome != ChannelSendOutcome.Sent)
                return result;

            lastResult = result;
        }

        return lastResult;
    }

    public Task UpdateAsync(string secret, ChannelMessageUpdate update, CancellationToken ct) =>
        api.EditMessageTextAsync(
            secret,
            update.ExternalSpaceId,
            update.ExternalMessageId,
            TelegramFormatter.FormatSimple("", update.Text),
            update.ClearActions,
            ct);

    public Task AnswerInteractionAsync(string secret, string interactionId, string? text, CancellationToken ct) =>
        api.AnswerCallbackQueryAsync(secret, interactionId, text, ct);

    public Task SendTypingAsync(string secret, string externalSpaceId, string? externalThreadId, CancellationToken ct) =>
        api.SendChatActionAsync(secret, externalSpaceId, "typing", externalThreadId, ct);

    public Task SendDraftAsync(string secret, string externalSpaceId, int draftId, string text, string? externalThreadId, CancellationToken ct) =>
        api.SendMessageDraftAsync(secret, externalSpaceId, draftId, text, externalThreadId, ct);

    public Task<string?> CreateTopicAsync(string secret, string externalSpaceId, string title, CancellationToken ct) =>
        api.CreateForumTopicAsync(secret, externalSpaceId, title, ct);

    public Task SetCommandsAsync(string secret, IReadOnlyList<ChannelCommand> commands, CancellationToken ct) =>
        api.SetMyCommandsAsync(secret, commands, ct);

    public Task<Stream?> DownloadAttachmentAsync(string secret, ChannelInboundAttachment attachment, long maxBytes, CancellationToken ct) =>
        api.DownloadFileAsync(secret, attachment.FileIdOrUrl, maxBytes, ct);

    public Task<ChannelOutboundResult> SendFileAsync(
        string secret,
        string externalSpaceId,
        ChannelOutboundFile file,
        string? replyToExternalMessageId,
        string? externalThreadId,
        CancellationToken ct) =>
        api.SendFileAsync(secret, externalSpaceId, file, replyToExternalMessageId, externalThreadId, ct);
}
