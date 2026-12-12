using System.Globalization;

namespace Meshstead.Channels.Slack;

/// <summary>Converts raw Slack Socket Mode events into channel-agnostic inbound messages or actions.</summary>
public static class SlackEventParser
{
    public static bool TryParseMessage(
        SlackMessageEvent evt,
        DateTimeOffset now,
        out ChannelInboundMessage? message,
        string? targetAgentId = null,
        string? userDisplay = null)
    {
        message = null;
        if (!string.Equals(evt.Type, "message", StringComparison.Ordinal)) return false;
        if (!string.IsNullOrEmpty(evt.BotId)) return false;
        if (string.IsNullOrWhiteSpace(evt.User) || string.IsNullOrWhiteSpace(evt.Channel)) return false;

        // Allow plain user messages (null/empty subtype) and file_share (voice notes, images, documents).
        if (!string.IsNullOrEmpty(evt.Subtype) && !string.Equals(evt.Subtype, "file_share", StringComparison.Ordinal))
            return false;

        var attachments = ExtractAttachments(evt);
        var text = evt.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(text) && attachments is null)
            return false;

        var isDm = string.Equals(evt.ChannelType, "im", StringComparison.Ordinal)
            || evt.Channel.StartsWith("D", StringComparison.Ordinal);

        var receivedAt = ParseSlackTimestamp(evt.Ts) ?? now;
        var messageId = !string.IsNullOrWhiteSpace(evt.Ts) ? evt.Ts : now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

        message = new ChannelInboundMessage(
            SlackChannel.Id,
            evt.User,
            string.IsNullOrWhiteSpace(userDisplay) ? evt.User : userDisplay,
            evt.Channel,
            isDm,
            messageId,
            evt.ThreadTs,
            text,
            receivedAt,
            targetAgentId,
            evt.ThreadTs,
            attachments);
        return true;
    }

    public static bool TryParseBlockAction(
        SlackInteractionPayload payload,
        DateTimeOffset now,
        out ChannelInboundAction? action,
        string? targetAgentId = null)
    {
        action = null;
        if (!string.Equals(payload.Type, "block_actions", StringComparison.Ordinal)) return false;
        if (string.IsNullOrWhiteSpace(payload.User?.Id)) return false;
        if (payload.Actions is not { Count: > 0 }) return false;

        var first = payload.Actions[0];
        var actionData = !string.IsNullOrWhiteSpace(first.Value) ? first.Value : first.ActionId;
        if (string.IsNullOrWhiteSpace(actionData)) return false;

        var spaceId = payload.Channel?.Id
            ?? payload.Container?.ChannelId;
        if (string.IsNullOrWhiteSpace(spaceId) || !spaceId.StartsWith("D", StringComparison.Ordinal))
            return false;
        var messageTs = payload.Message?.Ts ?? payload.Container?.MessageTs;
        var threadTs = payload.Message?.ThreadTs ?? payload.Container?.ThreadTs;
        var interactionId = payload.ResponseUrl ?? "";

        action = new ChannelInboundAction(
            SlackChannel.Id,
            interactionId,
            payload.User.Id,
            spaceId,
            messageTs,
            actionData,
            now,
            targetAgentId,
            threadTs);
        return true;
    }

    public static bool TryParseSlashCommand(
        SlackSlashCommandPayload payload,
        DateTimeOffset now,
        out ChannelInboundMessage? message,
        string? targetAgentId = null)
    {
        message = null;
        if (string.IsNullOrWhiteSpace(payload.Command) || string.IsNullOrWhiteSpace(payload.UserId))
            return false;

        var cmd = payload.Command.Trim();
        if (!cmd.StartsWith('/'))
            cmd = "/" + cmd;
        cmd = cmd.ToLowerInvariant();

        var args = payload.Text?.Trim();
        var text = string.IsNullOrWhiteSpace(args) ? cmd : $"{cmd} {args}";
        var spaceId = !string.IsNullOrWhiteSpace(payload.ChannelId) ? payload.ChannelId : payload.UserId;
        var isDm = spaceId.StartsWith("D", StringComparison.Ordinal);
        var display = !string.IsNullOrWhiteSpace(payload.UserName) ? payload.UserName : payload.UserId;
        var msgId = !string.IsNullOrWhiteSpace(payload.TriggerId)
            ? payload.TriggerId
            : now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

        message = new ChannelInboundMessage(
            SlackChannel.Id,
            payload.UserId,
            display,
            spaceId,
            isDm,
            msgId,
            null,
            text,
            now,
            targetAgentId);
        return true;
    }

    private static List<ChannelInboundAttachment>? ExtractAttachments(SlackMessageEvent evt)
    {
        if (evt.Files is not { Count: > 0 })
            return null;

        List<ChannelInboundAttachment>? list = null;
        foreach (var file in evt.Files)
        {
            var url = file.UrlPrivateDownload ?? file.UrlPrivate;
            if (string.IsNullOrWhiteSpace(url))
                continue;

            var candidateName = !string.IsNullOrWhiteSpace(file.Name)
                ? file.Name
                : (!string.IsNullOrWhiteSpace(file.Title) ? file.Title : null);

            var kind = ClassifyFileKind(file.Mimetype, candidateName);
            var defaultName = kind switch
            {
                "audio" => "audio.ogg",
                "image" => "image.png",
                _ => "attachment",
            };
            var fileName = string.IsNullOrWhiteSpace(candidateName) ? defaultName : candidateName;

            list ??= [];
            list.Add(new ChannelInboundAttachment(
                kind,
                url,
                fileName,
                file.Mimetype,
                file.Size));
        }

        return list;
    }

    private static string ClassifyFileKind(string? mimeType, string? fileName)
    {
        if (mimeType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)
            return "audio";
        if (mimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            return "image";

        var ext = string.IsNullOrWhiteSpace(fileName) ? "" : Path.GetExtension(fileName);
        if (ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".opus", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".flac", StringComparison.OrdinalIgnoreCase))
        {
            return "audio";
        }

        if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
        {
            return "image";
        }

        return "file";
    }

    private static DateTimeOffset? ParseSlackTimestamp(string? ts)
    {
        if (string.IsNullOrWhiteSpace(ts))
            return null;

        var dot = ts.IndexOf('.');
        var secPart = dot >= 0 ? ts[..dot] : ts;
        if (!long.TryParse(secPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            return null;

        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }
}
