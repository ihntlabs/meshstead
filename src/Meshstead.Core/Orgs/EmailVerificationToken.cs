using System.Buffers.Text;
using System.Security.Cryptography;
using Marten.Schema;

namespace Meshstead.Orgs;

/// <summary>A single-use token confirming ownership of a member's email address.</summary>
public sealed class EmailVerificationToken
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan ResendCooldown = TimeSpan.FromMinutes(5);

    /// <summary>32 random bytes, base64url without padding.</summary>
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string Email { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }

    [Version]
    public Guid Version { get; set; }

    public static EmailVerificationToken Issue(Guid orgId, Guid personId, string email, DateTimeOffset now) => new()
    {
        Id = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)),
        OrgId = orgId,
        PersonId = personId,
        Email = email.Trim(),
        CreatedAt = now,
        ExpiresAt = now + Lifetime,
    };

    public bool IsUsableAt(DateTimeOffset now) => UsedAt is null && now < ExpiresAt;
}
