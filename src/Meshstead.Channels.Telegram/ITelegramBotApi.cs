namespace Meshstead.Channels.Telegram;

/// <summary>Minimal Bot API transport abstraction for Telegram.</summary>
public interface ITelegramBotApi
{
    Task<(bool Ok, TelegramBotInfo? Bot, string? Error)> GetMeAsync(string token, CancellationToken ct);
    Task DeleteWebhookAsync(string token, CancellationToken ct);
    Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(string token, long offset, int timeoutSeconds, CancellationToken ct);
    Task<ChannelOutboundResult> SendMessageAsync(string token, string chatId, string htmlText, IReadOnlyList<ChannelActionButton>? buttons, string? replyToMessageId, CancellationToken ct);
    Task EditMessageTextAsync(string token, string chatId, string messageId, string htmlText, bool clearButtons, CancellationToken ct);
    Task AnswerCallbackQueryAsync(string token, string callbackQueryId, string? text, CancellationToken ct);
    Task SendChatActionAsync(string token, string chatId, string action, CancellationToken ct);
}
