using System.Text.Json.Serialization;

namespace Meshstead.Channels.Telegram;

public sealed record TelegramBotInfo(string BotId, string Username, string DisplayName, bool HasTopicsEnabled = false);

public sealed record TelegramUser(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("is_bot")] bool IsBot = false,
    [property: JsonPropertyName("first_name")] string? FirstName = null,
    [property: JsonPropertyName("last_name")] string? LastName = null,
    [property: JsonPropertyName("username")] string? Username = null,
    [property: JsonPropertyName("has_topics_enabled")] bool HasTopicsEnabled = false);

public sealed record TelegramChat(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("type")] string Type = "");

public sealed record TelegramReplyMessage(
    [property: JsonPropertyName("message_id")] long MessageId);

public sealed record TelegramMessage(
    [property: JsonPropertyName("message_id")] long MessageId,
    [property: JsonPropertyName("date")] long Date,
    [property: JsonPropertyName("chat")] TelegramChat Chat,
    [property: JsonPropertyName("from")] TelegramUser? From = null,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("caption")] string? Caption = null,
    [property: JsonPropertyName("reply_to_message")] TelegramReplyMessage? ReplyToMessage = null,
    [property: JsonPropertyName("message_thread_id")] long? MessageThreadId = null);

public sealed record TelegramCallbackQuery(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("from")] TelegramUser From,
    [property: JsonPropertyName("message")] TelegramMessage? Message = null,
    [property: JsonPropertyName("data")] string? Data = null);

public sealed record TelegramUpdate(
    [property: JsonPropertyName("update_id")] long UpdateId,
    [property: JsonPropertyName("message")] TelegramMessage? Message = null,
    [property: JsonPropertyName("callback_query")] TelegramCallbackQuery? CallbackQuery = null);
