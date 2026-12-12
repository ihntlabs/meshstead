namespace Meshstead.Channels.Telegram;

/// <summary>Minimal Bot API transport abstraction for Telegram.</summary>
public interface ITelegramBotApi
{
    Task<(bool Ok, TelegramBotInfo? Bot, string? Error)> GetMeAsync(string token, CancellationToken ct);
    Task DeleteWebhookAsync(string token, CancellationToken ct);
    Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(string token, long offset, int timeoutSeconds, CancellationToken ct);
    Task<ChannelOutboundResult> SendMessageAsync(
        string token,
        string chatId,
        string htmlText,
        IReadOnlyList<ChannelActionButton>? buttons,
        string? replyToMessageId,
        string? messageThreadId,
        CancellationToken ct);
    Task EditMessageTextAsync(string token, string chatId, string messageId, string htmlText, bool clearButtons, CancellationToken ct);
    Task AnswerCallbackQueryAsync(string token, string callbackQueryId, string? text, CancellationToken ct);
    Task SendChatActionAsync(string token, string chatId, string action, string? messageThreadId, CancellationToken ct);
    Task SendMessageDraftAsync(string token, string chatId, int draftId, string text, string? messageThreadId, CancellationToken ct);
    Task<string?> CreateForumTopicAsync(string token, string chatId, string name, CancellationToken ct);
    Task SetMyCommandsAsync(string token, IReadOnlyList<ChannelCommand> commands, CancellationToken ct);
    Task<Stream?> DownloadFileAsync(string token, string fileId, long maxBytes, CancellationToken ct) =>
        Task.FromResult<Stream?>(null);

    Task<ChannelOutboundResult> SendFileAsync(
        string token,
        string chatId,
        ChannelOutboundFile file,
        string? replyToMessageId,
        string? messageThreadId,
        CancellationToken ct) =>
        Task.FromResult(new ChannelOutboundResult(
            ChannelSendOutcome.PermanentFailure,
            null,
            null,
            "File sending is not supported."));
}
