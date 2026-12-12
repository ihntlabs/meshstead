namespace Meshstead.Channels;

/// <summary>Interactive button attached to an outbound channel message (e.g. approval Approve/Deny).</summary>
public sealed record ChannelActionButton(string Label, string Data);

/// <summary>Slash command definition synced to a channel's native command menu.</summary>
public sealed record ChannelCommand(string Name, string Description);

/// <summary>Channel-agnostic outbound message handed to an <see cref="IMessagingChannel"/> adapter.</summary>
public sealed record ChannelOutboundMessage(
    Guid DeliveryId,
    string ExternalSpaceId,
    string Title,
    string Body,
    string? Url = null,
    IReadOnlyList<ChannelActionButton>? Actions = null,
    string? ReplyToExternalMessageId = null,
    string? ExternalThreadId = null,
    bool OmitHeader = false,
    bool OmitUrl = false);

/// <summary>Channel-agnostic outbound file/media payload handed to an <see cref="IMessagingChannel"/> adapter.</summary>
public sealed record ChannelOutboundFile(
    string FileName,
    string ContentType,
    Stream Content,
    string? Caption = null);

/// <summary>Outcome returned by an <see cref="IMessagingChannel"/> after sending an outbound message.</summary>
public sealed record ChannelOutboundResult(
    ChannelSendOutcome Outcome,
    string? ExternalMessageId = null,
    int? StatusCode = null,
    string? Reason = null);

/// <summary>Request to edit an existing message on a channel (e.g. recording an approval outcome).</summary>
public sealed record ChannelMessageUpdate(
    string ExternalSpaceId,
    string ExternalMessageId,
    string Text,
    bool ClearActions = true);

/// <summary>Normalized inbound attachment metadata received from a channel adapter.</summary>
public sealed record ChannelInboundAttachment(
    string Kind,
    string FileIdOrUrl,
    string FileName,
    string? ContentType = null,
    long? SizeBytes = null);

/// <summary>Normalized inbound message received from a channel adapter.</summary>
public sealed record ChannelInboundMessage(
    string ChannelId,
    string ExternalUserId,
    string? ExternalUserDisplay,
    string ExternalSpaceId,
    bool IsDirectMessage,
    string ExternalMessageId,
    string? ReplyToExternalMessageId,
    string Text,
    DateTimeOffset ReceivedAt,
    string? TargetAgentId = null,
    string? ExternalThreadId = null,
    IReadOnlyList<ChannelInboundAttachment>? Attachments = null);

/// <summary>Normalized inbound interactive action (button press) received from a channel adapter.</summary>
public sealed record ChannelInboundAction(
    string ChannelId,
    string InteractionId,
    string ExternalUserId,
    string ExternalSpaceId,
    string? ExternalMessageId,
    string ActionData,
    DateTimeOffset ReceivedAt,
    string? TargetAgentId = null,
    string? ExternalThreadId = null);
