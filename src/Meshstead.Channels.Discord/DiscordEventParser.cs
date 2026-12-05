using System.Globalization;
using System.Text.Json;

namespace Meshstead.Channels.Discord;

/// <summary>Converts raw Discord Gateway events into channel-agnostic inbound messages or actions.</summary>
public static class DiscordEventParser
{
    public const int InteractionTypeApplicationCommand = 2;
    public const int InteractionTypeMessageComponent = 3;

    public static bool TryParseMessage(
        DiscordMessage msg,
        DateTimeOffset now,
        out ChannelInboundMessage? message,
        string? targetAgentId = null)
    {
        message = null;
        if (msg.Author is null || msg.Author.Bot) return false;
        var attachments = ExtractAudioAttachments(msg);
        if (string.IsNullOrWhiteSpace(msg.Content) && attachments is null) return false;

        var receivedAt = DateTimeOffset.TryParse(
            msg.Timestamp,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsedTs)
            ? parsedTs
            : now;

        message = new ChannelInboundMessage(
            DiscordChannel.Id,
            msg.Author.Id,
            FormatUserDisplay(msg.Author),
            msg.ChannelId,
            string.IsNullOrEmpty(msg.GuildId),
            msg.Id,
            msg.MessageReference?.MessageId,
            msg.Content?.Trim() ?? "",
            receivedAt,
            targetAgentId,
            Attachments: attachments);
        return true;
    }

    private static List<ChannelInboundAttachment>? ExtractAudioAttachments(DiscordMessage msg)
    {
        if (msg.Attachments is not { Count: > 0 })
            return null;

        List<ChannelInboundAttachment>? list = null;
        foreach (var att in msg.Attachments)
        {
            if (string.IsNullOrWhiteSpace(att.Url))
                continue;

            var isAudioMime = att.ContentType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true;
            var fileName = string.IsNullOrWhiteSpace(att.Filename) ? "audio.ogg" : att.Filename;
            var ext = Path.GetExtension(fileName);
            var isAudioExt = ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".webm", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".opus", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".flac", StringComparison.OrdinalIgnoreCase);

            if (!isAudioMime && !isAudioExt)
                continue;

            list ??= [];
            list.Add(new ChannelInboundAttachment(
                "audio",
                att.Url,
                fileName,
                att.ContentType,
                att.Size));
        }

        return list;
    }

    public static bool TryParseButtonAction(
        DiscordInteraction interaction,
        DateTimeOffset now,
        out ChannelInboundAction? action,
        string? targetAgentId = null)
    {
        action = null;
        if (interaction.Type != InteractionTypeMessageComponent) return false;
        if (string.IsNullOrEmpty(interaction.Id) || string.IsNullOrEmpty(interaction.Token)) return false;
        if (string.IsNullOrEmpty(interaction.Data?.CustomId)) return false;

        var actor = interaction.User ?? interaction.Member?.User;
        if (actor is null || actor.Bot) return false;

        var spaceId = !string.IsNullOrEmpty(interaction.ChannelId)
            ? interaction.ChannelId
            : actor.Id;

        action = new ChannelInboundAction(
            DiscordChannel.Id,
            PackInteractionId(interaction.Id, interaction.Token),
            actor.Id,
            spaceId,
            interaction.Message?.Id,
            interaction.Data.CustomId,
            now,
            targetAgentId);
        return true;
    }

    public static bool TryParseSlashCommand(
        DiscordInteraction interaction,
        DateTimeOffset now,
        out ChannelInboundMessage? message,
        string? targetAgentId = null)
    {
        message = null;
        if (interaction.Type != InteractionTypeApplicationCommand) return false;
        if (string.IsNullOrEmpty(interaction.Id) || string.IsNullOrEmpty(interaction.Data?.Name)) return false;

        var actor = interaction.User ?? interaction.Member?.User;
        if (actor is null || actor.Bot) return false;

        var commandName = interaction.Data.Name.Trim().ToLowerInvariant();
        var args = interaction.Data.Options?
            .Select(o => FormatOptionValue(o.Value))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToArray() ?? [];

        var text = args.Length > 0
            ? $"/{commandName} {string.Join(' ', args)}"
            : $"/{commandName}";

        var spaceId = !string.IsNullOrEmpty(interaction.ChannelId)
            ? interaction.ChannelId
            : actor.Id;

        message = new ChannelInboundMessage(
            DiscordChannel.Id,
            actor.Id,
            FormatUserDisplay(actor),
            spaceId,
            string.IsNullOrEmpty(interaction.GuildId),
            interaction.Id,
            null,
            text,
            now,
            targetAgentId);
        return true;
    }

    internal static string PackInteractionId(string interactionId, string interactionToken) =>
        $"{interactionId}:{interactionToken}";

    internal static bool TryUnpackInteractionId(string packed, out string interactionId, out string interactionToken)
    {
        interactionId = "";
        interactionToken = "";
        if (string.IsNullOrWhiteSpace(packed)) return false;
        var sep = packed.IndexOf(':');
        if (sep <= 0 || sep >= packed.Length - 1) return false;
        interactionId = packed[..sep];
        interactionToken = packed[(sep + 1)..];
        return true;
    }

    internal static string? FormatUserDisplay(DiscordUser user)
    {
        if (!string.IsNullOrWhiteSpace(user.Username))
            return $"@{user.Username.Trim()}";
        if (!string.IsNullOrWhiteSpace(user.GlobalName))
            return user.GlobalName.Trim();
        return null;
    }

    private static string? FormatOptionValue(JsonElement? value) => value switch
    {
        null => null,
        { ValueKind: JsonValueKind.String } e => e.GetString()?.Trim(),
        { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } e => e.ToString(),
        _ => null,
    };
}
