using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.Channels.Discord;

/// <summary>Public profile of a Discord bot returned by GET /users/@me.</summary>
public sealed record DiscordBotInfo(string BotUserId, string Handle, string DisplayName);

public sealed record DiscordUser(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("global_name")] string? GlobalName = null,
    [property: JsonPropertyName("discriminator")] string? Discriminator = null,
    [property: JsonPropertyName("bot")] bool Bot = false);

public sealed record DiscordAttachment(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("filename")] string? Filename = null,
    [property: JsonPropertyName("content_type")] string? ContentType = null,
    [property: JsonPropertyName("size")] long? Size = null,
    [property: JsonPropertyName("url")] string? Url = null);

public sealed record DiscordMessage(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("channel_id")] string ChannelId,
    [property: JsonPropertyName("guild_id")] string? GuildId = null,
    [property: JsonPropertyName("content")] string? Content = null,
    [property: JsonPropertyName("timestamp")] string? Timestamp = null,
    [property: JsonPropertyName("author")] DiscordUser? Author = null,
    [property: JsonPropertyName("message_reference")] DiscordMessageReference? MessageReference = null,
    [property: JsonPropertyName("attachments")] IReadOnlyList<DiscordAttachment>? Attachments = null);

public sealed record DiscordMessageReference(
    [property: JsonPropertyName("message_id")] string? MessageId = null);

public sealed record DiscordInteractionMember(
    [property: JsonPropertyName("user")] DiscordUser? User = null);

public sealed record DiscordInteractionOption(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("value")] JsonElement? Value = null);

public sealed record DiscordInteractionData(
    [property: JsonPropertyName("custom_id")] string? CustomId = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("options")] IReadOnlyList<DiscordInteractionOption>? Options = null);

public sealed record DiscordInteraction(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("application_id")] string ApplicationId,
    [property: JsonPropertyName("type")] int Type,
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("channel_id")] string? ChannelId = null,
    [property: JsonPropertyName("guild_id")] string? GuildId = null,
    [property: JsonPropertyName("user")] DiscordUser? User = null,
    [property: JsonPropertyName("member")] DiscordInteractionMember? Member = null,
    [property: JsonPropertyName("message")] DiscordMessage? Message = null,
    [property: JsonPropertyName("data")] DiscordInteractionData? Data = null);

public sealed record DiscordGatewayBotResponse(
    [property: JsonPropertyName("url")] string Url);

public sealed record DiscordGatewayReady(
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("resume_gateway_url")] string? ResumeGatewayUrl = null,
    [property: JsonPropertyName("user")] DiscordUser? User = null);
