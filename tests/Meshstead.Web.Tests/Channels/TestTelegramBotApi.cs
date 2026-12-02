using System.Collections.Concurrent;
using System.Globalization;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;

namespace Meshstead.Web.Tests.Channels;

public sealed record SentTelegramMessage(
    string Token,
    string ChatId,
    string HtmlText,
    IReadOnlyList<ChannelActionButton>? Buttons,
    string? ReplyToMessageId,
    string? MessageId);

public sealed record EditedTelegramMessage(
    string Token,
    string ChatId,
    string MessageId,
    string HtmlText,
    bool ClearButtons);

public sealed record AnsweredTelegramCallback(string Token, string CallbackQueryId, string? Text);

public sealed class TestTelegramBotApi : ITelegramBotApi
{
    private long _nextMessageId = 1000;
    private readonly ConcurrentQueue<SentTelegramMessage> _sent = new();
    private readonly ConcurrentQueue<EditedTelegramMessage> _edited = new();
    private readonly ConcurrentQueue<AnsweredTelegramCallback> _callbacks = new();
    private readonly ConcurrentQueue<(string Token, string ChatId, string Action)> _typing = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<ChannelOutboundResult>> _scriptedByChat = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ChannelOutboundResult> _stickyByChat = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (bool Ok, TelegramBotInfo? Bot, string? Error)> _getMeByToken = new(StringComparer.Ordinal);

    public (bool Ok, TelegramBotInfo? Bot, string? Error) DefaultGetMe { get; set; } =
        (true, new TelegramBotInfo("999000111", "meshstead_test_bot", "Meshstead Test Bot"), null);

    public IReadOnlyList<SentTelegramMessage> Sent => _sent.ToList();
    public IReadOnlyList<EditedTelegramMessage> Edited => _edited.ToList();
    public IReadOnlyList<AnsweredTelegramCallback> Callbacks => _callbacks.ToList();
    public IReadOnlyList<(string Token, string ChatId, string Action)> Typing => _typing.ToList();

    public void ScriptGetMe(string token, bool ok, TelegramBotInfo? bot = null, string? error = null) =>
        _getMeByToken[token] = (ok, bot, error);

    public void ScriptResult(string chatId, ChannelOutboundResult result) =>
        _stickyByChat[chatId] = result;

    public void ScriptSequence(string chatId, params ChannelOutboundResult[] results) =>
        _scriptedByChat[chatId] = new ConcurrentQueue<ChannelOutboundResult>(results);

    public void Reset()
    {
        Interlocked.Exchange(ref _nextMessageId, 1000);
        _sent.Clear();
        _edited.Clear();
        _callbacks.Clear();
        _typing.Clear();
        _scriptedByChat.Clear();
        _stickyByChat.Clear();
        _getMeByToken.Clear();
        DefaultGetMe = (true, new TelegramBotInfo("999000111", "meshstead_test_bot", "Meshstead Test Bot"), null);
    }

    public Task<(bool Ok, TelegramBotInfo? Bot, string? Error)> GetMeAsync(string token, CancellationToken ct) =>
        Task.FromResult(_getMeByToken.TryGetValue(token, out var res) ? res : DefaultGetMe);

    public Task DeleteWebhookAsync(string token, CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(string token, long offset, int timeoutSeconds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TelegramUpdate>>([]);

    public Task<ChannelOutboundResult> SendMessageAsync(
        string token,
        string chatId,
        string htmlText,
        IReadOnlyList<ChannelActionButton>? buttons,
        string? replyToMessageId,
        CancellationToken ct)
    {
        ChannelOutboundResult outcome;
        if (_scriptedByChat.TryGetValue(chatId, out var q) && q.TryDequeue(out var next))
        {
            outcome = next;
        }
        else if (_stickyByChat.TryGetValue(chatId, out var sticky))
        {
            outcome = sticky;
        }
        else
        {
            var id = Interlocked.Increment(ref _nextMessageId).ToString(CultureInfo.InvariantCulture);
            outcome = new ChannelOutboundResult(ChannelSendOutcome.Sent, id, 200);
        }

        if (outcome.Outcome == ChannelSendOutcome.Sent && string.IsNullOrEmpty(outcome.ExternalMessageId))
        {
            var id = Interlocked.Increment(ref _nextMessageId).ToString(CultureInfo.InvariantCulture);
            outcome = outcome with { ExternalMessageId = id, StatusCode = outcome.StatusCode ?? 200 };
        }

        _sent.Enqueue(new SentTelegramMessage(token, chatId, htmlText, buttons, replyToMessageId, outcome.ExternalMessageId));
        return Task.FromResult(outcome);
    }

    public Task EditMessageTextAsync(string token, string chatId, string messageId, string htmlText, bool clearButtons, CancellationToken ct)
    {
        _edited.Enqueue(new EditedTelegramMessage(token, chatId, messageId, htmlText, clearButtons));
        return Task.CompletedTask;
    }

    public Task AnswerCallbackQueryAsync(string token, string callbackQueryId, string? text, CancellationToken ct)
    {
        _callbacks.Enqueue(new AnsweredTelegramCallback(token, callbackQueryId, text));
        return Task.CompletedTask;
    }

    public Task SendChatActionAsync(string token, string chatId, string action, CancellationToken ct)
    {
        _typing.Enqueue((token, chatId, action));
        return Task.CompletedTask;
    }
}
