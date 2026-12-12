namespace Meshstead.Channels.Slack;

/// <summary>Minimal Slack Web API transport abstraction.</summary>
public interface ISlackApi
{
    Task<(bool Ok, SlackBotInfo? Bot, string? Error)> AuthTestAsync(string botToken, CancellationToken ct);
    Task<string> OpenSocketConnectionAsync(string appToken, CancellationToken ct);
    Task<ChannelOutboundResult> PostMessageAsync(
        string botToken,
        string channelId,
        string text,
        object[]? blocks,
        string? threadTs,
        CancellationToken ct);
    Task UpdateMessageAsync(
        string botToken,
        string channelId,
        string ts,
        string text,
        object[]? blocks,
        CancellationToken ct);
    Task PostResponseUrlAsync(string responseUrl, string text, bool ephemeral, CancellationToken ct);
    Task<string?> GetUserDisplayNameAsync(string botToken, string userId, CancellationToken ct);
    Task<Stream?> DownloadAttachmentAsync(string botToken, string url, long maxBytes, CancellationToken ct) =>
        Task.FromResult<Stream?>(null);

    Task<ChannelOutboundResult> UploadFileAsync(
        string botToken,
        string channelId,
        ChannelOutboundFile file,
        string? threadTs,
        CancellationToken ct) =>
        Task.FromResult(new ChannelOutboundResult(
            ChannelSendOutcome.PermanentFailure,
            null,
            null,
            "File sending is not supported."));
}
