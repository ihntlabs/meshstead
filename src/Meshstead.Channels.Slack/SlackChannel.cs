namespace Meshstead.Channels.Slack;

/// <summary>
/// Slack Web API + Socket Mode adapter implementing <see cref="IMessagingChannel"/> and <see cref="IDeliveryChannel"/>.
/// Uses native Slack Web API and Socket Mode over standard .NET <see cref="HttpClient"/> and WebSockets.
/// </summary>
public sealed class SlackChannel(ISlackApi api) : IMessagingChannel
{
    public const string Id = "slack";

    public string ChannelId => Id;
    public string DisplayName => "Slack";

    public async Task<ChannelOutboundResult> SendAsync(string secret, ChannelOutboundMessage message, CancellationToken ct = default)
    {
        if (!SlackTokenPolicy.TryNormalizeBotToken(secret, out var token, out var error))
            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, error);

        var chunks = SlackFormatter.FormatChunks(
            message.Title,
            message.Body,
            message.Url,
            omitHeader: message.OmitHeader,
            omitUrl: message.OmitUrl);
        if (chunks.Count == 0)
            return new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, "Message body is empty.");

        var threadTs = !string.IsNullOrWhiteSpace(message.ExternalThreadId)
            ? message.ExternalThreadId
            : message.ReplyToExternalMessageId;

        ChannelOutboundResult? last = null;
        for (var i = 0; i < chunks.Count; i++)
        {
            var isLast = i == chunks.Count - 1;
            var blocks = isLast ? SlackFormatter.BuildBlocks(chunks[i], message.Actions) : null;
            last = await api.PostMessageAsync(
                token,
                message.ExternalSpaceId,
                chunks[i],
                blocks,
                threadTs,
                ct);

            if (last.Outcome != ChannelSendOutcome.Sent)
                return last;
        }

        return last ?? new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, "Nothing sent.");
    }

    public async Task UpdateAsync(string secret, ChannelMessageUpdate update, CancellationToken ct = default)
    {
        if (!SlackTokenPolicy.TryNormalizeBotToken(secret, out var token, out _))
            return;

        var text = SlackFormatter.FormatSimple("", update.Text);
        object[]? blocks = update.ClearActions ? [] : null;
        await api.UpdateMessageAsync(token, update.ExternalSpaceId, update.ExternalMessageId, text, blocks, ct);
    }

    public async Task AnswerInteractionAsync(string secret, string interactionId, string? text = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(interactionId) || string.IsNullOrWhiteSpace(text))
            return;

        await api.PostResponseUrlAsync(interactionId, text.Trim(), ephemeral: true, ct);
    }

    public Task SendTypingAsync(string secret, string externalSpaceId, string? externalThreadId = null, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task SendDraftAsync(string secret, string externalSpaceId, int draftId, string text, string? externalThreadId = null, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<string?> CreateTopicAsync(string secret, string externalSpaceId, string name, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    public Task SetCommandsAsync(string secret, IReadOnlyList<ChannelCommand> commands, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<Stream?> DownloadAttachmentAsync(string secret, ChannelInboundAttachment attachment, long maxBytes, CancellationToken ct)
    {
        if (!SlackTokenPolicy.TryNormalizeBotToken(secret, out var token, out _))
            return Task.FromResult<Stream?>(null);

        return api.DownloadAttachmentAsync(token, attachment.FileIdOrUrl, maxBytes, ct);
    }

    public Task<ChannelOutboundResult> SendFileAsync(
        string secret,
        string externalSpaceId,
        ChannelOutboundFile file,
        string? replyToExternalMessageId,
        string? externalThreadId,
        CancellationToken ct)
    {
        if (!SlackTokenPolicy.TryNormalizeBotToken(secret, out var token, out var error))
            return Task.FromResult(new ChannelOutboundResult(ChannelSendOutcome.PermanentFailure, null, null, error));

        var threadTs = !string.IsNullOrWhiteSpace(externalThreadId)
            ? externalThreadId
            : replyToExternalMessageId;

        return api.UploadFileAsync(token, externalSpaceId, file, threadTs, ct);
    }
}
