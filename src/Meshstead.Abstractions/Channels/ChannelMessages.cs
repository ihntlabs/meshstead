namespace Meshstead.Channels;

/// <summary>Interactive button attached to an outbound channel message (e.g. approval Approve/Deny).</summary>
public sealed record ChannelActionButton(string Label, string Data);

/// <summary>Channel-agnostic outbound message handed to an <see cref="IMessagingChannel"/> adapter.</summary>
public sealed record ChannelOutboundMessage(
    Guid DeliveryId,
    string ExternalSpaceId,
    string Title,
    string Body,
    string? Url = null,
    IReadOnlyList<ChannelActionButton>? Actions = null,
    string? ReplyToExternalMessageId = null);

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
    DateTimeOffset ReceivedAt);

/// <summary>Normalized inbound interactive action (button press) received from a channel adapter.</summary>
public sealed record ChannelInboundAction(
    string ChannelId,
    string InteractionId,
    string ExternalUserId,
    string ExternalSpaceId,
    string? ExternalMessageId,
    string ActionData,
    DateTimeOffset ReceivedAt);
