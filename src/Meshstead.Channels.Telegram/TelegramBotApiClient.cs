using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.Channels.Telegram;

/// <summary>
/// Calls the Telegram Bot API over <see cref="HttpClient"/>. Never includes the bot token or request URI in errors.
/// </summary>
public sealed class TelegramBotApiClient(Func<HttpClient> clientFactory) : ITelegramBotApi
{
    private static readonly Uri ApiOrigin = new("https://api.telegram.org/", UriKind.Absolute);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<(bool Ok, TelegramBotInfo? Bot, string? Error)> GetMeAsync(string token, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            using var response = await client.GetAsync(MethodUri(token, "getMe"), ct);
            var envelope = await TryReadEnvelope<TelegramUser>(response, ct);

            if (response.IsSuccessStatusCode && envelope is { Ok: true, Result: { } user })
            {
                var display = string.Join(' ', new[] { user.FirstName?.Trim(), user.LastName?.Trim() }.Where(s => !string.IsNullOrEmpty(s)));
                var info = new TelegramBotInfo(
                    user.Id.ToString(CultureInfo.InvariantCulture),
                    user.Username?.Trim() ?? "",
                    string.IsNullOrEmpty(display) ? (user.Username?.Trim() ?? "Telegram Bot") : display);
                return (true, info, null);
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
                return (false, null, "Telegram rejected this bot token.");

            return (false, null, SafeDescription(envelope?.Description, (int)response.StatusCode));
        }
        catch (HttpRequestException)
        {
            return (false, null, "Could not reach Telegram Bot API.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, null, "Timed out contacting Telegram Bot API.");
        }
    }

    public async Task DeleteWebhookAsync(string token, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            using var response = await client.PostAsJsonAsync(
                MethodUri(token, "deleteWebhook"),
                new { drop_pending_updates = false },
                JsonOptions,
                ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort before starting long-polling; polling retries handle connectivity.
        }
    }

    public async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(string token, long offset, int timeoutSeconds, CancellationToken ct)
    {
        using var client = CreateClient(TimeSpan.FromSeconds(Math.Max(10, timeoutSeconds + 15)));
        var payload = new
        {
            offset,
            timeout = timeoutSeconds,
            allowed_updates = new[] { "message", "callback_query" },
        };

        try
        {
            using var response = await client.PostAsJsonAsync(MethodUri(token, "getUpdates"), payload, JsonOptions, ct);
            var envelope = await TryReadEnvelope<TelegramUpdate[]>(response, ct);
            if (response.IsSuccessStatusCode && envelope is { Ok: true, Result: { } updates })
                return updates;

            var status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException($"Telegram rejected bot token ({status}).");
            throw new ChannelTransientException(TelegramChannel.Id, status, SafeDescription(envelope?.Description, status));
        }
        catch (HttpRequestException ex)
        {
            // Never propagate HttpRequestException directly since its Message/Data may contain the URI.
            throw new ChannelTransientException(TelegramChannel.Id, null, ex.GetType().Name);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ChannelTransientException(TelegramChannel.Id, null, "Timeout");
        }
    }

    public async Task<ChannelOutboundResult> SendMessageAsync(
        string token,
        string chatId,
        string htmlText,
        IReadOnlyList<ChannelActionButton>? buttons,
        string? replyToMessageId,
        CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            object? replyMarkup = buttons is { Count: > 0 }
                ? new
                {
                    inline_keyboard = new[]
                    {
                        buttons.Select(b => new { text = b.Label, callback_data = b.Data }).ToArray(),
                    },
                }
                : null;

            long? replyId = long.TryParse(replyToMessageId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedReply)
                ? parsedReply
                : null;

            var body = new SendMessagePayload(chatId, htmlText, "HTML", true, replyId, replyMarkup);
            using var response = await client.PostAsJsonAsync(MethodUri(token, "sendMessage"), body, JsonOptions, ct);
            var envelope = await TryReadEnvelope<TelegramSentMessage>(response, ct);

            if (response.IsSuccessStatusCode && envelope is { Ok: true, Result: { } sent })
            {
                return new ChannelOutboundResult(
                    ChannelSendOutcome.Sent,
                    sent.MessageId.ToString(CultureInfo.InvariantCulture),
                    (int)response.StatusCode);
            }

            return MapFailure((int)response.StatusCode, envelope?.Description);
        }
        catch (HttpRequestException ex)
        {
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, null, ex.GetType().Name);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, null, "Timeout");
        }
    }

    public async Task EditMessageTextAsync(string token, string chatId, string messageId, string htmlText, bool clearButtons, CancellationToken ct)
    {
        if (!long.TryParse(messageId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var msgId))
            return;

        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(15));
            var body = new EditMessageTextPayload(
                chatId,
                msgId,
                htmlText,
                "HTML",
                clearButtons ? new { inline_keyboard = Array.Empty<object[]>() } : null);
            using var response = await client.PostAsJsonAsync(MethodUri(token, "editMessageText"), body, JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort UI update.
        }
    }

    public async Task AnswerCallbackQueryAsync(string token, string callbackQueryId, string? text, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(10));
            var body = new { callback_query_id = callbackQueryId, text };
            using var response = await client.PostAsJsonAsync(MethodUri(token, "answerCallbackQuery"), body, JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort callback ack.
        }
    }

    public async Task SendChatActionAsync(string token, string chatId, string action, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(5));
            var body = new { chat_id = chatId, action };
            using var response = await client.PostAsJsonAsync(MethodUri(token, "sendChatAction"), body, JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort typing indicator.
        }
    }

    private HttpClient CreateClient(TimeSpan timeout)
    {
        var client = clientFactory();
        client.Timeout = timeout;
        return client;
    }

    private static Uri MethodUri(string token, string method) =>
        new(ApiOrigin, $"bot{token}/{method}");

    private static ChannelOutboundResult MapFailure(int statusCode, string? description)
    {
        if (statusCode == (int)HttpStatusCode.Forbidden)
            return new ChannelOutboundResult(ChannelSendOutcome.Unreachable, null, statusCode, SafeDescription(description, statusCode));

        if (statusCode == (int)HttpStatusCode.TooManyRequests || statusCode >= 500)
            return new ChannelOutboundResult(ChannelSendOutcome.TransientFailure, null, statusCode, SafeDescription(description, statusCode));

        return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, statusCode, SafeDescription(description, statusCode));
    }

    private static string SafeDescription(string? description, int statusCode) =>
        string.IsNullOrWhiteSpace(description) ? $"HTTP {statusCode}" : description.Trim();

    private static async Task<TelegramApiResponse<T>?> TryReadEnvelope<T>(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<TelegramApiResponse<T>>(JsonOptions, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed record TelegramApiResponse<T>(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("result")] T? Result,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("error_code")] int? ErrorCode);

    private sealed record TelegramSentMessage([property: JsonPropertyName("message_id")] long MessageId);

    private sealed record SendMessagePayload(
        [property: JsonPropertyName("chat_id")] string ChatId,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("parse_mode")] string ParseMode,
        [property: JsonPropertyName("disable_web_page_preview")] bool DisableWebPagePreview,
        [property: JsonPropertyName("reply_to_message_id")] long? ReplyToMessageId,
        [property: JsonPropertyName("reply_markup")] object? ReplyMarkup);

    private sealed record EditMessageTextPayload(
        [property: JsonPropertyName("chat_id")] string ChatId,
        [property: JsonPropertyName("message_id")] long MessageId,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("parse_mode")] string ParseMode,
        [property: JsonPropertyName("reply_markup")] object? ReplyMarkup);
}
