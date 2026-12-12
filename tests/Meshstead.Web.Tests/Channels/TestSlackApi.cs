using System.Collections.Concurrent;
using System.Globalization;
using Meshstead.Channels;
using Meshstead.Channels.Slack;

namespace Meshstead.Web.Tests.Channels;

public sealed record SentSlackMessage(
    string BotToken,
    string ChannelId,
    string Text,
    object[]? Blocks,
    string? ThreadTs,
    string? Ts);

public sealed record UpdatedSlackMessage(
    string BotToken,
    string ChannelId,
    string Ts,
    string Text,
    object[]? Blocks);

public sealed record SentSlackFile(
    string BotToken,
    string ChannelId,
    string FileName,
    string ContentType,
    byte[] Bytes,
    string? Caption,
    string? ThreadTs,
    string? FileId);

public sealed class TestSlackApi : ISlackApi
{
    private long _nextTs = 1733335200;
    private readonly ConcurrentQueue<SentSlackMessage> _sent = new();
    private readonly ConcurrentQueue<UpdatedSlackMessage> _updated = new();
    private readonly ConcurrentQueue<SentSlackFile> _sentFiles = new();
    private readonly ConcurrentQueue<(string ResponseUrl, string Text, bool Ephemeral)> _responses = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<ChannelOutboundResult>> _scriptedByChannel = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ChannelOutboundResult> _stickyByChannel = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (bool Ok, SlackBotInfo? Bot, string? Error)> _authTestByToken = new(StringComparer.Ordinal);

    public (bool Ok, SlackBotInfo? Bot, string? Error) DefaultAuthTest { get; set; } =
        (true, new SlackBotInfo("U0123456789", "meshstead_slack_bot", "Meshstead Slack Bot", "T0123456789", "Test Workspace"), null);

    public IReadOnlyList<SentSlackMessage> Sent => _sent.ToList();
    public IReadOnlyList<UpdatedSlackMessage> Updated => _updated.ToList();
    public IReadOnlyList<SentSlackFile> SentFiles => _sentFiles.ToList();
    public ConcurrentDictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
    public IReadOnlyList<(string ResponseUrl, string Text, bool Ephemeral)> Responses => _responses.ToList();

    public void ScriptAuthTest(string botToken, bool ok, SlackBotInfo? bot = null, string? error = null) =>
        _authTestByToken[botToken] = (ok, bot, error);

    public void ScriptResult(string channelId, ChannelOutboundResult result) =>
        _stickyByChannel[channelId] = result;

    public void ScriptSequence(string channelId, params ChannelOutboundResult[] results) =>
        _scriptedByChannel[channelId] = new ConcurrentQueue<ChannelOutboundResult>(results);

    public void Reset()
    {
        Interlocked.Exchange(ref _nextTs, 1733335200);
        _sent.Clear();
        _updated.Clear();
        _sentFiles.Clear();
        Files.Clear();
        _responses.Clear();
        _scriptedByChannel.Clear();
        _stickyByChannel.Clear();
        _authTestByToken.Clear();
        DefaultAuthTest = (true, new SlackBotInfo("U0123456789", "meshstead_slack_bot", "Meshstead Slack Bot", "T0123456789", "Test Workspace"), null);
    }

    public Task<(bool Ok, SlackBotInfo? Bot, string? Error)> AuthTestAsync(string botToken, CancellationToken ct) =>
        Task.FromResult(_authTestByToken.TryGetValue(botToken, out var res) ? res : DefaultAuthTest);

    public Task<string> OpenSocketConnectionAsync(string appToken, CancellationToken ct) =>
        Task.FromResult("wss://wss-primary.slack.com/link/?ticket=test");

    public Task<ChannelOutboundResult> PostMessageAsync(
        string botToken,
        string channelId,
        string text,
        object[]? blocks,
        string? threadTs,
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
            var ts = $"{Interlocked.Increment(ref _nextTs).ToString(CultureInfo.InvariantCulture)}.000100";
            outcome = new ChannelOutboundResult(ChannelSendOutcome.Sent, ts, 200);
        }

        if (outcome.Outcome == ChannelSendOutcome.Sent && string.IsNullOrEmpty(outcome.ExternalMessageId))
        {
            var ts = $"{Interlocked.Increment(ref _nextTs).ToString(CultureInfo.InvariantCulture)}.000100";
            outcome = outcome with { ExternalMessageId = ts, StatusCode = outcome.StatusCode ?? 200 };
        }

        _sent.Enqueue(new SentSlackMessage(botToken, channelId, text, blocks, threadTs, outcome.ExternalMessageId));
        return Task.FromResult(outcome);
    }

    public Task UpdateMessageAsync(string botToken, string channelId, string ts, string text, object[]? blocks, CancellationToken ct)
    {
        _updated.Enqueue(new UpdatedSlackMessage(botToken, channelId, ts, text, blocks));
        return Task.CompletedTask;
    }

    public Task PostResponseUrlAsync(string responseUrl, string text, bool ephemeral, CancellationToken ct)
    {
        _responses.Enqueue((responseUrl, text, ephemeral));
        return Task.CompletedTask;
    }

    public Task<string?> GetUserDisplayNameAsync(string botToken, string userId, CancellationToken ct) =>
        Task.FromResult<string?>(null);

    public Task<Stream?> DownloadAttachmentAsync(string botToken, string url, long maxBytes, CancellationToken ct)
    {
        if (Files.TryGetValue(url, out var bytes) && bytes.Length <= maxBytes)
            return Task.FromResult<Stream?>(new MemoryStream(bytes, writable: false));
        return Task.FromResult<Stream?>(null);
    }

    public async Task<ChannelOutboundResult> UploadFileAsync(
        string botToken,
        string channelId,
        ChannelOutboundFile file,
        string? threadTs,
        CancellationToken ct)
    {
        if (file.Content.CanSeek)
            file.Content.Position = 0;
        using var ms = new MemoryStream();
        await file.Content.CopyToAsync(ms, ct);
        var fileId = $"F{Interlocked.Increment(ref _nextTs).ToString(CultureInfo.InvariantCulture)}";
        _sentFiles.Enqueue(new SentSlackFile(
            botToken, channelId, file.FileName, file.ContentType, ms.ToArray(), file.Caption, threadTs, fileId));
        return new ChannelOutboundResult(ChannelSendOutcome.Sent, fileId, 200);
    }
}
