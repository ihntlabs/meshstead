namespace Meshstead.Channels;

/// <summary>Organization-level configuration and sealed bot credential for one messaging channel.</summary>
public sealed class ChannelConfig
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string ChannelId { get; set; } = "";
    public string? AgentId { get; set; }
    public bool Enabled { get; set; }
    public bool HasTopicsEnabled { get; set; }
    public string? ProtectedSecret { get; set; }
    public string? SecretLast4 { get; set; }
    public string? ProtectedAppSecret { get; set; }
    public string? AppSecretLast4 { get; set; }
    public string? BotHandle { get; set; }
    public string? BotId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid UpdatedBy { get; set; }

    public string BotKey => string.IsNullOrEmpty(AgentId) ? "org" : $"agent:{AgentId}";
}
