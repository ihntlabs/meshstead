namespace Meshstead.Channels;

/// <summary>Links one external messaging account (e.g. a Telegram user ID) to a Meshstead <see cref="PersonId"/>.</summary>
public sealed class ChannelAccount
{
    public static readonly TimeSpan ActiveConversationWindow = TimeSpan.FromMinutes(15);

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string ChannelId { get; set; } = "";
    public string ExternalUserId { get; set; } = "";
    public string ExternalSpaceId { get; set; } = "";
    public string? ExternalDisplay { get; set; }
    public bool DeliveryEnabled { get; set; } = true;
    public string? ActiveAgentId { get; set; }
    public Guid? ActiveRoomId { get; set; }
    public Guid? ActiveThreadId { get; set; }
    public List<string> ActivatedAgentBots { get; set; } = [];
    public Dictionary<string, Guid> AgentActiveThreads { get; set; } = [];
    public Guid? LastInboundThreadId { get; set; }
    public DateTimeOffset? LastInboundAt { get; set; }
    public DateTimeOffset LinkedAt { get; set; }
    public DateTimeOffset? LastDeliveredAt { get; set; }
}
