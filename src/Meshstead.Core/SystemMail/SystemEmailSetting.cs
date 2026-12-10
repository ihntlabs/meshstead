namespace Meshstead.Core.SystemMail;

/// <summary>
/// Per-org optional system/transactional SMTP settings for invites, recovery, security alerts,
/// admin operational alerts, and offline digests. Completely separate from user <c>MailCalendar</c> accounts.
/// </summary>
public sealed class SystemEmailSetting
{
    public Guid OrgId { get; set; }
    public bool Enabled { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public bool UseImplicitTls { get; set; }
    public bool RequireStartTls { get; set; } = true;
    public string? Username { get; set; }
    public string? PasswordProtected { get; set; }
    public string FromAddress { get; set; } = "";
    public string? FromName { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? UpdatedByPersonId { get; set; }
}

/// <summary>
/// Cooldown marker preventing repeated admin operational alerts of the same kind within a short window.
/// </summary>
public sealed class AdminAlertCooldown
{
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public string Kind { get; set; } = "";
    public DateTimeOffset LastSentAt { get; set; }

    public static string Key(Guid orgId, string kind) => $"{orgId:N}:{kind}";
}
