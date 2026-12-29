using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Marten.Schema;
using Meshstead.Tools;

namespace Meshstead.Mcp;

/// <summary>Transport mode for an org-level MCP server (numbers stored in Marten).</summary>
public enum McpTransportKind
{
    Http = 0,
    Stdio = 1,
}

/// <summary>Authentication header mode for an MCP Streamable HTTP server (numbers stored in Marten).</summary>
public enum McpAuthKind
{
    None = 0,
    Bearer = 1,
    Header = 2,
    OAuth = 3,
}

/// <summary>Discovered and configured OAuth 2.1 metadata for an HTTP MCP server.</summary>
public sealed class McpOAuthConfig
{
    public string? ResourceMetadataUrl { get; set; }
    public string? AuthorizationServerIssuer { get; set; }
    public string? AuthorizationEndpoint { get; set; }
    public string? TokenEndpoint { get; set; }
    public string? RegistrationEndpoint { get; set; }
    public string? RevocationEndpoint { get; set; }
    public string? ClientId { get; set; }
    public bool HasClientSecret { get; set; }
    public string? Scopes { get; set; }
    public bool DynamicallyRegistered { get; set; }
    public string? RegisteredCallbackUrl { get; set; }
    public DateTimeOffset? MetadataDiscoveredAt { get; set; }
}

/// <summary>Trust policy for an MCP server (numbers stored in Marten).</summary>
public enum McpTrustLevel
{
    Trusted = 0,
    Untrusted = 1,
}

/// <summary>A discovered remote MCP tool normalized to Meshstead's tool contract.</summary>
public sealed record McpToolSpec(
    string RemoteName,
    string ToolName,
    string Description,
    string ParametersSchema,
    ToolEffect Effect,
    bool ReadOnlyHint,
    bool DestructiveHint,
    string? UiResourceUri = null,
    bool ModelVisible = true,
    bool AppVisible = true);

/// <summary>
/// An org-level MCP server (Streamable HTTP or sandboxed stdio command) and its cached discovered tools.
/// Auth secrets and sealed stdio env vars live in a separate <c>SecretBlob</c> referenced by <see cref="SecretBlobId"/>.
/// </summary>
public sealed class McpServer
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public McpTransportKind Transport { get; set; } = McpTransportKind.Http;
    public string Url { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public McpAuthKind AuthKind { get; set; } = McpAuthKind.None;
    public string? AuthHeaderName { get; set; }
    public McpOAuthConfig? OAuth { get; set; }
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    public List<string> EnvKeys { get; set; } = [];
    public Dictionary<string, string> PlainEnv { get; set; } = [];
    public Guid? SecretBlobId { get; set; }
    public List<McpToolSpec> Tools { get; set; } = [];
    public McpTrustLevel Trust { get; set; } = McpTrustLevel.Trusted;
    public List<string> DisabledTools { get; set; } = [];
    /// <summary>Optional admin-configured per-tool <see cref="ToolEffect"/> overrides keyed by <see cref="McpToolSpec.RemoteName"/> (honored on <see cref="McpTrustLevel.Trusted"/> servers only).</summary>
    public Dictionary<string, ToolEffect> ToolEffectOverrides { get; set; } = [];
    public DateTimeOffset? LastSyncedAt { get; set; }
    public string? LastSyncError { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Marten optimistic concurrency version so concurrent edits, syncs, and per-tool toggles cannot clobber each other.</summary>
    [Version]
    public Guid Version { get; set; }

    public bool IsToolEnabled(string remoteName) =>
        Enabled && (DisabledTools is null || !DisabledTools.Contains(remoteName, StringComparer.Ordinal));

    public IEnumerable<McpToolSpec> EnabledTools() =>
        Enabled
            ? (Tools ?? []).Where(t => IsToolEnabled(t.RemoteName))
            : [];

    /// <summary>Enabled tools that may be advertised to and invoked directly by the LLM (excludes app-only helper tools).</summary>
    public IEnumerable<McpToolSpec> EnabledModelTools() =>
        EnabledTools().Where(t => t.ModelVisible);
}

/// <summary>Validation and tool-name normalization helpers for MCP servers.</summary>
public static partial class McpRules
{
    public const int MaxSlugLength = 20;
    public const int MaxNameLength = 100;
    public const int MaxUrlLength = 2_048;
    public const int MaxCommandLength = 128;
    public const int MaxArgsCount = 32;
    public const int MaxArgLength = 512;
    public const int MaxEnvVars = 32;
    public const int MaxEnvValueBytes = 8_192;
    public const int MaxServersPerOrg = 25;
    public const int MaxToolsPerServer = 100;
    public const int MaxToolNameLength = 64;
    public const int MaxToolDescriptionLength = 1_024;
    public const int MaxSecretBytes = 8_192;
    public const int MaxResponseBytes = 8_388_608;
    public const int MaxAppResourceBytes = 524_288;
    public const int MaxUiResourceUriLength = 512;
    public const int MaxCspOriginLength = 256;

    [GeneratedRegex(@"^[a-z][a-z0-9_]{1,19}\z")]
    private static partial Regex ValidSlugRegex();

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,64}\z")]
    private static partial Regex ValidHeaderNameRegex();

    [GeneratedRegex(@"^[^\s\p{Cc}]{1,128}\z")]
    private static partial Regex ValidCommandRegex();

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]{1,63}\z")]
    private static partial Regex ValidEnvKeyRegex();

    private static bool IsReservedEnvKey(string key) =>
        key is "PATH" or "HOME" or "USER" or "LOGNAME" or "SHELL" or "PWD" or "OLDPWD"
            or "TMPDIR" or "TERM" or "LANG" or "NODE_OPTIONS" or "NODE_PATH"
            or "BASH_ENV" or "ENV" or "IFS" or "CDPATH"
            or "HTTP_PROXY" or "HTTPS_PROXY" or "ALL_PROXY" or "NO_PROXY"
        || key.StartsWith("LC_", StringComparison.Ordinal)
        || key.StartsWith("LD_", StringComparison.Ordinal)
        || key.StartsWith("GIT_", StringComparison.Ordinal)
        || key.StartsWith("MESHSTEAD_", StringComparison.Ordinal)
        || key.StartsWith("PYTHON", StringComparison.Ordinal)
        || key.StartsWith("SSH_", StringComparison.Ordinal);

    public static bool TryParseTransportKind(string? raw, out McpTransportKind kind)
    {
        if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), "http", StringComparison.OrdinalIgnoreCase))
        {
            kind = McpTransportKind.Http;
            return true;
        }
        if (string.Equals(raw.Trim(), "stdio", StringComparison.OrdinalIgnoreCase))
        {
            kind = McpTransportKind.Stdio;
            return true;
        }
        kind = default;
        return false;
    }

    public static string ToWireTransportKind(McpTransportKind kind) => kind switch
    {
        McpTransportKind.Http => "http",
        McpTransportKind.Stdio => "stdio",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static bool TryValidateCommand(string? raw, [NotNullWhen(true)] out string? command, out string? error)
    {
        command = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Enter a command to launch (for example, npx or uvx).";
            return false;
        }
        var trimmed = raw.Trim();
        if (!ValidCommandRegex().IsMatch(trimmed))
        {
            error = $"Command \"{trimmed}\" must be 1–{MaxCommandLength} non-whitespace characters.";
            return false;
        }
        command = trimmed;
        return true;
    }

    public static bool TryValidateArgs(IReadOnlyList<string>? raw, out List<string> args, out string? error)
    {
        args = [];
        error = null;
        if (raw is null || raw.Count == 0) return true;
        if (raw.Count > MaxArgsCount)
        {
            error = $"At most {MaxArgsCount} arguments are allowed.";
            return false;
        }
        foreach (var item in raw)
        {
            if (item is null)
            {
                error = "Arguments cannot be null.";
                return false;
            }
            if (item.Length > MaxArgLength)
            {
                error = $"Each argument must be at most {MaxArgLength} characters.";
                return false;
            }
            foreach (var ch in item)
            {
                if (ch == '\0' || (char.IsControl(ch) && ch != '\t'))
                {
                    error = "Arguments cannot contain control characters.";
                    return false;
                }
            }
            args.Add(item);
        }
        return true;
    }

    public static bool TryValidateEnvKey(string? raw, [NotNullWhen(true)] out string? key, out string? error)
    {
        key = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Enter an environment variable name (for example, LINEAR_API_KEY).";
            return false;
        }
        var trimmed = raw.Trim();
        if (!ValidEnvKeyRegex().IsMatch(trimmed))
        {
            error = $"Environment variable \"{trimmed}\" must be 2–64 uppercase letters, digits, or underscores starting with a letter.";
            return false;
        }
        if (IsReservedEnvKey(trimmed))
        {
            error = $"Environment variable \"{trimmed}\" is reserved and cannot be overridden.";
            return false;
        }
        key = trimmed;
        return true;
    }

    private static readonly HashSet<string> SecretEnvWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SECRET", "SECRETS", "TOKEN", "TOKENS", "KEY", "KEYS", "PASSWORD", "PASSWD", "PASS",
        "AUTH", "CREDENTIAL", "CREDENTIALS", "PAT", "JWT", "COOKIE", "COOKIES",
        "PRIVATE", "SIGNING", "BEARER", "APIKEY",
    };

    /// <summary>Heuristic guess for whether an env var name likely holds a sensitive credential.</summary>
    public static bool LooksLikeSecretEnvKey(string key) =>
        !string.IsNullOrWhiteSpace(key)
        && key.Split('_', StringSplitOptions.RemoveEmptyEntries).Any(SecretEnvWords.Contains);

    private static readonly HashSet<string> ForbiddenHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Content-Type", "Transfer-Encoding", "Connection",
        "Cookie", "Accept", "Origin", "MCP-Session-Id", "MCP-Protocol-Version",
    };

    public static bool TryNormalizeSlug(string? raw, [NotNullWhen(true)] out string? slug, out string? error)
    {
        slug = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Enter a short slug (for example, linear or playwright).";
            return false;
        }
        var candidate = raw.Trim().ToLowerInvariant();
        if (!ValidSlugRegex().IsMatch(candidate))
        {
            error = $"Slug \"{candidate}\" must be 2–{MaxSlugLength} lowercase characters (letters, digits, underscores), starting with a letter.";
            return false;
        }
        slug = candidate;
        return true;
    }

    public static bool TryParseAuthKind(string? raw, out McpAuthKind kind)
    {
        if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), "none", StringComparison.OrdinalIgnoreCase))
        {
            kind = McpAuthKind.None;
            return true;
        }
        if (string.Equals(raw.Trim(), "bearer", StringComparison.OrdinalIgnoreCase))
        {
            kind = McpAuthKind.Bearer;
            return true;
        }
        if (string.Equals(raw.Trim(), "header", StringComparison.OrdinalIgnoreCase))
        {
            kind = McpAuthKind.Header;
            return true;
        }
        if (string.Equals(raw.Trim(), "oauth", StringComparison.OrdinalIgnoreCase))
        {
            kind = McpAuthKind.OAuth;
            return true;
        }
        kind = default;
        return false;
    }

    public static string ToWireAuthKind(McpAuthKind kind) => kind switch
    {
        McpAuthKind.None => "none",
        McpAuthKind.Bearer => "bearer",
        McpAuthKind.Header => "header",
        McpAuthKind.OAuth => "oauth",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static bool TryParseTrustLevel(string? raw, out McpTrustLevel trust)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            trust = default;
            return false;
        }
        if (string.Equals(raw.Trim(), "trusted", StringComparison.OrdinalIgnoreCase))
        {
            trust = McpTrustLevel.Trusted;
            return true;
        }
        if (string.Equals(raw.Trim(), "untrusted", StringComparison.OrdinalIgnoreCase))
        {
            trust = McpTrustLevel.Untrusted;
            return true;
        }
        trust = default;
        return false;
    }

    public static string ToWireTrustLevel(McpTrustLevel trust) => trust switch
    {
        McpTrustLevel.Trusted => "trusted",
        McpTrustLevel.Untrusted => "untrusted",
        _ => throw new ArgumentOutOfRangeException(nameof(trust), trust, null),
    };

    public static bool TryValidateHeaderName(string? raw, [NotNullWhen(true)] out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Enter a header name (for example, X-API-Key).";
            return false;
        }
        var trimmed = raw.Trim();
        if (!ValidHeaderNameRegex().IsMatch(trimmed))
        {
            error = "Header name must be 1–64 ASCII letters, digits, or hyphens.";
            return false;
        }
        if (ForbiddenHeaderNames.Contains(trimmed))
        {
            error = $"Header name \"{trimmed}\" is reserved and cannot be overridden.";
            return false;
        }
        normalized = trimmed;
        return true;
    }

    public static bool TryNormalizeUrl(string? raw, [NotNullWhen(true)] out Uri? uri, out string? error)
    {
        uri = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Enter an http or https endpoint URL.";
            return false;
        }
        var trimmed = raw.Trim();
        if (trimmed.Length > MaxUrlLength)
        {
            error = $"URL must be at most {MaxUrlLength} characters.";
            return false;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(parsed.Host)
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !string.IsNullOrEmpty(parsed.Fragment))
        {
            error = "Enter a valid http or https URL without embedded credentials or fragments.";
            return false;
        }
        uri = parsed;
        return true;
    }

    /// <summary>Returns canonical RFC 8707 / RFC 9728 resource URI without fragment.</summary>
    public static string CanonicalResourceUri(Uri endpoint)
    {
        var builder = new UriBuilder(endpoint) { Fragment = "" };
        var s = builder.Uri.GetLeftPart(UriPartial.Path);
        if (s.EndsWith('/') && builder.Uri.AbsolutePath.Length > 1)
            s = s.TrimEnd('/');
        return s;
    }

    public static bool IsOwnPrivateTurn(TurnContext ctx) =>
        ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker)
        && ctx.InitiatedBy is [var only] && (only == Initiators.Person(ctx.Speaker) || only.Kind == InitiatorKind.Job);

    public static bool IsInteractiveTurn(TurnContext ctx) =>
        ctx.Speaker != default
        && ctx.Thread != default
        && !ctx.InitiatedBy.Any(i => i.Kind is InitiatorKind.Job or InitiatorKind.BoardCard or InitiatorKind.Subagent);

    /// <summary>
    /// Formats a deterministic Meshstead tool name (<c>mcp_{slug}_{sanitized}</c>, matching <c>^[a-z][a-z0-9_]{1,63}\z</c>)
    /// while resolving collisions in <paramref name="used"/>.
    /// </summary>
    public static string BuildToolName(string slug, string remoteName, ISet<string> used)
    {
        var prefix = $"mcp_{slug}_";
        var sb = new StringBuilder(remoteName.Length);
        var lastUnderscore = false;
        foreach (var ch in remoteName.Trim())
        {
            var lower = char.IsAsciiLetter(ch) ? char.ToLowerInvariant(ch)
                : char.IsAsciiDigit(ch) ? ch
                : '_';
            if (lower == '_')
            {
                if (sb.Length == 0 || lastUnderscore) continue;
                lastUnderscore = true;
                sb.Append('_');
            }
            else
            {
                lastUnderscore = false;
                sb.Append(lower);
            }
        }
        var clean = sb.ToString().TrimEnd('_');
        if (clean.Length == 0) clean = "tool";

        var maxBase = MaxToolNameLength - prefix.Length;
        var baseName = clean.Length <= maxBase ? prefix + clean : prefix + clean[..maxBase].TrimEnd('_');
        if (used.Add(baseName)) return baseName;

        for (var i = 2; ; i++)
        {
            var suffix = "_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var maxWithSuffix = MaxToolNameLength - suffix.Length;
            var stem = baseName.Length <= maxWithSuffix ? baseName : baseName[..maxWithSuffix].TrimEnd('_');
            var candidate = stem + suffix;
            if (used.Add(candidate)) return candidate;
        }
    }

    public static string GroupName(string serverName) => $"MCP: {serverName}";

    private static readonly FrozenSet<string> DestructiveToolVerbs =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "delete", "remove", "drop", "destroy", "purge", "wipe", "revoke", "clear", "reset",
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when <paramref name="remoteName"/> contains a destructive verb token (split on punctuation/whitespace or camelCase boundaries).
    /// Used on <see cref="McpTrustLevel.Trusted"/> servers so routine writes carrying the MCP spec's default
    /// <c>destructiveHint: true</c> do not become unkeyed <see cref="ToolEffect.Destructive"/> cards unless they look destructive or
    /// carry an explicit admin override.
    /// </summary>
    public static bool HasDestructiveVerb(string remoteName)
    {
        if (string.IsNullOrWhiteSpace(remoteName)) return false;

        var start = -1;
        for (var i = 0; i <= remoteName.Length; i++)
        {
            var endOfString = i == remoteName.Length;
            var ch = endOfString ? '\0' : remoteName[i];
            var isAlnum = !endOfString && char.IsAsciiLetterOrDigit(ch);

            if (!isAlnum)
            {
                if (start >= 0 && DestructiveToolVerbs.Contains(remoteName[start..i]))
                    return true;
                start = -1;
                continue;
            }

            if (start < 0)
            {
                start = i;
                continue;
            }

            var prev = remoteName[i - 1];
            var camelSplit = (char.IsAsciiLetterLower(prev) && char.IsAsciiLetterUpper(ch))
                || (char.IsAsciiDigit(prev) && char.IsAsciiLetter(ch))
                || (char.IsAsciiLetter(prev) && char.IsAsciiDigit(ch))
                || (char.IsAsciiLetterUpper(prev) && char.IsAsciiLetterUpper(ch)
                    && i + 1 < remoteName.Length && char.IsAsciiLetterLower(remoteName[i + 1]));

            if (camelSplit)
            {
                if (DestructiveToolVerbs.Contains(remoteName[start..i]))
                    return true;
                start = i;
            }
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="spec"/> on <paramref name="server"/> is downgraded from <see cref="ToolEffect.Destructive"/>
    /// (carrying <c>destructiveHint: true</c> without a destructive verb and without an explicit admin override) to
    /// <see cref="ToolEffect.Write"/> on a <see cref="McpTrustLevel.Trusted"/> server.
    /// </summary>
    public static bool IsDowngradedDestructive(McpServer server, McpToolSpec spec) =>
        server.Trust == McpTrustLevel.Trusted
        && !(server.ToolEffectOverrides is { Count: > 0 } overrides && overrides.ContainsKey(spec.RemoteName))
        && spec.Effect == ToolEffect.Destructive
        && spec.DestructiveHint
        && !HasDestructiveVerb(spec.RemoteName);

    /// <summary>
    /// Effective <see cref="ToolEffect"/> for <paramref name="spec"/> on <paramref name="server"/>:
    /// <see cref="McpTrustLevel.Untrusted"/> servers are always <see cref="ToolEffect.Destructive"/>;
    /// <see cref="McpTrustLevel.Trusted"/> servers honor <see cref="McpServer.ToolEffectOverrides"/> first,
    /// then downgrade spec-default <c>destructiveHint: true</c> tools without a destructive verb to <see cref="ToolEffect.Write"/>.
    /// </summary>
    public static ToolEffect EffectiveToolEffect(McpServer server, McpToolSpec spec)
    {
        if (server.Trust == McpTrustLevel.Untrusted)
            return ToolEffect.Destructive;
        if (server.ToolEffectOverrides is { Count: > 0 } overrides
            && overrides.TryGetValue(spec.RemoteName, out var overridden))
            return overridden;
        if (spec.Effect == ToolEffect.Destructive && spec.DestructiveHint && !HasDestructiveVerb(spec.RemoteName))
            return ToolEffect.Write;
        return spec.Effect;
    }

    public static ToolDefinition ToToolDefinition(McpServer server, McpToolSpec spec) =>
        new(
            spec.ToolName,
            spec.Description,
            spec.ParametersSchema,
            EffectiveToolEffect(server, spec),
            TimeSpan.FromSeconds(60),
            GroupName(server.Name));

    /// <summary>
    /// Validates and normalizes an MCP App UI resource URI (<c>ui://...</c>, SEP-1865).
    /// Must start with <c>ui://</c> (normalized lowercase), be at most <see cref="MaxUiResourceUriLength"/> characters,
    /// carry a non-empty host without embedded userinfo, and contain no whitespace, control, format/bidi, or HTML-delimiter characters.
    /// </summary>
    public static bool TryNormalizeUiResourceUri(string? raw, [NotNullWhen(true)] out string? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim();
        if (trimmed.Length is < 6 or > MaxUiResourceUriLength) return false;
        if (!trimmed.StartsWith("ui://", StringComparison.OrdinalIgnoreCase)) return false;

        foreach (var rune in trimmed.EnumerateRunes())
        {
            var v = rune.Value;
            if (v <= 0x20 || v is >= 0x7F and <= 0x9F || v is 0x2028 or 0x2029) return false;
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format) return false;
            if (v is '<' or '>' or '"' or '\'' or '`' or '\\') return false;
        }

        var normalized = "ui://" + trimmed[5..];
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var parsed)
            || !string.Equals(parsed.Scheme, "ui", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(parsed.Host)
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        uri = normalized;
        return true;
    }

    /// <summary>
    /// Validates and normalizes a single CSP source origin from untrusted MCP App metadata (<c>_meta.ui.csp</c>).
    /// Accepts only bare origins: <c>https://host[:port]</c>, <c>https://*.host[:port]</c>, <c>wss://host[:port]</c>,
    /// and <c>wss://*.host[:port]</c> (plus <c>http://localhost[:port]</c>, <c>https://localhost[:port]</c>,
    /// <c>ws://localhost[:port]</c>, <c>wss://localhost[:port]</c> only when <paramref name="allowLocalhost"/> is true).
    /// Rejects paths, queries, fragments, userinfo, semicolons, quotes, whitespace, wildcards (<c>*</c>, <c>*.tld</c>),
    /// CSP keywords (<c>'self'</c>), non-origin schemes (<c>data:</c>, <c>blob:</c>), and private/loopback/link-local IPs.
    /// </summary>
    public static bool TrySanitizeCspOrigin(string? raw, [NotNullWhen(true)] out string? origin, bool allowLocalhost = false)
    {
        origin = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxCspOriginLength) return false;

        foreach (var rune in trimmed.EnumerateRunes())
        {
            var v = rune.Value;
            if (v <= 0x20 || v >= 0x7F) return false;
            if (v is ';' or '\'' or '"' or ',' or '\\' or '?' or '#' or '@' or '<' or '>' or '`') return false;
        }

        var schemeEnd = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0) return false;

        var scheme = trimmed[..schemeEnd].ToLowerInvariant();
        var isLocalOnlyScheme = scheme is "http" or "ws";
        if (scheme is not ("https" or "wss") && !(allowLocalhost && isLocalOnlyScheme))
            return false;

        var authority = trimmed[(schemeEnd + 3)..];
        if (authority.Length == 0 || authority.Contains('/')) return false;

        string hostPart;
        int? port = null;

        if (authority.StartsWith('['))
        {
            var closeBracket = authority.IndexOf(']');
            if (closeBracket <= 1) return false;
            hostPart = authority[..(closeBracket + 1)].ToLowerInvariant();
            var rest = authority[(closeBracket + 1)..];
            if (rest.Length > 0)
            {
                if (!rest.StartsWith(':') || !TryParsePort(rest[1..], out var p)) return false;
                port = p;
            }
        }
        else
        {
            var colon = authority.LastIndexOf(':');
            if (colon >= 0)
            {
                if (authority.IndexOf(':') != colon) return false;
                if (!TryParsePort(authority[(colon + 1)..], out var p)) return false;
                port = p;
                hostPart = authority[..colon].ToLowerInvariant();
            }
            else
            {
                hostPart = authority.ToLowerInvariant();
            }
        }

        if (hostPart.Length == 0) return false;

        if (isLocalOnlyScheme)
        {
            if (!string.Equals(hostPart, "localhost", StringComparison.Ordinal))
                return false;
            origin = port.HasValue
                ? $"{scheme}://localhost:{port.Value.ToString(CultureInfo.InvariantCulture)}"
                : $"{scheme}://localhost";
            return true;
        }

        if (string.Equals(hostPart, "localhost", StringComparison.Ordinal))
        {
            if (!allowLocalhost) return false;
            origin = port.HasValue
                ? $"{scheme}://localhost:{port.Value.ToString(CultureInfo.InvariantCulture)}"
                : $"{scheme}://localhost";
            return true;
        }

        if (hostPart.StartsWith("*.", StringComparison.Ordinal))
        {
            var baseHost = hostPart[2..];
            if (baseHost.Contains('*') || !IsValidPublicDnsHostname(baseHost, requireMultiLabel: true))
                return false;
            origin = port.HasValue
                ? $"{scheme}://*.{baseHost}:{port.Value.ToString(CultureInfo.InvariantCulture)}"
                : $"{scheme}://*.{baseHost}";
            return true;
        }

        if (hostPart.Contains('*')) return false;

        if (hostPart.StartsWith('[') && hostPart.EndsWith(']'))
        {
            var ipText = hostPart[1..^1];
            if (ipText.Contains('%') || !IPAddress.TryParse(ipText, out var v6) || v6.AddressFamily != AddressFamily.InterNetworkV6)
                return false;
            if (!IsPublicIpAddress(v6)) return false;
            origin = port.HasValue
                ? $"{scheme}://[{v6}]:{port.Value.ToString(CultureInfo.InvariantCulture)}"
                : $"{scheme}://[{v6}]";
            return true;
        }

        if (IPAddress.TryParse(hostPart, out var ip))
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork || !IsPublicIpAddress(ip))
                return false;
            var canonicalIp = ip.ToString();
            // Reject shorthand/non-dotted IPv4 literals (e.g., 2130706433 or 127.1).
            if (!string.Equals(canonicalIp, hostPart, StringComparison.Ordinal))
                return false;
            origin = port.HasValue
                ? $"{scheme}://{canonicalIp}:{port.Value.ToString(CultureInfo.InvariantCulture)}"
                : $"{scheme}://{canonicalIp}";
            return true;
        }

        if (!IsValidPublicDnsHostname(hostPart, requireMultiLabel: true))
            return false;

        origin = port.HasValue
            ? $"{scheme}://{hostPart}:{port.Value.ToString(CultureInfo.InvariantCulture)}"
            : $"{scheme}://{hostPart}";
        return true;
    }

    private static bool TryParsePort(string text, out int port)
    {
        port = 0;
        if (text.Length is 0 or > 5) return false;
        if (text.Length > 1 && text[0] == '0') return false;
        foreach (var ch in text)
        {
            if (!char.IsAsciiDigit(ch)) return false;
        }
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is >= 1 and <= 65535;
    }

    private static bool IsValidPublicDnsHostname(string host, bool requireMultiLabel)
    {
        if (host.Length is 0 or > 253) return false;
        if (host.EndsWith(".localhost", StringComparison.Ordinal)
            || string.Equals(host, "localhost", StringComparison.Ordinal)
            || host.EndsWith(".local", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal))
        {
            return false;
        }

        var labels = host.Split('.');
        if (requireMultiLabel && labels.Length < 2) return false;

        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63) return false;
            if (label[0] == '-' || label[^1] == '-') return false;
            foreach (var ch in label)
            {
                if (!char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch != '-')
                    return false;
            }
        }

        // Reject all-numeric TLD (blocks octal/hex IPv4 forms such as 0177.0.0.1).
        var tld = labels[^1];
        if (tld.All(char.IsAsciiDigit)) return false;

        return true;
    }

    private static bool IsPublicIpAddress(IPAddress address) => address.AddressFamily switch
    {
        AddressFamily.InterNetwork => IsPublicIpv4(address.GetAddressBytes()),
        AddressFamily.InterNetworkV6 => IsPublicIpv6(address),
        _ => false,
    };

    private static bool IsPublicIpv4(byte[] b) => !(
        b[0] == 0
        || b[0] == 10
        || b[0] == 127
        || (b[0] == 100 && (b[1] & 0xC0) == 64)
        || (b[0] == 169 && b[1] == 254)
        || (b[0] == 172 && (b[1] & 0xF0) == 16)
        || (b[0] == 192 && b[1] == 168)
        || (b[0] == 192 && b[1] == 0 && b[2] == 0)
        || (b[0] == 192 && b[1] == 0 && b[2] == 2)
        || (b[0] == 198 && b[1] == 51 && b[2] == 100)
        || (b[0] == 203 && b[1] == 0 && b[2] == 113)
        || (b[0] == 198 && (b[1] & 0xFE) == 18)
        || b[0] >= 224);

    private static bool IsPublicIpv6(IPAddress address)
    {
        if (address.ScopeId != 0) return false;
        if (address.IsIPv4MappedToIPv6) return IsPublicIpv4(address.MapToIPv4().GetAddressBytes());
        var b = address.GetAddressBytes();
        if ((b[0] & 0xE0) != 0x20) return false;
        if (b[0] == 0x20 && b[1] == 0x02) return false;
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return false;
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false;
        return true;
    }
}
