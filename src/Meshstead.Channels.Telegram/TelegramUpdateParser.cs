using System.Globalization;

namespace Meshstead.Channels.Telegram;

/// <summary>Converts raw Telegram updates into channel-agnostic inbound messages or actions.</summary>
public static class TelegramUpdateParser
{
    public static bool TryParseMessage(
        TelegramUpdate update,
        DateTimeOffset now,
        out ChannelInboundMessage? message,
        string? targetAgentId = null)
    {
        message = null;
        var msg = update.Message;
        if (msg?.From is null || msg.From.IsBot) return false;

        var attachments = ExtractAudioAttachments(msg);
        var text = msg.Text ?? msg.Caption;
        if (string.IsNullOrWhiteSpace(text) && attachments is null) return false;

        var receivedAt = msg.Date > 0 ? DateTimeOffset.FromUnixTimeSeconds(msg.Date) : now;
        var threadId = msg.MessageThreadId is { } tid and > 0
            ? tid.ToString(CultureInfo.InvariantCulture)
            : null;
        // Telegram attaches an implicit reply_to_message pointing to the topic's root message id
        // on every ordinary post inside a topic; ignore that implicit pointer so it doesn't masquerade as a swipe-reply.
        var replyTo = msg.ReplyToMessage is { MessageId: > 0 } reply
            && (msg.MessageThreadId is not { } topicId || reply.MessageId != topicId)
            ? reply.MessageId.ToString(CultureInfo.InvariantCulture)
            : null;

        message = new ChannelInboundMessage(
            TelegramChannel.Id,
            msg.From.Id.ToString(CultureInfo.InvariantCulture),
            FormatUserDisplay(msg.From),
            msg.Chat.Id.ToString(CultureInfo.InvariantCulture),
            string.Equals(msg.Chat.Type, "private", StringComparison.OrdinalIgnoreCase),
            msg.MessageId.ToString(CultureInfo.InvariantCulture),
            replyTo,
            text?.Trim() ?? "",
            receivedAt,
            targetAgentId,
            threadId,
            attachments);
        return true;
    }

    private static List<ChannelInboundAttachment>? ExtractAudioAttachments(TelegramMessage msg)
    {
        List<ChannelInboundAttachment>? list = null;
        if (msg.Voice is { FileId.Length: > 0 } voice)
        {
            list ??= [];
            list.Add(new ChannelInboundAttachment(
                "audio",
                voice.FileId,
                "voice.ogg",
                voice.MimeType ?? "audio/ogg",
                voice.FileSize));
        }

        if (msg.Audio is { FileId.Length: > 0 } audio)
        {
            list ??= [];
            list.Add(new ChannelInboundAttachment(
                "audio",
                audio.FileId,
                string.IsNullOrWhiteSpace(audio.FileName) ? "audio.mp3" : audio.FileName,
                audio.MimeType ?? "audio/mpeg",
                audio.FileSize));
        }

        return list;
    }

    public static bool TryParseAction(
        TelegramUpdate update,
        DateTimeOffset now,
        out ChannelInboundAction? action,
        string? targetAgentId = null)
    {
        action = null;
        var cb = update.CallbackQuery;
        if (cb is null || string.IsNullOrEmpty(cb.Id) || string.IsNullOrEmpty(cb.Data)) return false;
        if (cb.From.IsBot) return false;

        var spaceId = cb.Message is not null
            ? cb.Message.Chat.Id.ToString(CultureInfo.InvariantCulture)
            : cb.From.Id.ToString(CultureInfo.InvariantCulture);
        var messageId = cb.Message is { MessageId: > 0 } m
            ? m.MessageId.ToString(CultureInfo.InvariantCulture)
            : null;
        var threadId = cb.Message?.MessageThreadId is { } tid and > 0
            ? tid.ToString(CultureInfo.InvariantCulture)
            : null;
        var receivedAt = cb.Message is { Date: > 0 } dated
            ? DateTimeOffset.FromUnixTimeSeconds(dated.Date)
            : now;

        action = new ChannelInboundAction(
            TelegramChannel.Id,
            cb.Id,
            cb.From.Id.ToString(CultureInfo.InvariantCulture),
            spaceId,
            messageId,
            cb.Data,
            receivedAt,
            targetAgentId,
            threadId);
        return true;
    }

    internal static string? FormatUserDisplay(TelegramUser user)
    {
        if (!string.IsNullOrWhiteSpace(user.Username))
            return $"@{user.Username.Trim()}";

        var parts = new[] { user.FirstName?.Trim(), user.LastName?.Trim() }
            .Where(s => !string.IsNullOrEmpty(s))
            .ToArray();
        return parts.Length > 0 ? string.Join(' ', parts) : null;
    }
}
