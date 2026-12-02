namespace Meshstead.Channels;

public enum ChannelMessageDirection
{
    Inbound = 0,
    Outbound = 1,
}

/// <summary>
/// Maps an external channel message id to a Meshstead room/thread for deduplication and reply routing.
/// Stores IDs only — never message text.
/// </summary>
public sealed class ChannelMessageLink
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string ChannelId { get; set; } = "";
    public string ExternalSpaceId { get; set; } = "";
    public string ExternalMessageId { get; set; } = "";
    public Guid RoomId { get; set; }
    public Guid ThreadId { get; set; }
    public string? AgentId { get; set; }
    public ChannelMessageDirection Direction { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
