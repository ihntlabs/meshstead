using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.Channels.Slack;

/// <summary>Public profile of a Slack bot returned by POST /api/auth.test.</summary>
public sealed record SlackBotInfo(
    string BotUserId,
    string Handle,
    string DisplayName,
    string? TeamId = null,
    string? TeamName = null);

public sealed record SlackAuthTestResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("user_id")] string? UserId = null,
    [property: JsonPropertyName("user")] string? User = null,
    [property: JsonPropertyName("bot_id")] string? BotId = null,
    [property: JsonPropertyName("team_id")] string? TeamId = null,
    [property: JsonPropertyName("team")] string? Team = null);

public sealed record SlackConnectionsOpenResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("url")] string? Url = null);

public sealed record SlackPostMessageResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("channel")] string? Channel = null,
    [property: JsonPropertyName("ts")] string? Ts = null);

public sealed record SlackGetUploadUrlResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("upload_url")] string? UploadUrl = null,
    [property: JsonPropertyName("file_id")] string? FileId = null);

public sealed record SlackCompleteUploadResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("error")] string? Error = null);

public sealed record SlackUserProfile(
    [property: JsonPropertyName("display_name")] string? DisplayName = null,
    [property: JsonPropertyName("real_name")] string? RealName = null);

public sealed record SlackUser(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("real_name")] string? RealName = null,
    [property: JsonPropertyName("profile")] SlackUserProfile? Profile = null);

public sealed record SlackUserInfoResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("user")] SlackUser? User = null);

public sealed record SlackFile(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("mimetype")] string? Mimetype = null,
    [property: JsonPropertyName("size")] long? Size = null,
    [property: JsonPropertyName("url_private_download")] string? UrlPrivateDownload = null,
    [property: JsonPropertyName("url_private")] string? UrlPrivate = null);

public sealed record SlackSocketEnvelope(
    [property: JsonPropertyName("envelope_id")] string? EnvelopeId = null,
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("accepts_response_payload")] bool AcceptsResponsePayload = false,
    [property: JsonPropertyName("payload")] JsonElement? Payload = null,
    [property: JsonPropertyName("retry_attempt")] int? RetryAttempt = null,
    [property: JsonPropertyName("retry_reason")] string? RetryReason = null);

public sealed record SlackEventCallbackPayload(
    [property: JsonPropertyName("team_id")] string? TeamId = null,
    [property: JsonPropertyName("api_app_id")] string? ApiAppId = null,
    [property: JsonPropertyName("event")] SlackMessageEvent? Event = null);

public sealed record SlackMessageEvent(
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("subtype")] string? Subtype = null,
    [property: JsonPropertyName("channel")] string? Channel = null,
    [property: JsonPropertyName("channel_type")] string? ChannelType = null,
    [property: JsonPropertyName("user")] string? User = null,
    [property: JsonPropertyName("bot_id")] string? BotId = null,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("ts")] string? Ts = null,
    [property: JsonPropertyName("thread_ts")] string? ThreadTs = null,
    [property: JsonPropertyName("files")] IReadOnlyList<SlackFile>? Files = null);

public sealed record SlackInteractionUser(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("username")] string? Username = null,
    [property: JsonPropertyName("name")] string? Name = null);

public sealed record SlackInteractionChannel(
    [property: JsonPropertyName("id")] string Id);

public sealed record SlackInteractionContainer(
    [property: JsonPropertyName("channel_id")] string? ChannelId = null,
    [property: JsonPropertyName("message_ts")] string? MessageTs = null,
    [property: JsonPropertyName("thread_ts")] string? ThreadTs = null);

public sealed record SlackInteractionMessage(
    [property: JsonPropertyName("ts")] string? Ts = null,
    [property: JsonPropertyName("thread_ts")] string? ThreadTs = null);

public sealed record SlackBlockAction(
    [property: JsonPropertyName("action_id")] string? ActionId = null,
    [property: JsonPropertyName("value")] string? Value = null);

public sealed record SlackInteractionPayload(
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("user")] SlackInteractionUser? User = null,
    [property: JsonPropertyName("channel")] SlackInteractionChannel? Channel = null,
    [property: JsonPropertyName("container")] SlackInteractionContainer? Container = null,
    [property: JsonPropertyName("message")] SlackInteractionMessage? Message = null,
    [property: JsonPropertyName("actions")] IReadOnlyList<SlackBlockAction>? Actions = null,
    [property: JsonPropertyName("response_url")] string? ResponseUrl = null);

public sealed record SlackSlashCommandPayload(
    [property: JsonPropertyName("command")] string? Command = null,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("user_id")] string? UserId = null,
    [property: JsonPropertyName("user_name")] string? UserName = null,
    [property: JsonPropertyName("channel_id")] string? ChannelId = null,
    [property: JsonPropertyName("channel_name")] string? ChannelName = null,
    [property: JsonPropertyName("team_id")] string? TeamId = null,
    [property: JsonPropertyName("response_url")] string? ResponseUrl = null,
    [property: JsonPropertyName("trigger_id")] string? TriggerId = null);
