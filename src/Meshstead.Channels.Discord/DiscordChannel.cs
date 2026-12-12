using System.Collections.Concurrent;

namespace Meshstead.Channels.Discord;

/// <summary>
/// Discord Bot API v10 adapter implementing <see cref="IMessagingChannel"/> and <see cref="IDeliveryChannel"/>.
/// Uses native Discord REST v10 and Gateway v10 over standard .NET <see cref="HttpClient"/> and WebSockets.
/// </summary>
public sealed class DiscordChannel(IDiscordBotApi api) : IMessagingChannel
{
    public const string Id = "discord";
    private readonly ConcurrentDictionary<string, string> _appIdByToken = new(StringComparer.Ordinal);

    public string ChannelId => Id;
    public string DisplayName => "Discord";

    public async Task<ChannelOutboundResult> SendAsync(string secret, ChannelOutboundMessage message, CancellationToken ct = default)
    {
        if (!DiscordTokenPolicy.TryNormalize(secret, out var token, out var error))
            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, error);

        var chunks = DiscordFormatter.FormatChunks(
            message.Title,
            message.Body,
            message.Url,
            omitHeader: message.OmitHeader,
            omitUrl: message.OmitUrl);
        if (chunks.Count == 0)
            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, "Message body is empty.");

        ChannelOutboundResult? last = null;
        for (var i = 0; i < chunks.Count; i++)
        {
            var isFirst = i == 0;
            var isLast = i == chunks.Count - 1;
            last = await api.SendMessageAsync(
                token,
                message.ExternalSpaceId,
                chunks[i],
                isLast ? message.Actions : null,
                isFirst ? message.ReplyToExternalMessageId : null,
                ct);

            if (last.Outcome != ChannelSendOutcome.Sent)
                return last;
        }

        return last ?? new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, "Nothing sent.");
    }

    public async Task UpdateAsync(string secret, ChannelMessageUpdate update, CancellationToken ct = default)
    {
        if (!DiscordTokenPolicy.TryNormalize(secret, out var token, out _))
            return;

        var content = DiscordFormatter.FormatSimple("", update.Text);
        await api.EditMessageAsync(token, update.ExternalSpaceId, update.ExternalMessageId, content, update.ClearActions, ct);
    }

    public async Task AnswerInteractionAsync(string secret, string interactionId, string? text = null, CancellationToken ct = default)
    {
        if (!DiscordEventParser.TryUnpackInteractionId(interactionId, out var id, out var interactionToken))
            return;

        if (!string.IsNullOrWhiteSpace(text))
            await api.RespondToInteractionAsync(id, interactionToken, callbackType: 4, content: text.Trim(), ephemeral: true, ct);
        else
            await api.RespondToInteractionAsync(id, interactionToken, callbackType: 6, content: null, ephemeral: false, ct);
    }

    public async Task SendTypingAsync(string secret, string externalSpaceId, string? externalThreadId = null, CancellationToken ct = default)
    {
        if (!DiscordTokenPolicy.TryNormalize(secret, out var token, out _))
            return;

        await api.SendTypingAsync(token, externalSpaceId, ct);
    }

    public Task SendDraftAsync(string secret, string externalSpaceId, int draftId, string text, string? externalThreadId = null, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<string?> CreateTopicAsync(string secret, string externalSpaceId, string name, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    public async Task SetCommandsAsync(string secret, IReadOnlyList<ChannelCommand> commands, CancellationToken ct = default)
    {
        if (!DiscordTokenPolicy.TryNormalize(secret, out var token, out _))
            return;

        if (!_appIdByToken.TryGetValue(token, out var appId))
        {
            var (ok, bot, _) = await api.GetMeAsync(token, ct);
            if (!ok || bot is null || string.IsNullOrWhiteSpace(bot.BotUserId))
                return;
            appId = bot.BotUserId;
            _appIdByToken[token] = appId;
        }

        await api.RegisterGlobalCommandsAsync(token, appId, commands, ct);
    }

    public Task<Stream?> DownloadAttachmentAsync(string secret, ChannelInboundAttachment attachment, long maxBytes, CancellationToken ct) =>
        api.DownloadAttachmentAsync(attachment.FileIdOrUrl, maxBytes, ct);

    public Task<ChannelOutboundResult> SendFileAsync(
        string secret,
        string externalSpaceId,
        ChannelOutboundFile file,
        string? replyToExternalMessageId,
        string? externalThreadId,
        CancellationToken ct)
    {
        if (!DiscordTokenPolicy.TryNormalize(secret, out var token, out var error))
            return Task.FromResult(new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, error));

        return api.SendFileAsync(token, externalSpaceId, file, replyToExternalMessageId, ct);
    }
}
