namespace Meshstead.Channels;

/// <summary>
/// Maps a Telegram private-chat topic (<see cref="ExternalThreadId"/>) to a Meshstead room
/// and active thread. Stores IDs only — never message text.
/// </summary>
public sealed class ChannelTopicLink
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string ChannelId { get; set; } = "";
    public string BotKey { get; set; } = "";
    public string ExternalSpaceId { get; set; } = "";
    public string ExternalThreadId { get; set; } = "";
    public Guid RoomId { get; set; }
    public string? AgentId { get; set; }
    public Guid? ActiveThreadId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
