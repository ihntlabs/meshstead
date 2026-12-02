namespace Meshstead.Channels.Telegram;

/// <summary>Telegram <see cref="IMessagingChannel"/> implementation delegating transport calls to <see cref="ITelegramBotApi"/>.</summary>
public sealed class TelegramChannel(ITelegramBotApi api) : IMessagingChannel
{
    public const string Id = "telegram";

    public string ChannelId => Id;
    public string DisplayName => "Telegram";

    public async Task<ChannelOutboundResult> SendAsync(string secret, ChannelOutboundMessage message, CancellationToken ct)
    {
        var chunks = TelegramFormatter.FormatChunks(message.Title, message.Body, message.Url);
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

    public Task SendTypingAsync(string secret, string externalSpaceId, CancellationToken ct) =>
        api.SendChatActionAsync(secret, externalSpaceId, "typing", ct);
}
