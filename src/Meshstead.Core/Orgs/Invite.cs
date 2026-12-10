using System.Buffers.Text;
using System.Security.Cryptography;
using Marten.Schema;

namespace Meshstead.Orgs;

/// <summary>A one-time code that lets a person register a passkey or set (or reset) their password. The id is the code.</summary>
public sealed class Invite
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(72);
    public static readonly TimeSpan RecoveryLifetime = TimeSpan.FromHours(1);

    /// <summary>32 random bytes, base64url without padding.</summary>
    public string Id { get; set; } = "";
    public Guid PersonId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public bool IsRecovery { get; set; }
    public string? SentToEmail { get; set; }

    /// <summary>Marten's version (a Guid). A claim is checked against the version the gate read, so of two claims racing on one invite one loses.</summary>
    [Version]
    public Guid Version { get; set; }

    public static Invite Issue(Guid personId, DateTimeOffset now, bool isRecovery = false, string? sentToEmail = null) => new()
    {
        Id = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)),
        PersonId = personId,
        ExpiresAt = now + (isRecovery ? RecoveryLifetime : Lifetime),
        IsRecovery = isRecovery,
        SentToEmail = string.IsNullOrWhiteSpace(sentToEmail) ? null : sentToEmail.Trim(),
    };

    public bool IsUsableAt(DateTimeOffset now) => UsedAt is null && now < ExpiresAt;
}
