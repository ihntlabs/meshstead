using Marten.Schema;

namespace Meshstead.Devices;

/// <summary>
/// A paired personal <c>meshstead-node</c> device belonging to a single <see cref="Orgs.Person"/>.
/// Read only through <see cref="UserDeviceStore"/> (enforced by <c>ReadPathTests</c>).
/// </summary>
public sealed class UserDevice
{
    public const int MaxNameLength = 80;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public string TokenPrefix { get; set; } = "";
    public string? Os { get; set; }
    public string? Arch { get; set; }
    public string? ClientVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }

    [Version]
    public Guid Version { get; set; }

    public bool IsActive => RevokedAt is null;
}

/// <summary>
/// Single-use, 5-minute Settings-initiated pairing code keyed by SHA-256 hash so raw codes are never persisted.
/// Read only through <see cref="UserDeviceStore"/> (enforced by <c>ReadPathTests</c>).
/// </summary>
public sealed class DevicePairingCode
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>SHA-256 hex digest of the normalized pairing code.</summary>
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public string? SuggestedName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }

    [Version]
    public Guid Version { get; set; }

    public bool IsUsableAt(DateTimeOffset now) => UsedAt is null && now < ExpiresAt;
}
