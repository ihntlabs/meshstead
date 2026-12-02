using Marten.Schema;

namespace Meshstead.Channels;

/// <summary>Single-use link code keyed by SHA-256 hash so raw tokens are never stored.</summary>
public sealed class ChannelLinkCode
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string ChannelId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }

    [Version]
    public Guid Version { get; set; }

    public bool IsUsableAt(DateTimeOffset now) => UsedAt is null && now < ExpiresAt;
}
