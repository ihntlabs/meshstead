using System.Text;
using Meshstead.Secrets;
using Meshstead.Skills;

namespace Meshstead.BrowserProfiles;

/// <summary>Captured browser interaction kind emitted by the in-page workflow recorder.</summary>
public enum RecordedBrowserStepKind
{
    Navigate = 0,
    Click = 1,
    Fill = 2,
    FillSecret = 3,
    Select = 4,
    Submit = 5,
}

/// <summary>A single bounded DOM/navigation step captured during a Record-to-Skill session.</summary>
public sealed record RecordedBrowserStep(
    RecordedBrowserStepKind Kind,
    string? Url,
    string? Selector,
    string? Label,
    string? Value,
    long AtMs);

/// <summary>Scrubbed <c>agentskills.io</c> skill draft compiled from recorded browser steps for user review.</summary>
public sealed record CompiledBrowserSkillDraft(
    string Name,
    string Description,
    string Body,
    string Markdown,
    int StepCount,
    int MaskedFieldCount,
    IReadOnlyList<string> Hosts);

/// <summary>
/// Pure deterministic compiler that scrubs recorded browser steps (invisible Unicode, URL userinfo and sensitive query
/// parameters, held secrets, and key-shaped tokens), upgrades secret-bearing text inputs to <c>vault_fill</c>
/// placeholders, and renders an <c>agentskills.io</c> <c>SKILL.md</c> draft for explicit user review.
/// </summary>
public static class BrowserWorkflowCompiler
{
    private const string RedactedParam = "REDACTED";
    private const string SecretPlaceholderRef = "<YOUR_SAVED_SECRET_NAME>";

    private static readonly HashSet<string> SensitiveQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "token",
        "access_token",
        "refresh_token",
        "id_token",
        "api_key",
        "apikey",
        "key",
        "secret",
        "client_secret",
        "password",
        "passwd",
        "pwd",
        "code",
        "state",
        "sig",
        "signature",
        "x-amz-signature",
        "x-amz-security-token",
        "x-goog-signature",
        "session",
        "session_id",
        "sessionid",
        "auth",
        "jwt",
    };

    public static CompiledBrowserSkillDraft Compile(
        IReadOnlyList<RecordedBrowserStep> steps,
        HeldSecrets heldSecrets,
        int inPageMaskedFields = 0,
        string? suggestedName = null)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(heldSecrets);

        var hosts = new List<string>();
        var hostSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scrubbedSteps = new List<RecordedBrowserStep>(Math.Min(steps.Count, BrowserProfileLimits.MaxRecordedSteps));
        var maskedFields = Math.Max(0, inPageMaskedFields);

        foreach (var raw in steps.Take(BrowserProfileLimits.MaxRecordedSteps))
        {
            var url = ScrubUrl(raw.Url, heldSecrets, out var host);
            if (!string.IsNullOrEmpty(host) && hostSet.Add(host))
                hosts.Add(host);

            var selector = ScrubText(raw.Selector, heldSecrets, out _);
            var label = ScrubText(raw.Label, heldSecrets, out _);

            var kind = raw.Kind;
            string? value = null;
            if (kind == RecordedBrowserStepKind.FillSecret)
            {
                value = null;
            }
            else if (raw.Value is not null)
            {
                var truncated = raw.Value.Length > BrowserProfileLimits.MaxRecordedValueChars
                    ? raw.Value[..BrowserProfileLimits.MaxRecordedValueChars]
                    : raw.Value;
                var scrubbedValue = ScrubText(truncated, heldSecrets, out var secretDetected);
                if (kind == RecordedBrowserStepKind.Fill && secretDetected)
                {
                    // Automatic secret-paste upgrade: never emit a secret value or a redacted literal in a Fill step.
                    kind = RecordedBrowserStepKind.FillSecret;
                    value = null;
                    maskedFields++;
                }
                else
                {
                    value = scrubbedValue;
                }
            }

            scrubbedSteps.Add(new RecordedBrowserStep(kind, url, selector, label, value, raw.AtMs));
        }

        var name = BuildSkillName(suggestedName, hosts, heldSecrets);
        var description = BuildDescription(hosts, scrubbedSteps.Count, maskedFields, heldSecrets);
        var body = BuildBody(scrubbedSteps, hosts, maskedFields);
        var markdown = SkillPackCodec.SerializeMarkdown(name, description, body);

        return new CompiledBrowserSkillDraft(
            Name: name,
            Description: description,
            Body: body,
            Markdown: markdown,
            StepCount: scrubbedSteps.Count,
            MaskedFieldCount: maskedFields,
            Hosts: hosts);
    }

    private static string? ScrubUrl(string? raw, HeldSecrets heldSecrets, out string? host)
    {
        host = null;
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var sanitized = InvisibleUnicode.Sanitize(raw.Trim());
        if (Uri.TryCreate(sanitized, UriKind.Absolute, out var uri)
            && (string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
        {
            host = uri.IdnHost.ToLowerInvariant();
            sanitized = RebuildSafeUrl(uri);
        }

        var cleaned = AnswerText.Clean(sanitized, heldSecrets, out _, out _);
        cleaned = KeyShapes.Mask(cleaned, out _);
        cleaned = InvisibleUnicode.Sanitize(cleaned);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static string RebuildSafeUrl(Uri uri)
    {
        var builder = new StringBuilder();
        builder.Append(uri.Scheme.ToLowerInvariant()).Append("://");
        // Always strip userinfo (user:pass@).
        var host = uri.HostNameType == UriHostNameType.IPv6 && !uri.Host.StartsWith('[')
            ? $"[{uri.Host}]"
            : uri.IdnHost.ToLowerInvariant();
        builder.Append(host);
        if (!uri.IsDefaultPort && uri.Port > 0)
            builder.Append(':').Append(uri.Port);

        builder.Append(uri.AbsolutePath);

        if (!string.IsNullOrEmpty(uri.Query))
        {
            var rawQuery = uri.Query.TrimStart('?');
            builder.Append('?').Append(RedactKeyValuePairs(rawQuery));
        }

        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            var rawFrag = uri.Fragment.TrimStart('#');
            if (rawFrag.Contains('='))
                builder.Append('#').Append(RedactKeyValuePairs(rawFrag));
            else
                builder.Append('#').Append(rawFrag);
        }

        return builder.ToString();
    }

    private static string RedactKeyValuePairs(string query)
    {
        var pairs = query.Split('&');
        for (var i = 0; i < pairs.Length; i++)
        {
            var pair = pairs[i];
            var eq = pair.IndexOf('=');
            if (eq < 0) continue;
            var key = Uri.UnescapeDataString(pair[..eq]);
            if (SensitiveQueryKeys.Contains(key))
                pairs[i] = $"{pair[..eq]}={RedactedParam}";
        }
        return string.Join('&', pairs);
    }

    private static string? ScrubText(string? raw, HeldSecrets heldSecrets, out bool secretDetected)
    {
        secretDetected = false;
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var sanitized = InvisibleUnicode.Sanitize(raw);
        var cleaned = AnswerText.Clean(sanitized, heldSecrets, out var removed, out var masked);
        cleaned = KeyShapes.Mask(cleaned, out var shapeMasked);
        cleaned = InvisibleUnicode.Sanitize(cleaned).Trim();
        secretDetected = removed > 0 || masked > 0 || shapeMasked > 0;
        return string.IsNullOrEmpty(cleaned) ? null : cleaned;
    }

    private static string BuildSkillName(string? suggestedName, IReadOnlyList<string> hosts, HeldSecrets heldSecrets)
    {
        var source = ScrubText(suggestedName, heldSecrets, out _);
        if (string.IsNullOrWhiteSpace(source) && hosts.Count > 0)
            source = $"browser-{hosts[0]}";
        if (string.IsNullOrWhiteSpace(source))
            source = "browser-workflow";

        var slug = Slugify(source);
        if (string.IsNullOrEmpty(slug) || slug.Length < SkillLimits.MinNameChars)
            return "browser-workflow";
        if (slug.Length > SkillLimits.MaxNameChars)
            slug = slug[..SkillLimits.MaxNameChars].TrimEnd('-');
        if (!SkillStore.LegalName(slug))
            return "browser-workflow";
        return slug;
    }

    private static string Slugify(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        var lastDash = false;
        foreach (var ch in raw.ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                if (sb.Length == 0 && ch is >= '0' and <= '9')
                    sb.Append("b-");
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        return sb.ToString().TrimEnd('-');
    }

    private static string BuildDescription(IReadOnlyList<string> hosts, int stepCount, int maskedFields, HeldSecrets heldSecrets)
    {
        var target = hosts.Count > 0 ? hosts[0] : "a web app";
        var maskedNote = maskedFields > 0 ? $" ({maskedFields} sensitive field(s) replaced with vault_fill)" : "";
        var raw = $"Recorded browser workflow for {target}: {stepCount} step(s){maskedNote}.";
        var clean = ScrubText(raw, heldSecrets, out _) ?? "Recorded browser workflow.";
        clean = clean.Replace('\r', ' ').Replace('\n', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ').Trim();
        if (clean.Length > SkillLimits.MaxDescriptionChars)
            clean = clean[..(SkillLimits.MaxDescriptionChars - 3)].TrimEnd() + "...";
        return clean.Length == 0 ? "Recorded browser workflow." : clean;
    }

    private static string BuildBody(IReadOnlyList<RecordedBrowserStep> steps, IReadOnlyList<string> hosts, int maskedFields)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Recorded Browser Workflow");
        sb.AppendLine();
        if (hosts.Count > 0)
        {
            sb.Append("Target host(s): ");
            sb.AppendLine(string.Join(", ", hosts.Select(h => $"`{h}`")));
            sb.AppendLine();
        }

        if (maskedFields > 0)
        {
            sb.AppendLine($"> **{maskedFields} sensitive field(s) were masked.** Before running this skill, save the site login in **Settings → Integrations & Credentials → Secrets** (with pinned `AllowedHosts`) and replace `{SecretPlaceholderRef}` below with the saved secret name.");
            sb.AppendLine();
        }

        sb.AppendLine("## Prerequisites");
        sb.AppendLine("- Use the built-in `browser` tool (`navigate`, `snapshot`, `click`, `type`, `select_option`, `save_profile`).");
        sb.AppendLine("- Never ask the user to paste passwords or tokens into chat; use `vault_fill` with a saved secret.");
        sb.AppendLine();
        sb.AppendLine("## Steps");
        sb.AppendLine();

        if (steps.Count == 0)
        {
            sb.AppendLine("1. Call `browser(action: \"navigate\", url: \"https://example.com\")` and inspect with `browser(action: \"snapshot\")`.");
        }
        else
        {
            var lastUrl = "";
            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                if (!string.IsNullOrEmpty(step.Url))
                    lastUrl = step.Url;

                var num = i + 1;
                var target = FormatTarget(step.Label, step.Selector);
                switch (step.Kind)
                {
                    case RecordedBrowserStepKind.Navigate:
                        sb.AppendLine($"{num}. Navigate to `{EscapeInline(step.Url ?? "")}` using `browser(action: \"navigate\", url: \"{EscapeString(step.Url ?? "")}\")`, then inspect refs with `browser(action: \"snapshot\")`.");
                        break;
                    case RecordedBrowserStepKind.Click:
                        sb.AppendLine($"{num}. Click {target} using `browser(action: \"snapshot\")` to locate its ref, then `browser(action: \"click\", ref: \"<ref>\", element: \"{EscapeString(step.Label ?? step.Selector ?? "element")}\")`.");
                        break;
                    case RecordedBrowserStepKind.Fill:
                        sb.AppendLine($"{num}. Fill {target} with `\"{EscapeString(step.Value ?? "")}\"` using `browser(action: \"type\", ref: \"<ref>\", element: \"{EscapeString(step.Label ?? step.Selector ?? "field")}\", text: \"{EscapeString(step.Value ?? "")}\")`.");
                        break;
                    case RecordedBrowserStepKind.FillSecret:
                        var sel = step.Selector ?? "<password-selector>";
                        var urlPart = string.IsNullOrEmpty(lastUrl) ? "https://example.com" : lastUrl;
                        sb.AppendLine($"{num}. Blind-fill secret field {target} using `vault_fill(vault_ref: \"{SecretPlaceholderRef}\", url: \"{EscapeString(urlPart)}\", selectors: {{ \"password\": \"{EscapeString(sel)}\" }})` (never read or type the secret directly).");
                        break;
                    case RecordedBrowserStepKind.Select:
                        sb.AppendLine($"{num}. Select `\"{EscapeString(step.Value ?? "")}\"` in {target} using `browser(action: \"select_option\", ref: \"<ref>\", element: \"{EscapeString(step.Label ?? step.Selector ?? "dropdown")}\", values: [\"{EscapeString(step.Value ?? "")}\"])`.");
                        break;
                    case RecordedBrowserStepKind.Submit:
                        sb.AppendLine($"{num}. Submit {target} using `browser(action: \"click\", ref: \"<ref>\", element: \"{EscapeString(step.Label ?? step.Selector ?? "submit")}\")` (or `browser(action: \"press_key\", key: \"Enter\")`), then verify with `browser(action: \"snapshot\")`.");
                        break;
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Finish");
        sb.AppendLine("- Once authenticated and verified, call `browser(action: \"save_profile\")` in a private 1:1 chat (or private job) so the session persists safely without storing credentials in chat or disk.");

        return sb.ToString().TrimEnd() + "\n";
    }

    private static string FormatTarget(string? label, string? selector)
    {
        if (!string.IsNullOrEmpty(label) && !string.IsNullOrEmpty(selector))
            return $"**{EscapeMarkdown(label)}** (`{EscapeInline(selector)}`)";
        if (!string.IsNullOrEmpty(label))
            return $"**{EscapeMarkdown(label)}**";
        if (!string.IsNullOrEmpty(selector))
            return $"`{EscapeInline(selector)}`";
        return "the target element";
    }

    private static string EscapeInline(string s) => s.Replace("`", "'", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');
    private static string EscapeMarkdown(string s) => s.Replace("*", "", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');
    private static string EscapeString(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');
}
