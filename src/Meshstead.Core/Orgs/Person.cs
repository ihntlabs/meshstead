using System.Text.Json.Serialization;

namespace Meshstead.Orgs;

/// <summary>Preferred measurement and temperature units for a person's profile.</summary>
public enum UnitPreference
{
    Auto = 0,
    Imperial = 1,
    Metric = 2,
}

/// <summary>Profile fields for the current turn's speaker, carried into prompt building.</summary>
public sealed record SpeakerProfile(string? Location, UnitPreference Units, string? About);

/// <summary>A human in an org. May exist without a login (for example a child who is only a subject of reminders).</summary>
public sealed class Person
{
    public const string ErasedDisplayName = "Deleted user";
    public const int MaxLocationLength = 120;
    public const int MaxAboutLength = 500;
    public const int MaxEmailLength = 254;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string DisplayName { get; set; } = "";
    public OrgRole Role { get; set; } = OrgRole.Member;
    public string TimeZone { get; set; } = "America/New_York";
    public string? Location { get; set; }
    public UnitPreference Units { get; set; } = UnitPreference.Auto;
    public string? About { get; set; }
    public string? Email { get; set; }
    public DateTimeOffset? EmailVerifiedAt { get; set; }
    public string? PendingEmail { get; set; }
    public bool EmailDigestEnabled { get; set; }
    public DateTimeOffset? LastOfflineDigestSentAt { get; set; }
    public bool HasLogin { get; set; }
    /// <summary>When the person was added. Null for people from before it was kept, who sort first.</summary>
    public DateTimeOffset? CreatedAt { get; set; }
    /// <summary>When the person was deactivated by an admin, or null if active.</summary>
    public DateTimeOffset? DisabledAt { get; set; }
    /// <summary>When the person's personal data and credentials were permanently erased, leaving an anonymized tombstone.</summary>
    public DateTimeOffset? ErasedAt { get; set; }

    [JsonIgnore]
    public bool IsErased => ErasedAt is not null;

    [JsonIgnore]
    public bool IsActive => DisabledAt is null && ErasedAt is null;

    /// <summary>True when <paramref name="zone"/> is a valid IANA/system time zone identifier known to this host.</summary>
    public static bool IsValidTimeZone(string? zone) =>
        !string.IsNullOrEmpty(zone)
        && zone.Length <= 64
        && char.IsAsciiLetter(zone[0])
        && zone.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '+' or '-')
        && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _);

    /// <summary>True when <paramref name="email"/> is a valid single email address within <see cref="MaxEmailLength"/>.</summary>
    public static bool IsValidEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        var trimmed = email.Trim();
        if (trimmed.Length > MaxEmailLength || trimmed.IndexOfAny(['\r', '\n', '\0']) >= 0) return false;
        if (!System.Net.Mail.MailAddress.TryCreate(trimmed, out var parsed)) return false;
        if (!string.Equals(parsed.Address, trimmed, StringComparison.Ordinal)) return false;
        var at = trimmed.LastIndexOf('@');
        return at > 0 && trimmed[(at + 1)..].Contains('.', StringComparison.Ordinal);
    }
}
