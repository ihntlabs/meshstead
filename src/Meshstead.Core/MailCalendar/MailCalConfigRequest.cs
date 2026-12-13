using System.Diagnostics.CodeAnalysis;
using Marten.Schema;

namespace Meshstead.MailCalendar;

/// <summary>Stored status numbers never change (persisted in Marten JSONB).</summary>
public enum MailCalConfigRequestStatus
{
    Pending = 0,
    Submitted = 1,
    Cancelled = 2,
}

/// <summary>Stored target numbers never change (persisted in Marten JSONB).</summary>
public enum MailCalConfigTarget
{
    ImapSmtp = 0,
    CalDav = 1,
    Fastmail = 2,
}

/// <summary>
/// Metadata for an inline personal mail/calendar configuration card emitted into a private 1:1 chat thread.
/// NEVER stores plaintext passwords, app passwords, bearer tokens, or credentials — secrets are verified live and
/// sealed directly into <see cref="MailCalAccount"/> + <c>SecretBlob</c> upon browser submission.
/// </summary>
public sealed class MailCalConfigRequest
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RoomId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid TurnId { get; set; }
    public string Agent { get; set; } = "";
    public Guid TargetPersonId { get; set; }
    public List<Guid> Audience { get; set; } = [];

    public MailCalConfigTarget Target { get; set; }

    /// <summary>Server-authored card heading synthesized strictly from validated preset/target/host — never free-form LLM text.</summary>
    public string Title { get; set; } = "";

    /// <summary>Short optional explanation of why the agent is requesting this personal mail/calendar connection.</summary>
    public string? Description { get; set; }

    /// <summary>Canonical preset id (<c>fastmail</c>, <c>icloud</c>, or <c>custom</c>).</summary>
    public string PresetId { get; set; } = "custom";

    /// <summary>True when endpoints are locked to a server-side canonical <see cref="MailCalPresets"/> entry.</summary>
    public bool IsPinnedPreset { get; set; }

    /// <summary>Suggested normalized label for the saved account (e.g. <c>fastmail</c>, <c>icloud</c>, <c>personal</c>).</summary>
    public string DefaultLabel { get; set; } = "personal";

    /// <summary>Optional non-secret email address or username hint.</summary>
    public string? SuggestedAddress { get; set; }

    /// <summary>Canonical IMAP <c>host:port</c> (pinned for presets or prefilled for custom IMAP/SMTP).</summary>
    public string? ImapEndpoint { get; set; }

    /// <summary>True for implicit TLS (993), false for STARTTLS (143).</summary>
    public bool ImapUseTls { get; set; } = true;

    /// <summary>Optional canonical SMTP <c>host:port</c>.</summary>
    public string? SmtpEndpoint { get; set; }

    /// <summary>True for implicit TLS (465), false for STARTTLS (587).</summary>
    public bool SmtpUseTls { get; set; } = true;

    /// <summary>Canonical CalDAV URL (pinned for presets or prefilled for custom CalDAV).</summary>
    public string? CalDavUrl { get; set; }

    /// <summary>True when the card offers connecting CalDAV alongside IMAP/SMTP in one submit (e.g. Fastmail).</summary>
    public bool OfferCalDav { get; set; }

    /// <summary>Default <see cref="MailAccessMode"/> pre-selected on the card for mail targets.</summary>
    public MailAccessMode DefaultAccessMode { get; set; } = MailAccessMode.Full;

    public MailCalConfigRequestStatus Status { get; set; } = MailCalConfigRequestStatus.Pending;

    /// <summary>Secret-free summary recorded on submit.</summary>
    public string? OutcomeSummary { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public Guid? DecidedBy { get; set; }

    /// <summary>Marten optimistic concurrency version so concurrent submit and cancel calls cannot both win.</summary>
    [Version]
    public Guid Version { get; set; }
}

/// <summary>Canonical tool name constants for mail/calendar inline setup cards.</summary>
public static class MailCalConfigTools
{
    public const string RequestConfig = "request_mail_calendar_config";
}

/// <summary>Validation, normalization, and server-authored title rules for <see cref="MailCalConfigRequest"/>.</summary>
public static class MailCalConfigRequestRules
{
    public const int MaxPendingPerThread = 10;
    public const int MaxDescriptionLength = 200;
    public const int MaxAddressLength = 254;

    public static readonly IReadOnlySet<string> ForbiddenSecretKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "password", "app_password", "apppassword", "pass", "passphrase", "passwd",
        "token", "bearer_token", "access_token", "refresh_token",
        "secret", "api_key", "apikey", "client_secret", "credential", "credentials", "auth",
    };

    public static string ToWireStatus(MailCalConfigRequestStatus status) => status switch
    {
        MailCalConfigRequestStatus.Pending => "pending",
        MailCalConfigRequestStatus.Submitted => "submitted",
        MailCalConfigRequestStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    public static string ToWireTarget(MailCalConfigTarget target) => target switch
    {
        MailCalConfigTarget.ImapSmtp => "imap_smtp",
        MailCalConfigTarget.CalDav => "caldav",
        MailCalConfigTarget.Fastmail => "fastmail",
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, null),
    };

    public static bool TryParseTarget(string? raw, out MailCalConfigTarget target)
    {
        target = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        switch (raw.Trim().ToLowerInvariant())
        {
            case "imap_smtp" or "imap-smtp" or "imapsmtp" or "imap":
                target = MailCalConfigTarget.ImapSmtp;
                return true;
            case "caldav" or "cal_dav" or "cal-dav":
                target = MailCalConfigTarget.CalDav;
                return true;
            case "fastmail":
                target = MailCalConfigTarget.Fastmail;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Synthesizes a server-authored heading strictly from validated target, canonical preset, and host metadata
    /// so an untrusted prompt injection can never spoof a phishing title on the card.
    /// </summary>
    public static string BuildServerTitle(
        MailCalConfigTarget target,
        string? presetId,
        string? imapEndpoint,
        string? calDavUrl)
    {
        if (target == MailCalConfigTarget.Fastmail)
            return "Connect Fastmail (Mail & Calendar)";

        if (MailCalPresets.TryGetPreset(presetId, out var preset))
        {
            return target switch
            {
                MailCalConfigTarget.ImapSmtp => $"Connect {preset.DisplayName} Mail",
                MailCalConfigTarget.CalDav => $"Connect {preset.DisplayName} Calendar (CalDAV)",
                _ => $"Connect {preset.DisplayName}",
            };
        }

        return target switch
        {
            MailCalConfigTarget.ImapSmtp => string.IsNullOrWhiteSpace(imapEndpoint)
                ? "Connect Custom Mail (IMAP/SMTP)"
                : $"Connect Custom Mail ({MailCalPresets.ExtractHostDisplay(imapEndpoint)})",
            MailCalConfigTarget.CalDav => string.IsNullOrWhiteSpace(calDavUrl)
                ? "Connect Custom Calendar (CalDAV)"
                : $"Connect Custom Calendar ({MailCalPresets.ExtractHostDisplay(calDavUrl)})",
            _ => "Connect Mail & Calendar",
        };
    }

    public static bool TryNormalizeDescription(string? raw, out string? description, [NotNullWhen(false)] out string? error)
    {
        description = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var trimmed = raw.Trim();
        if (trimmed.Length > MaxDescriptionLength)
        {
            error = $"Parameter \"description\" must be at most {MaxDescriptionLength} characters.";
            return false;
        }
        description = trimmed;
        return true;
    }

    public static bool TryNormalizeSuggestedAddress(string? raw, out string? address, [NotNullWhen(false)] out string? error)
    {
        address = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var trimmed = raw.Trim();
        if (trimmed.Length > MaxAddressLength || trimmed.IndexOfAny(['\r', '\n']) >= 0)
        {
            error = $"Parameter \"account_address\" must be a single line of at most {MaxAddressLength} characters.";
            return false;
        }
        address = trimmed;
        return true;
    }

    /// <summary>Derives a valid non-colliding CalDAV companion label when Fastmail connects both mail and calendar.</summary>
    public static string CompanionCalendarLabel(string mailNormalizedLabel)
    {
        var candidate = BuildWithSuffix(mailNormalizedLabel, "-calendar");
        if (!string.Equals(candidate, mailNormalizedLabel, StringComparison.Ordinal))
            return candidate;

        candidate = BuildWithSuffix(mailNormalizedLabel, "-cal");
        if (!string.Equals(candidate, mailNormalizedLabel, StringComparison.Ordinal))
            return candidate;

        return BuildWithSuffix(mailNormalizedLabel, "-cal2");

        static string BuildWithSuffix(string raw, string suffix)
        {
            var maxPrefix = MailCalRules.MaxLabelLength - suffix.Length;
            var prefix = raw.Length > maxPrefix
                ? raw[..maxPrefix].TrimEnd('-', '_')
                : raw;
            if (string.IsNullOrEmpty(prefix)) prefix = "mail";
            return $"{prefix}{suffix}";
        }
    }
}
