using System.Collections.Concurrent;
using System.Globalization;
using Meshstead.Channels;
using Meshstead.Channels.Discord;

namespace Meshstead.Web.Tests.Channels;

public sealed record SentDiscordMessage(
    string Token,
    string ChannelId,
    string Content,
    IReadOnlyList<ChannelActionButton>? Buttons,
    string? ReplyToMessageId,
    string? MessageId);

public sealed record EditedDiscordMessage(
    string Token,
    string ChannelId,
    string MessageId,
    string Content,
    bool ClearButtons);

public sealed record DiscordInteractionResponse(
    string InteractionId,
    string InteractionToken,
    int CallbackType,
    string? Content,
    bool Ephemeral);

public sealed record SentDiscordFile(
    string Token,
    string ChannelId,
    string FileName,
    string ContentType,
    byte[] Bytes,
    string? Caption,
    string? ReplyToMessageId,
    string? MessageId);

public sealed class TestDiscordBotApi : IDiscordBotApi
{
    private long _nextMessageId = 2000;
    private readonly ConcurrentQueue<SentDiscordMessage> _sent = new();
    private readonly ConcurrentQueue<EditedDiscordMessage> _edited = new();
    private readonly ConcurrentQueue<DiscordInteractionResponse> _interactions = new();
    private readonly ConcurrentQueue<SentDiscordFile> _sentFiles = new();
    private readonly ConcurrentQueue<(string Token, string ChannelId)> _typing = new();
    private readonly ConcurrentQueue<(string Token, string AppId, IReadOnlyList<ChannelCommand> Commands)> _commands = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<ChannelOutboundResult>> _scriptedByChannel = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ChannelOutboundResult> _stickyByChannel = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (bool Ok, DiscordBotInfo? Bot, string? Error)> _getMeByToken = new(StringComparer.Ordinal);

    public (bool Ok, DiscordBotInfo? Bot, string? Error) DefaultGetMe { get; set; } =
        (true, new DiscordBotInfo("123456789012345678", "meshstead_discord_bot", "Meshstead Discord Bot"), null);

    public IReadOnlyList<SentDiscordMessage> Sent => _sent.ToList();
    public IReadOnlyList<EditedDiscordMessage> Edited => _edited.ToList();
    public IReadOnlyList<DiscordInteractionResponse> Interactions => _interactions.ToList();
    public IReadOnlyList<SentDiscordFile> SentFiles => _sentFiles.ToList();
    public ConcurrentDictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
    public IReadOnlyList<(string Token, string ChannelId)> Typing => _typing.ToList();
    public IReadOnlyList<(string Token, string AppId, IReadOnlyList<ChannelCommand> Commands)> RegisteredCommands => _commands.ToList();

    public void ScriptGetMe(string token, bool ok, DiscordBotInfo? bot = null, string? error = null) =>
        _getMeByToken[token] = (ok, bot, error);

    public void ScriptResult(string channelId, ChannelOutboundResult result) =>
        _stickyByChannel[channelId] = result;

    public void ScriptSequence(string channelId, params ChannelOutboundResult[] results) =>
        _scriptedByChannel[channelId] = new ConcurrentQueue<ChannelOutboundResult>(results);

    public void Reset()
    {
        Interlocked.Exchange(ref _nextMessageId, 2000);
        _sent.Clear();
        _edited.Clear();
        _interactions.Clear();
        _sentFiles.Clear();
        Files.Clear();
        _typing.Clear();
        _commands.Clear();
        _scriptedByChannel.Clear();
        _stickyByChannel.Clear();
        _getMeByToken.Clear();
        DefaultGetMe = (true, new DiscordBotInfo("123456789012345678", "meshstead_discord_bot", "Meshstead Discord Bot"), null);
    }

    public Task<(bool Ok, DiscordBotInfo? Bot, string? Error)> GetMeAsync(string token, CancellationToken ct) =>
        Task.FromResult(_getMeByToken.TryGetValue(token, out var res) ? res : DefaultGetMe);

    public Task<string> GetGatewayUrlAsync(string token, CancellationToken ct) =>
        Task.FromResult("wss://gateway.discord.gg");

    public Task<ChannelOutboundResult> SendMessageAsync(
        string token,
        string channelId,
        string content,
        IReadOnlyList<ChannelActionButton>? buttons,
        string? replyToMessageId,
        CancellationToken ct)
    {
        ChannelOutboundResult outcome;
        if (_scriptedByChannel.TryGetValue(channelId, out var q) && q.TryDequeue(out var next))
        {
            outcome = next;
        }
        else if (_stickyByChannel.TryGetValue(channelId, out var sticky))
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

        _sent.Enqueue(new SentDiscordMessage(token, channelId, content, buttons, replyToMessageId, outcome.ExternalMessageId));
        return Task.FromResult(outcome);
    }

    public Task EditMessageAsync(string token, string channelId, string messageId, string content, bool clearButtons, CancellationToken ct)
    {
        _edited.Enqueue(new EditedDiscordMessage(token, channelId, messageId, content, clearButtons));
        return Task.CompletedTask;
    }

    public Task RespondToInteractionAsync(string interactionId, string interactionToken, int callbackType, string? content, bool ephemeral, CancellationToken ct)
    {
        _interactions.Enqueue(new DiscordInteractionResponse(interactionId, interactionToken, callbackType, content, ephemeral));
        return Task.CompletedTask;
    }

    public Task DeleteOriginalInteractionResponseAsync(string applicationId, string interactionToken, CancellationToken ct) =>
        Task.CompletedTask;

    public Task SendTypingAsync(string token, string channelId, CancellationToken ct)
    {
        _typing.Enqueue((token, channelId));
        return Task.CompletedTask;
    }

    public Task RegisterGlobalCommandsAsync(string token, string applicationId, IReadOnlyList<ChannelCommand> commands, CancellationToken ct)
    {
        _commands.Enqueue((token, applicationId, commands));
        return Task.CompletedTask;
    }

    public Task<Stream?> DownloadAttachmentAsync(string url, long maxBytes, CancellationToken ct)
    {
        if (Files.TryGetValue(url, out var bytes) && bytes.Length <= maxBytes)
            return Task.FromResult<Stream?>(new MemoryStream(bytes, writable: false));
        return Task.FromResult<Stream?>(null);
    }

    public async Task<ChannelOutboundResult> SendFileAsync(
        string token,
        string channelId,
        ChannelOutboundFile file,
        string? replyToMessageId,
        CancellationToken ct)
    {
        if (file.Content.CanSeek)
            file.Content.Position = 0;
        using var ms = new MemoryStream();
        await file.Content.CopyToAsync(ms, ct);
        var id = Interlocked.Increment(ref _nextMessageId).ToString(CultureInfo.InvariantCulture);
        _sentFiles.Enqueue(new SentDiscordFile(
            token, channelId, file.FileName, file.ContentType, ms.ToArray(), file.Caption, replyToMessageId, id));
        return new ChannelOutboundResult(ChannelSendOutcome.Sent, id, 200);
    }
}
