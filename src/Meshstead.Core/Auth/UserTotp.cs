namespace Meshstead.Auth;

public sealed class TotpRecoveryCodeHash
{
    public string SaltBase64 { get; set; } = "";
    public string HashBase64 { get; set; } = "";
}

public sealed class ConsumedTwoFactorChallenge
{
    public Guid ChallengeId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>
/// Per-person TOTP second-factor state for password sign-in. Document Id equals <see cref="PersonId"/>.
/// Configured with <c>.UseOptimisticConcurrency(true)</c> so concurrent TOTP step replays and recovery-code
/// consumptions race-fail cleanly instead of double-spending.
/// </summary>
public sealed class UserTotp
{
    public const int MaxConsumedChallenges = 64;

    public Guid Id { get; set; }
    public Guid PersonId { get; set; }
    public Guid OrgId { get; set; }

    /// <summary>True only after live 6-digit confirmation completes. Pending setup leaves this false.</summary>
    public bool Enabled { get; set; }

    /// <summary>Active 20-byte TOTP secret encrypted under <see cref="ITotpSecretProtector"/> for <see cref="PersonId"/>.</summary>
    public string? ProtectedSecret { get; set; }

    /// <summary>Unconfirmed 20-byte TOTP secret staged during setup; promoted on confirm or cleared on expiry/sweep.</summary>
    public string? PendingProtectedSecret { get; set; }
    public DateTimeOffset? PendingCreatedAt { get; set; }
    public DateTimeOffset? PendingExpiresAt { get; set; }

    /// <summary>
    /// Highest RFC 6238 30-second time-step (<c>unixSeconds / 30</c>) accepted for this user.
    /// Any candidate code matching <c>step &lt;= LastUsedTimeStep</c> is rejected to prevent replay.
    /// </summary>
    public long? LastUsedTimeStep { get; set; }

    public DateTimeOffset? LastVerifiedAt { get; set; }
    public DateTimeOffset? EnabledAt { get; set; }
    public DateTimeOffset? RecoveryCodesGeneratedAt { get; set; }

    /// <summary>Remaining unconsumed salted PBKDF2-SHA256 recovery code hashes.</summary>
    public List<TotpRecoveryCodeHash> RecoveryCodes { get; set; } = [];

    /// <summary>
    /// Bounded ring of consumed <c>meshstead.2fa</c> challenge nonces not yet past their 5-minute TTL.
    /// Enforces strict single-use challenge invalidation without timestamp-equality bugs under frozen TestClock.
    /// </summary>
    public List<ConsumedTwoFactorChallenge> ConsumedChallenges { get; set; } = [];
}
