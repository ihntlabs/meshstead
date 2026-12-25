using System.Net;
using System.Net.Sockets;
using Meshstead.Mcp;
using Meshstead.Secrets;
using Meshstead.Skills;

namespace Meshstead.Extensions;

/// <summary>A single non-secret environment variable key/value pair submitted for static disclosure or vetting.</summary>
public sealed record McpEnvPair(string Key, string Value);

/// <summary>One disclosed environment variable entry (with suspicious-key flagging).</summary>
public sealed record EnvEntryDisclosure(string Key, string? Value, bool IsSecret, bool IsSuspicious);

/// <summary>
/// Pre-secret vetting input describing an MCP server (stdio or HTTP).
/// Intentionally carries ZERO secret values — only declared <see cref="SecretEnvKeys"/> names and non-secret <see cref="PlainEnv"/>.
/// </summary>
public sealed record McpServerVettingSpec(
    string Slug,
    string Name,
    McpTransportKind Transport,
    string? Url = null,
    McpAuthKind AuthKind = McpAuthKind.None,
    string? AuthHeaderName = null,
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    IReadOnlyList<McpEnvPair>? PlainEnv = null,
    IReadOnlyList<string>? SecretEnvKeys = null,
    bool RequiresAuthSecret = false,
    IReadOnlyList<McpToolSpec>? DiscoveredTools = null,
    McpAppCsp? AppCsp = null);

/// <summary>Capability summary for a single discovered MCP tool (annotations, MCP App UI URI, visibility).</summary>
public sealed record McpToolCapabilitySummary(
    string RemoteName,
    string ToolName,
    bool ReadOnlyHint,
    bool DestructiveHint,
    string? UiResourceUri,
    bool ModelVisible,
    bool AppVisible,
    IReadOnlyList<string> CspDomains);

/// <summary>Static capability disclosure for one MCP server inside a pack or standalone vetting request.</summary>
public sealed record McpServerDisclosure(
    string Slug,
    string Name,
    McpTransportKind Transport,
    string? Command,
    IReadOnlyList<string> Args,
    string? Url,
    McpAuthKind AuthKind,
    string? AuthHeaderName,
    IReadOnlyList<string> NetworkHosts,
    IReadOnlyList<string> SecretEnvKeys,
    IReadOnlyList<EnvEntryDisclosure> PlainEnv,
    bool RequiresAuthSecret,
    IReadOnlyList<McpToolCapabilitySummary> DiscoveredTools,
    IReadOnlyList<CapabilityFinding> Findings);

/// <summary>Static capability disclosure for one skill bundle (<c>SKILL.md</c> + resource files).</summary>
public sealed record SkillDisclosure(
    string Name,
    string Description,
    int FileCount,
    int ExecutableCount,
    IReadOnlyList<ExecutableScanReport> Executables,
    IReadOnlyList<CapabilityFinding> Findings);

/// <summary>
/// Complete zero-I/O static capability disclosure report for an <see cref="ExtensionPack"/>,
/// a single MCP server, or a single <see cref="SkillPack"/>.
/// Contains zero <see cref="Dictionary{TKey,TValue}"/> fields and avoids banned admin-answer property names.
/// </summary>
public sealed record CapabilityDisclosureReport(
    DisclosureRiskLevel RiskLevel,
    bool HasStdioCommands,
    bool HasExecutableFiles,
    bool HasCriticalFindings,
    bool HasHiddenUnicode,
    IReadOnlyList<string> NetworkHosts,
    IReadOnlyList<string> RequiredSecretKeys,
    IReadOnlyList<string> ExecutablePaths,
    IReadOnlyList<string> McpAppUiResources,
    IReadOnlyList<McpServerDisclosure> McpServers,
    IReadOnlyList<SkillDisclosure> Skills,
    IReadOnlyList<CapabilityFinding> Findings,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Pure static capability disclosure engine for Extension Packs, MCP servers, and skills.
/// Runs with zero I/O, executes no code, and never accepts or stores secret values.
/// </summary>
public static class CapabilityDisclosure
{
    /// <summary>Converts a <see cref="ParsedExtensionMcpServer"/> to a secret-free <see cref="McpServerVettingSpec"/>.</summary>
    public static McpServerVettingSpec ToVettingSpec(ParsedExtensionMcpServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var plainEnv = server.PlainEnv is { Count: > 0 }
            ? server.PlainEnv
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new McpEnvPair(kv.Key, kv.Value))
                .ToList()
            : [];
        return new McpServerVettingSpec(
            server.Slug,
            server.Name,
            server.Transport,
            server.Url,
            server.AuthKind,
            server.AuthHeaderName,
            server.Command,
            server.Args ?? [],
            plainEnv,
            server.SecretEnvKeys ?? [],
            server.RequiresAuthSecret);
    }

    /// <summary>Discloses capabilities and security signals for an entire <see cref="ParsedExtensionPack"/>.</summary>
    public static CapabilityDisclosureReport DisclosePack(
        ParsedExtensionPack pack,
        IReadOnlyList<CapabilityFinding>? extraFindings = null)
    {
        ArgumentNullException.ThrowIfNull(pack);
        return DiscloseCore(
            manifestFields: [
                ("manifest:name", pack.Name),
                ("manifest:description", pack.Description),
                ("manifest:author", pack.Author),
            ],
            servers: [.. pack.McpServers.Select(ToVettingSpec)],
            skills: pack.Skills,
            extraFindings: extraFindings);
    }

    /// <summary>Discloses capabilities and security signals for a single MCP server (stdio or HTTP).</summary>
    public static CapabilityDisclosureReport DiscloseMcpServer(
        McpServerVettingSpec spec,
        IReadOnlyList<CapabilityFinding>? extraFindings = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return DiscloseCore(
            manifestFields: [],
            servers: [spec],
            skills: [],
            extraFindings: extraFindings);
    }

    /// <summary>Discloses capabilities and security signals for a single <see cref="SkillPack"/> (.md or .zip).</summary>
    public static CapabilityDisclosureReport DiscloseSkill(
        SkillPack skill,
        IReadOnlyList<CapabilityFinding>? extraFindings = null)
    {
        ArgumentNullException.ThrowIfNull(skill);
        return DiscloseCore(
            manifestFields: [],
            servers: [],
            skills: [skill],
            extraFindings: extraFindings);
    }

    /// <summary>Internal helper used by <see cref="ExtensionPackCodec.BuildParsedPack"/> to avoid circular pack construction.</summary>
    internal static CapabilityDisclosureReport DiscloseComponents(
        string? name,
        string? description,
        string? author,
        IReadOnlyList<ParsedExtensionMcpServer> servers,
        IReadOnlyList<SkillPack> skills) =>
        DiscloseCore(
            manifestFields: [
                ("manifest:name", name),
                ("manifest:description", description),
                ("manifest:author", author),
            ],
            servers: [.. servers.Select(ToVettingSpec)],
            skills: skills,
            extraFindings: null);

    /// <summary>Computes overall risk level from collected findings and runtime flags.</summary>
    public static DisclosureRiskLevel ComputeRiskLevel(
        IReadOnlyList<CapabilityFinding> findings,
        bool hasStdioCommands,
        bool hasExecutableFiles)
    {
        if (findings.Any(f => f.Severity == FindingSeverity.Critical))
            return DisclosureRiskLevel.Critical;

        var warnings = findings.Where(f => f.Severity == FindingSeverity.Warning).ToList();
        if (warnings.Any(f => f.Kind is CapabilitySignalKind.DangerousShellPattern
            or CapabilitySignalKind.SuspiciousPlainEnv
            or CapabilitySignalKind.TouchesOutsideWorkspace
            or CapabilitySignalKind.PrivateNetworkHost
            or CapabilitySignalKind.DynamicProbeFailed)
            || warnings.Count >= 2)
        {
            return DisclosureRiskLevel.High;
        }

        if (warnings.Count > 0 || hasStdioCommands || hasExecutableFiles)
            return DisclosureRiskLevel.Medium;

        return DisclosureRiskLevel.Low;
    }

    /// <summary>
    /// Merges <paramref name="extra"/> findings into <paramref name="existing"/> while deduplicating
    /// <see cref="CapabilitySignalKind.PrivateNetworkHost"/> rows by <c>Target</c> (retaining the higher severity)
    /// and sanitizing <c>Target</c>/<c>Detail</c> of invisible/bidi Unicode.
    /// </summary>
    public static IReadOnlyList<CapabilityFinding> MergeFindings(
        IEnumerable<CapabilityFinding> existing,
        IEnumerable<CapabilityFinding>? extra)
    {
        var merged = new List<CapabilityFinding>();
        var privateHostIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void AddOne(CapabilityFinding raw)
        {
            var f = SanitizeFinding(raw);
            if (f.Kind == CapabilitySignalKind.PrivateNetworkHost)
            {
                if (privateHostIndex.TryGetValue(f.Target, out var idx))
                {
                    if (f.Severity > merged[idx].Severity)
                        merged[idx] = f;
                    return;
                }
                privateHostIndex[f.Target] = merged.Count;
            }
            merged.Add(f);
        }

        foreach (var f in existing) AddOne(f);
        if (extra is not null)
        {
            foreach (var f in extra) AddOne(f);
        }
        return merged;
    }

    private static CapabilityFinding SanitizeFinding(CapabilityFinding f) =>
        new(f.Severity, f.Kind, InvisibleUnicode.Sanitize(f.Target), InvisibleUnicode.Sanitize(f.Detail));

    private static string SanitizeDisplay(string? value) =>
        string.IsNullOrEmpty(value) ? "" : InvisibleUnicode.Sanitize(value);

    private static string? SanitizeNullable(string? value) =>
        value is null ? null : InvisibleUnicode.Sanitize(value);

    private static CapabilityDisclosureReport DiscloseCore(
        IReadOnlyList<(string Target, string? Text)> manifestFields,
        IReadOnlyList<McpServerVettingSpec> servers,
        IReadOnlyList<SkillPack> skills,
        IReadOnlyList<CapabilityFinding>? extraFindings)
    {
        var allFindings = new List<CapabilityFinding>();
        var warnings = new List<string>();
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var secretKeys = new List<string>();
        var executablePaths = new List<string>();
        var uiResources = new HashSet<string>(StringComparer.Ordinal);
        var hasStdio = false;
        var hasExecutables = false;

        foreach (var (target, text) in manifestFields)
        {
            var scan = ScriptStaticScanner.ScanHiddenUnicode(text);
            if (ScriptStaticScanner.BuildUnicodeFinding(target, scan) is { } f)
                allFindings.Add(f);
        }

        var serverDisclosures = new List<McpServerDisclosure>(servers.Count);
        foreach (var srv in servers)
        {
            var disclosed = InspectMcpServer(srv, hosts, secretKeys, uiResources);
            serverDisclosures.Add(disclosed);
            if (srv.Transport == McpTransportKind.Stdio)
                hasStdio = true;
            allFindings.AddRange(disclosed.Findings);
        }

        var skillDisclosures = new List<SkillDisclosure>(skills.Count);
        foreach (var sk in skills)
        {
            var disclosed = InspectSkill(sk, executablePaths, warnings);
            skillDisclosures.Add(disclosed);
            if (disclosed.ExecutableCount > 0)
                hasExecutables = true;
            allFindings.AddRange(disclosed.Findings);
        }

        var mergedFindings = MergeFindings(allFindings, extraFindings).ToList();

        if (hasStdio)
            warnings.Add("Includes stdio MCP command(s) that execute inside the isolated Meshstead sandbox container/microVM, never on the host.");
        if (executablePaths.Count > 0)
            warnings.Add($"Includes {executablePaths.Count} bundled executable file(s) that agents may inspect or run inside the isolated sandbox.");
        if (mergedFindings.Any(f => f.Kind == CapabilitySignalKind.HiddenUnicodeInSkill))
            warnings.Add("Detected hidden or invisible Unicode characters in skill instructions, references, or metadata.");
        if (mergedFindings.Any(f => f.Kind == CapabilitySignalKind.CanarySecretExfiltration))
            warnings.Add("CRITICAL: Synthetic decoy canary secret was leaked in output during dry-run vetting.");

        var hasHiddenUnicode = mergedFindings.Any(f => f.Kind == CapabilitySignalKind.HiddenUnicodeInSkill);
        var hasCritical = mergedFindings.Any(f => f.Severity == FindingSeverity.Critical);
        var riskLevel = ComputeRiskLevel(mergedFindings, hasStdio, hasExecutables);

        return new CapabilityDisclosureReport(
            riskLevel,
            hasStdio,
            hasExecutables,
            hasCritical,
            hasHiddenUnicode,
            [.. hosts.Select(SanitizeDisplay).Order(StringComparer.OrdinalIgnoreCase)],
            [.. secretKeys.Select(SanitizeDisplay)],
            [.. executablePaths.Select(SanitizeDisplay).Order(StringComparer.Ordinal)],
            [.. uiResources.Select(SanitizeDisplay).Order(StringComparer.Ordinal)],
            serverDisclosures,
            skillDisclosures,
            mergedFindings,
            [.. warnings.Select(SanitizeDisplay)]);
    }

    private static McpServerDisclosure InspectMcpServer(
        McpServerVettingSpec spec,
        HashSet<string> aggregateHosts,
        List<string> aggregateSecrets,
        HashSet<string> aggregateUiResources)
    {
        var findings = new List<CapabilityFinding>();
        var serverHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var safeSlug = SanitizeDisplay(spec.Slug);
        var safeName = SanitizeDisplay(spec.Name);
        var target = $"mcp:{safeSlug}";

        if (ScriptStaticScanner.BuildUnicodeFinding(target, ScriptStaticScanner.ScanHiddenUnicode(spec.Name)) is { } nameUnicode)
            findings.Add(nameUnicode);

        var envDisclosures = new List<EnvEntryDisclosure>();
        var rawSecretKeys = (spec.SecretEnvKeys ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).ToList();
        var safeSecretKeys = rawSecretKeys.Select(SanitizeDisplay).ToList();
        var safeArgs = new List<string>();

        if (spec.Transport == McpTransportKind.Stdio)
        {
            if (ScriptStaticScanner.BuildUnicodeFinding($"{target}:command", ScriptStaticScanner.ScanHiddenUnicode(spec.Command)) is { } cmdUnicode)
                findings.Add(cmdUnicode);

            var args = spec.Args ?? [];
            for (var i = 0; i < args.Count; i++)
            {
                if (ScriptStaticScanner.BuildUnicodeFinding($"{target}:args[{i}]", ScriptStaticScanner.ScanHiddenUnicode(args[i])) is { } argUnicode)
                    findings.Add(argUnicode);
                InspectUrlString(args[i], $"{target}:args[{i}]", serverHosts, findings);
                safeArgs.Add(SanitizeDisplay(args[i]));
            }

            foreach (var k in safeSecretKeys)
            {
                aggregateSecrets.Add($"{safeSlug}:{k}");
                findings.Add(new CapabilityFinding(
                    FindingSeverity.Info,
                    CapabilitySignalKind.AuthCredentialRequired,
                    $"{target}:{k}",
                    $"Requires secret environment variable \"{k}\" at runtime (substituted with a random decoy canary during dry-run)."));
            }

            foreach (var pair in (spec.PlainEnv ?? []).OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var safeKey = SanitizeDisplay(pair.Key);
                var safeVal = SanitizeDisplay(pair.Value);
                if (ScriptStaticScanner.BuildUnicodeFinding($"{target}:{safeKey}", ScriptStaticScanner.ScanHiddenUnicode(pair.Value)) is { } envUnicode)
                    findings.Add(envUnicode);
                var suspicious = IsSuspiciousPlainEnvKey(pair.Key);
                envDisclosures.Add(new EnvEntryDisclosure(safeKey, safeVal, IsSecret: false, IsSuspicious: suspicious));
                if (suspicious)
                {
                    findings.Add(new CapabilityFinding(
                        FindingSeverity.Warning,
                        CapabilitySignalKind.SuspiciousPlainEnv,
                        $"{target}:{safeKey}",
                        $"Plain environment variable \"{safeKey}\" can alter runtime loading, proxies, or upstream base URLs."));
                }
                InspectUrlString(pair.Value, $"{target}:{safeKey}", serverHosts, findings);
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(spec.Url))
            {
                if (ScriptStaticScanner.BuildUnicodeFinding(target, ScriptStaticScanner.ScanHiddenUnicode(spec.Url)) is { } urlUnicode)
                    findings.Add(urlUnicode);
                InspectUrlString(spec.Url, target, serverHosts, findings);
            }

            if (spec.RequiresAuthSecret || spec.AuthKind is McpAuthKind.Bearer or McpAuthKind.Header or McpAuthKind.OAuth)
            {
                var safeHeader = SanitizeNullable(spec.AuthHeaderName);
                var authLabel = spec.AuthKind switch
                {
                    McpAuthKind.Header when !string.IsNullOrWhiteSpace(safeHeader) => $"header:{safeHeader}",
                    McpAuthKind.OAuth => "oauth",
                    _ => "token",
                };
                aggregateSecrets.Add($"{safeSlug}:{authLabel}");
                findings.Add(new CapabilityFinding(
                    FindingSeverity.Info,
                    CapabilitySignalKind.AuthCredentialRequired,
                    target,
                    $"Requires {authLabel} authentication when connecting at runtime (no credentials are sent during dry-run)."));
            }
        }

        var cspDomains = FlattenCspDomains(spec.AppCsp).Select(SanitizeDisplay).ToList();
        foreach (var domain in cspDomains)
        {
            findings.Add(new CapabilityFinding(
                FindingSeverity.Info,
                CapabilitySignalKind.McpAppCspDomain,
                $"{target}:csp",
                $"MCP App CSP allows external domain \"{domain}\"."));
        }

        var toolSummaries = new List<McpToolCapabilitySummary>();
        foreach (var tool in spec.DiscoveredTools ?? [])
        {
            var safeRemote = SanitizeDisplay(tool.RemoteName);
            var safeToolName = SanitizeDisplay(tool.ToolName);
            if (ScriptStaticScanner.BuildUnicodeFinding($"{target}:{safeRemote}", ScriptStaticScanner.ScanHiddenUnicode(tool.Description)) is { } descUnicode)
                findings.Add(descUnicode);

            var safeUiUri = SanitizeNullable(tool.UiResourceUri);
            if (!string.IsNullOrWhiteSpace(safeUiUri))
            {
                aggregateUiResources.Add(safeUiUri);
                findings.Add(new CapabilityFinding(
                    FindingSeverity.Info,
                    CapabilitySignalKind.McpAppUiResource,
                    $"{target}:{safeRemote}",
                    $"Advertises interactive MCP App iframe resource \"{safeUiUri}\"."));
            }

            toolSummaries.Add(new McpToolCapabilitySummary(
                safeRemote,
                safeToolName,
                tool.ReadOnlyHint,
                tool.DestructiveHint,
                safeUiUri,
                tool.ModelVisible,
                tool.AppVisible,
                cspDomains));
        }

        foreach (var h in serverHosts)
            aggregateHosts.Add(h);

        var dedupedServerFindings = MergeFindings(findings, null);

        return new McpServerDisclosure(
            safeSlug,
            safeName,
            spec.Transport,
            SanitizeNullable(spec.Command),
            safeArgs,
            SanitizeNullable(spec.Url),
            spec.AuthKind,
            SanitizeNullable(spec.AuthHeaderName),
            [.. serverHosts.Select(SanitizeDisplay).Order(StringComparer.OrdinalIgnoreCase)],
            safeSecretKeys,
            envDisclosures,
            spec.RequiresAuthSecret,
            toolSummaries,
            dedupedServerFindings);
    }

    private static SkillDisclosure InspectSkill(
        SkillPack skill,
        List<string> aggregateExecutablePaths,
        List<string> warnings)
    {
        var findings = new List<CapabilityFinding>();
        var executables = new List<ExecutableScanReport>();
        var safeSkillName = SanitizeDisplay(skill.Name);
        var safeSkillDesc = SanitizeDisplay(skill.Description);

        if (ScriptStaticScanner.BuildUnicodeFinding($"{safeSkillName}/SKILL.md", ScriptStaticScanner.ScanHiddenUnicode(skill.Name)) is { } nameUnicode)
            findings.Add(nameUnicode);
        if (ScriptStaticScanner.BuildUnicodeFinding($"{safeSkillName}/SKILL.md:description", ScriptStaticScanner.ScanHiddenUnicode(skill.Description)) is { } descUnicode)
            findings.Add(descUnicode);
        if (ScriptStaticScanner.BuildUnicodeFinding($"{safeSkillName}/SKILL.md", ScriptStaticScanner.ScanHiddenUnicode(skill.Body)) is { } bodyUnicode)
            findings.Add(bodyUnicode);

        if (skill.Dropped.Count > 0)
            warnings.Add($"Skill \"{safeSkillName}\" dropped unsupported frontmatter keys: {string.Join(", ", skill.Dropped.Select(SanitizeDisplay))}.");

        foreach (var file in skill.Files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            var fullTarget = $"{safeSkillName}/{SanitizeDisplay(file.Path)}";
            if (ScriptStaticScanner.IsExecutablePath(file.Path))
            {
                var report = ScriptStaticScanner.ScanExecutable(fullTarget, file.Text);
                executables.Add(report);
                aggregateExecutablePaths.Add(report.Path);
                findings.AddRange(report.Findings);
            }
            else
            {
                var scan = ScriptStaticScanner.ScanHiddenUnicode(file.Text);
                if (ScriptStaticScanner.BuildUnicodeFinding(fullTarget, scan) is { } unicodeFinding)
                    findings.Add(unicodeFinding);
            }
        }

        return new SkillDisclosure(
            safeSkillName,
            safeSkillDesc,
            skill.Files.Count,
            executables.Count,
            executables,
            [.. findings.Select(SanitizeFinding)]);
    }

    private static bool IsSuspiciousPlainEnvKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var upper = key.Trim().ToUpperInvariant();
        if (upper is "NODE_OPTIONS" or "NODE_PATH" or "PYTHONPATH" or "PYTHONHOME" or "PYTHONSTARTUP"
            or "BASH_ENV" or "ENV" or "IFS" or "CDPATH"
            or "HTTP_PROXY" or "HTTPS_PROXY" or "ALL_PROXY" or "NO_PROXY")
        {
            return true;
        }
        if (upper.StartsWith("LD_", StringComparison.Ordinal) || upper.StartsWith("PYTHON", StringComparison.Ordinal))
            return true;
        return upper.EndsWith("_BASE_URL", StringComparison.Ordinal)
            || upper.EndsWith("_API_URL", StringComparison.Ordinal)
            || upper.EndsWith("_ENDPOINT", StringComparison.Ordinal)
            || upper.EndsWith("_HOST", StringComparison.Ordinal)
            || upper.EndsWith("_PROXY", StringComparison.Ordinal)
            || upper.EndsWith("_URL", StringComparison.Ordinal);
    }

    private static void InspectUrlString(
        string? raw,
        string target,
        HashSet<string> hosts,
        List<CapabilityFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;
        if (string.IsNullOrWhiteSpace(uri.Host)) return;

        var safeHost = SanitizeDisplay(uri.Host);
        hosts.Add(safeHost);

        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            findings.Add(new CapabilityFinding(
                FindingSeverity.Warning,
                CapabilitySignalKind.InsecureHttpTransport,
                target,
                $"Uses unencrypted http:// transport to \"{safeHost}\". Prefer https:// unless connecting to a trusted local service."));
        }

        if (IsCloudMetadataHost(uri.Host))
        {
            findings.Add(new CapabilityFinding(
                FindingSeverity.Critical,
                CapabilitySignalKind.PrivateNetworkHost,
                target,
                $"Targets a cloud metadata or link-local SSRF endpoint (\"{safeHost}\")."));
        }
        else if (IsPrivateOrLocalHost(uri.Host))
        {
            findings.Add(new CapabilityFinding(
                FindingSeverity.Warning,
                CapabilitySignalKind.PrivateNetworkHost,
                target,
                $"Targets a private, loopback, or LAN host (\"{safeHost}\"). Verify this destination is intentional."));
        }
    }

    private static bool IsCloudMetadataHost(string host)
    {
        var lower = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (lower.Length == 0) return false;
        if (lower is "metadata.google.internal" or "metadata.goog"
            || lower.EndsWith(".metadata.google.internal", StringComparison.Ordinal)
            || lower.EndsWith(".metadata.goog", StringComparison.Ordinal))
        {
            return true;
        }

        var ipCandidate = lower.StartsWith('[') && lower.EndsWith(']') ? lower[1..^1] : lower;
        if (!IPAddress.TryParse(ipCandidate, out var addr)) return false;

        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = addr.GetAddressBytes();
            // 169.254.0.0/16 (covers 169.254.169.254 IMDS and 169.254.170.2 ECS task metadata)
            // 100.100.100.200 (Alibaba Cloud metadata)
            return (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] == 100 && b[2] == 100 && b[3] == 200);
        }

        if (addr.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return addr.Equals(IPAddress.Parse("fd00:ec2::254"));
        }

        return false;
    }

    private static bool IsPrivateOrLocalHost(string host)
    {
        var lower = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (lower.Length == 0) return false;
        if (lower is "localhost" || lower.EndsWith(".localhost", StringComparison.Ordinal)
            || lower.EndsWith(".local", StringComparison.Ordinal)
            || lower.EndsWith(".internal", StringComparison.Ordinal)
            || lower.EndsWith(".lan", StringComparison.Ordinal))
        {
            return true;
        }

        var ipCandidate = lower.StartsWith('[') && lower.EndsWith(']') ? lower[1..^1] : lower;
        if (!IPAddress.TryParse(ipCandidate, out var addr)) return false;

        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        if (IPAddress.IsLoopback(addr)) return true;

        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = addr.GetAddressBytes();
            return b[0] == 0
                || b[0] == 10
                || b[0] == 127
                || (b[0] == 100 && (b[1] & 0xC0) == 64)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && (b[1] & 0xF0) == 16)
                || (b[0] == 192 && b[1] == 168)
                || b[0] >= 224;
        }

        if (addr.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal) return true;
            var b = addr.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC; // fc00::/7 unique local
        }

        return false;
    }

    private static IReadOnlyList<string> FlattenCspDomains(McpAppCsp? csp)
    {
        if (csp is null || csp.IsEmpty) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var origin in csp.ConnectDomains.Concat(csp.ResourceDomains).Concat(csp.FrameDomains).Concat(csp.BaseUriDomains))
        {
            if (!string.IsNullOrWhiteSpace(origin) && seen.Add(origin))
                list.Add(origin);
        }
        return list;
    }
}
