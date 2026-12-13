using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Meshstead.Providers;

namespace Meshstead.MailCalendar;

/// <summary>Server-owned canonical endpoints for a known hosted personal mail/calendar preset.</summary>
public sealed record MailCalPresetInfo(
    string Id,
    string DisplayName,
    string DefaultLabel,
    string ImapEndpoint,
    bool ImapUseTls,
    string SmtpEndpoint,
    bool SmtpUseTls,
    string CalDavUrl);

/// <summary>
/// Server-side canonical preset table for hosted personal mail &amp; calendar providers.
/// Prevents prompt-injected phishing cards from redirecting known preset credentials to attacker-controlled hosts.
/// </summary>
public static class MailCalPresets
{
    public static readonly MailCalPresetInfo Fastmail = new(
        Id: "fastmail",
        DisplayName: "Fastmail",
        DefaultLabel: "fastmail",
        ImapEndpoint: "imap.fastmail.com:993",
        ImapUseTls: true,
        SmtpEndpoint: "smtp.fastmail.com:465",
        SmtpUseTls: true,
        CalDavUrl: "https://caldav.fastmail.com/");

    public static readonly MailCalPresetInfo ICloud = new(
        Id: "icloud",
        DisplayName: "iCloud",
        DefaultLabel: "icloud",
        ImapEndpoint: "imap.mail.me.com:993",
        ImapUseTls: true,
        SmtpEndpoint: "smtp.mail.me.com:587",
        SmtpUseTls: false,
        CalDavUrl: "https://caldav.icloud.com/");

    public static readonly IReadOnlyList<MailCalPresetInfo> HostedPresets = [Fastmail, ICloud];

    private static readonly FrozenDictionary<string, MailCalPresetInfo> ById =
        HostedPresets.ToFrozenDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> CanonicalCalDavUrls =
        HostedPresets
            .Select(p => ProviderPresets.NormalizeUrlForCompare(p.CalDavUrl))
            .Where(u => u.Length > 0)
            .ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Looks up a known hosted mail/calendar preset (<c>fastmail</c> or <c>icloud</c>).</summary>
    public static bool TryGetPreset(string? presetId, [NotNullWhen(true)] out MailCalPresetInfo? preset)
    {
        preset = null;
        if (string.IsNullOrWhiteSpace(presetId)) return false;
        return ById.TryGetValue(presetId.Trim(), out preset);
    }

    /// <summary>True when <paramref name="url"/> matches a canonical hosted CalDAV preset URL.</summary>
    public static bool IsCanonicalCalDavUrl(string? url)
    {
        var normalized = ProviderPresets.NormalizeUrlForCompare(url);
        return normalized.Length > 0 && CanonicalCalDavUrls.Contains(normalized);
    }

    /// <summary>True when <paramref name="suppliedEndpoint"/> and optional <paramref name="useTls"/> match <paramref name="preset"/>'s canonical IMAP endpoint (or are omitted).</summary>
    public static bool MatchesImapEndpoint(MailCalPresetInfo preset, string? suppliedEndpoint, bool? useTls = null)
    {
        if (useTls.HasValue && useTls.Value != preset.ImapUseTls) return false;
        if (string.IsNullOrWhiteSpace(suppliedEndpoint)) return true;
        var defaultPort = preset.ImapUseTls ? 993 : 143;
        if (!MailCalRules.TryParseHostPort(suppliedEndpoint, defaultPort, out _, out _, out var canonical, out _))
            return false;
        return string.Equals(canonical, preset.ImapEndpoint, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="suppliedEndpoint"/> and optional <paramref name="useTls"/> match <paramref name="preset"/>'s canonical SMTP endpoint (or are omitted).</summary>
    public static bool MatchesSmtpEndpoint(MailCalPresetInfo preset, string? suppliedEndpoint, bool? useTls = null)
    {
        if (useTls.HasValue && useTls.Value != preset.SmtpUseTls) return false;
        if (string.IsNullOrWhiteSpace(suppliedEndpoint)) return true;
        var defaultPort = preset.SmtpUseTls ? 465 : 587;
        if (!MailCalRules.TryParseHostPort(suppliedEndpoint, defaultPort, out _, out _, out var canonical, out _))
            return false;
        return string.Equals(canonical, preset.SmtpEndpoint, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="suppliedUrl"/> matches <paramref name="preset"/>'s canonical CalDAV URL (or is omitted).</summary>
    public static bool MatchesCalDavUrl(MailCalPresetInfo preset, string? suppliedUrl)
    {
        if (string.IsNullOrWhiteSpace(suppliedUrl)) return true;
        return string.Equals(
            ProviderPresets.NormalizeUrlForCompare(preset.CalDavUrl),
            ProviderPresets.NormalizeUrlForCompare(suppliedUrl),
            StringComparison.Ordinal);
    }

    /// <summary>Returns a concise host[:port] label for server-authored titles and custom-host warning badges.</summary>
    public static string ExtractHostDisplay(string? endpointOrUrl)
    {
        if (string.IsNullOrWhiteSpace(endpointOrUrl)) return "";
        var trimmed = endpointOrUrl.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal))
            return ProviderPresets.ExtractHostDisplay(trimmed);
        return MailCalRules.TryParseHostPort(trimmed, 993, out var host, out var port, out _, out _)
            ? (host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}")
            : trimmed;
    }
}
