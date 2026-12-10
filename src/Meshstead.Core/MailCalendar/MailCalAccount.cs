using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.MailCalendar;

/// <summary>Supported standards-first and Google mail/calendar account protocols.</summary>
public enum MailCalAccountKind
{
    Jmap = 0,
    Imap = 1,
    CalDav = 2,
    Google = 3,
}

/// <summary>Who owns and may use a connected mail/calendar account.</summary>
public enum MailCalAccountScope
{
    Personal = 0,
    Org = 1,
    Agent = 2,
}

/// <summary>What mail operations an account permits.</summary>
public enum MailAccessMode
{
    Full = 0,
    DraftOnly = 1,
    ReadOnly = 2,
}

/// <summary>
/// A connected mail and/or calendar account in an org (personal, org-wide/family, or agent-owned). Holds no secret:
/// credentials are sealed in the linked <see cref="SecretBlobId"/> (<c>SecretBlob</c>) and bound to this record's
/// org, owner, id, kind, address, and endpoints.
/// </summary>
public sealed class MailCalAccount
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid Owner { get; set; }

    /// <summary>Who owns and may use this account (default <see cref="MailCalAccountScope.Personal"/>).</summary>
    public MailCalAccountScope Scope { get; set; } = MailCalAccountScope.Personal;

    /// <summary>When <see cref="Scope"/> is <see cref="MailCalAccountScope.Agent"/>, the lowercase slug of the owning agent.</summary>
    public string? AgentId { get; set; }

    /// <summary>
    /// When <see cref="Scope"/> is <see cref="MailCalAccountScope.Personal"/>, allows the owner to use this account in shared
    /// rooms with explicit per-call owner approval. Ignored for other scopes.
    /// </summary>
    public bool AllowInSharedRoomsWithApproval { get; set; }

    /// <summary>Human-friendly label (e.g. "Personal", "Work").</summary>
    public string Label { get; set; } = "";

    /// <summary>Lowercase normalized slug unique per (OrgId, Owner).</summary>
    public string NormalizedLabel { get; set; } = "";

    public MailCalAccountKind Kind { get; set; }

    /// <summary>Display email address or account username (e.g. "alice@example.com").</summary>
    public string AccountAddress { get; set; } = "";

    /// <summary>
    /// Canonical origin (<c>https://host:port</c> or <c>http://host:port</c>) for JMAP/CalDAV/Google, or canonical
    /// <c>host:port</c> for IMAP.
    /// </summary>
    public string Endpoint { get; set; } = "";

    /// <summary>For IMAP: true for implicit TLS (port 993), false for STARTTLS (port 143).</summary>
    public bool UseTls { get; set; } = true;

    /// <summary>Optional <c>host:port</c> for SMTP submission on IMAP accounts.</summary>
    public string? SmtpEndpoint { get; set; }

    /// <summary>For SMTP: true for implicit TLS (465), false for STARTTLS (587).</summary>
    public bool SmtpUseTls { get; set; } = true;

    /// <summary>Optional default calendar id or CalDAV calendar path/URL.</summary>
    public string? DefaultCalendarId { get; set; }

    public bool SupportsMail { get; set; }
    public bool SupportsCalendar { get; set; }

    /// <summary>Whether agents may send, only draft, or only read mail on this account.</summary>
    public MailAccessMode MailAccessMode { get; set; } = MailAccessMode.Full;

    public Guid SecretBlobId { get; set; }
    public DateTimeOffset ConnectedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Validation and canonicalization helpers for <see cref="MailCalAccount"/> labels and host/port endpoints.</summary>
public static partial class MailCalRules
{
    public const int MaxLabelLength = 64;
    public const int MaxHostLength = 255;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,63}\z")]
    private static partial Regex LabelPattern();

    public static bool TryNormalizeLabel(string? raw, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "An account label is required (e.g. \"personal\" or \"work\").";
            return false;
        }
        var candidate = raw.Trim().ToLowerInvariant();
        if (candidate.Length > MaxLabelLength || !LabelPattern().IsMatch(candidate))
        {
            error = "Account label must be 1 to 64 lowercase letters, digits, hyphens, or underscores, starting with a letter or digit.";
            return false;
        }
        normalized = candidate;
        return true;
    }

    /// <summary>
    /// Parses a host[:port] endpoint for IMAP or SMTP, normalizing the host to ASCII punycode / lowercase or canonical IP.
    /// </summary>
    public static bool TryParseHostPort(string? raw, int defaultPort, out string host, out int port, out string canonical, out string? error)
    {
        host = "";
        port = defaultPort;
        canonical = "";
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "A server host is required.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || !string.IsNullOrEmpty(uri.PathAndQuery.TrimEnd('/')))
            {
                error = "Enter a mail server hostname and optional port, such as imap.example.com:993.";
                return false;
            }
            host = uri.IdnHost;
            port = uri.IsDefaultPort ? defaultPort : uri.Port;
        }
        else
        {
            if (trimmed.IndexOfAny(['/', '?', '#', '@', ' ', '\t', '\r', '\n']) >= 0)
            {
                error = "Enter a mail server hostname and optional port, such as imap.example.com:993.";
                return false;
            }
            if (trimmed.StartsWith('['))
            {
                var close = trimmed.IndexOf(']');
                if (close < 2)
                {
                    error = "Invalid IPv6 host syntax.";
                    return false;
                }
                host = trimmed[1..close];
                var rest = trimmed[(close + 1)..];
                if (rest.Length > 0)
                {
                    if (!rest.StartsWith(':') || !int.TryParse(rest[1..], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
                    {
                        error = "Port must be between 1 and 65535.";
                        return false;
                    }
                }
            }
            else
            {
                var colon = trimmed.IndexOf(':');
                if (colon >= 0)
                {
                    if (trimmed.IndexOf(':', colon + 1) >= 0)
                    {
                        error = "Wrap IPv6 addresses in brackets, e.g. [::1]:993.";
                        return false;
                    }
                    host = trimmed[..colon];
                    if (!int.TryParse(trimmed[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
                    {
                        error = "Port must be between 1 and 65535.";
                        return false;
                    }
                }
                else
                {
                    host = trimmed;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(host) || host.Length > MaxHostLength)
        {
            error = "Enter a valid server hostname.";
            return false;
        }

        host = host.Trim().TrimEnd('.');
        if (IPAddress.TryParse(host, out var ip))
        {
            host = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4().ToString() : ip.ToString();
        }
        else
        {
            try
            {
                host = new IdnMapping().GetAscii(host).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                error = "Enter a valid server hostname.";
                return false;
            }
            if (host.StartsWith('-') || host.Contains('*') || host.Split('.')[^1].All(char.IsAsciiDigit))
            {
                error = "Enter a valid server hostname.";
                return false;
            }
        }

        canonical = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        return true;
    }

    public static (bool Mail, bool Calendar) CapabilitiesFor(MailCalAccountKind kind) => kind switch
    {
        MailCalAccountKind.Jmap => (true, false),
        MailCalAccountKind.Imap => (true, false),
        MailCalAccountKind.CalDav => (false, true),
        MailCalAccountKind.Google => (true, true),
        _ => (false, false),
    };

    /// <summary>Synthetic owner id stored on organization-scoped mail/calendar accounts.</summary>
    public static readonly Guid OrgOwner = Guid.Empty;

    /// <summary>Deterministic synthetic owner id for an agent-scoped mail/calendar account in <paramref name="org"/>.</summary>
    public static Guid AgentOwnerId(OrgId org, AgentId agent) => AgentOwnerId(org, agent.Value);

    /// <summary>Deterministic synthetic owner id for an agent-scoped mail/calendar account in <paramref name="org"/>.</summary>
    public static Guid AgentOwnerId(OrgId org, string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:mail-cal:agent:{org.Value:N}:{agentId.Trim().ToLowerInvariant()}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }

    public static Guid OwnerFor(MailCalAccountScope scope, OrgId org, PersonId? person, string? agentId) => scope switch
    {
        MailCalAccountScope.Personal => person?.Value ?? throw new ArgumentException("A personal account requires an owner.", nameof(person)),
        MailCalAccountScope.Org => OrgOwner,
        MailCalAccountScope.Agent => AgentOwnerId(org, agentId ?? throw new ArgumentException("An agent account requires an agent id.", nameof(agentId))),
        _ => throw new ArgumentOutOfRangeException(nameof(scope)),
    };

    public static string ScopeTag(MailCalAccount account) => account.Scope switch
    {
        MailCalAccountScope.Personal => "personal",
        MailCalAccountScope.Org => "org",
        MailCalAccountScope.Agent => $"agent:{account.AgentId}",
        _ => "personal",
    };

    public static string QualifiedLabel(MailCalAccount account) =>
        $"{account.Scope.ToString().ToLowerInvariant()}:{account.NormalizedLabel}";

    public static bool TryParseScope(string? raw, out MailCalAccountScope scope)
    {
        scope = MailCalAccountScope.Personal;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.Trim().ToLowerInvariant() switch
        {
            "personal" => Set(MailCalAccountScope.Personal, out scope),
            "org" => Set(MailCalAccountScope.Org, out scope),
            "agent" => Set(MailCalAccountScope.Agent, out scope),
            _ => false,
        };

        static bool Set(MailCalAccountScope value, out MailCalAccountScope target)
        {
            target = value;
            return true;
        }
    }

    public static string FormatAccessMode(MailAccessMode mode) => mode switch
    {
        MailAccessMode.Full => "full",
        MailAccessMode.DraftOnly => "draft_only",
        MailAccessMode.ReadOnly => "read_only",
        _ => "full",
    };

    public static bool TryParseAccessMode(string? raw, out MailAccessMode mode)
    {
        mode = MailAccessMode.Full;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        switch (raw.Trim().ToLowerInvariant())
        {
            case "full":
                mode = MailAccessMode.Full;
                return true;
            case "draft_only":
            case "draft-only":
            case "draftonly":
                mode = MailAccessMode.DraftOnly;
                return true;
            case "read_only":
            case "read-only":
            case "readonly":
                mode = MailAccessMode.ReadOnly;
                return true;
            default:
                return false;
        }
    }
}
