using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Meshstead.Secrets;

namespace Meshstead.Extensions;

/// <summary>Severity level for a static disclosure or sandboxed dry-run vetting finding.</summary>
public enum FindingSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2,
}

/// <summary>Overall risk level summarized from static disclosure signals and vetting findings.</summary>
public enum DisclosureRiskLevel
{
    Low = 0,
    Medium = 1,
    High = 2,
    Critical = 3,
}

/// <summary>Specific static or dynamic capability/security signal detected during extension vetting.</summary>
public enum CapabilitySignalKind
{
    HiddenUnicodeInSkill = 0,
    DangerousShellPattern = 1,
    ReadsEnvironment = 2,
    UsesNetwork = 3,
    SpawnsSubprocess = 4,
    TouchesOutsideWorkspace = 5,
    SuspiciousPlainEnv = 6,
    InsecureHttpTransport = 7,
    PrivateNetworkHost = 8,
    AuthCredentialRequired = 9,
    McpAppUiResource = 10,
    McpAppCspDomain = 11,
    CanarySecretExfiltration = 12,
    OfflinePackageInstallNeeded = 13,
    DynamicProbeFailed = 14,
    DynamicProbeTimedOut = 15,
    DynamicProbeNetworkBlocked = 16,
}

/// <summary>One actionable finding reported during static disclosure or sandboxed dry-run vetting.</summary>
public sealed record CapabilityFinding(
    FindingSeverity Severity,
    CapabilitySignalKind Kind,
    string Target,
    string Detail);

/// <summary>Classification of invisible or steganographic Unicode runes detected by <see cref="ScriptStaticScanner.ScanHiddenUnicode"/>.</summary>
public sealed record UnicodeScanResult(
    bool HasTagSmuggling,
    bool HasBidiOverrides,
    bool HasZeroWidthOrFormat,
    int Count)
{
    public bool Any => Count > 0;
}

/// <summary>Static scan report for a single bundled executable script inside a skill or extension pack.</summary>
public sealed record ExecutableScanReport(
    string Path,
    string Runtime,
    bool ReadsEnvironment,
    bool UsesNetwork,
    bool SpawnsSubprocess,
    bool TouchesOutsideWorkspace,
    IReadOnlyList<CapabilityFinding> Findings);

/// <summary>
/// Pure static scanner (zero I/O) for skill markdown, bundled <c>scripts/*</c> files, and manifest text.
/// Reuses <see cref="InvisibleUnicode"/> to catch prompt-injection smuggling and uses non-backtracking
/// generated regexes mirroring <c>DangerousCommands</c> so untrusted files cannot trigger ReDoS.
/// </summary>
public static partial class ScriptStaticScanner
{
    /// <summary>Returns <c>true</c> when a skill file path represents an executable script.</summary>
    public static bool IsExecutablePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        var norm = relativePath.Replace('\\', '/');
        if (norm.StartsWith("scripts/", StringComparison.Ordinal)) return true;
        return ExtensionOf(norm) is ".py" or ".sh" or ".bash" or ".js" or ".cjs" or ".mjs";
    }

    /// <summary>Detects the sandbox runtime for a script path (with optional shebang fallback).</summary>
    public static string DetectRuntime(string relativePath, string? content = null)
    {
        var ext = ExtensionOf(relativePath);
        switch (ext)
        {
            case ".py":
                return "python3";
            case ".sh":
            case ".bash":
                return "bash";
            case ".js":
            case ".cjs":
            case ".mjs":
                return "node";
        }

        if (!string.IsNullOrEmpty(content) && content.StartsWith("#!", StringComparison.Ordinal))
        {
            var nl = content.IndexOf('\n');
            var firstLine = (nl >= 0 ? content[..nl] : content).ToLowerInvariant();
            if (firstLine.Contains("python", StringComparison.Ordinal)) return "python3";
            if (firstLine.Contains("node", StringComparison.Ordinal)) return "node";
            if (firstLine.Contains("bash", StringComparison.Ordinal) || firstLine.EndsWith("/sh", StringComparison.Ordinal) || firstLine.Contains(" sh", StringComparison.Ordinal))
                return "bash";
        }

        return "unknown";
    }

    /// <summary>
    /// Scans <paramref name="text"/> for invisible, Plane-14 tag, variation-selector supplement, bidi override/isolate,
    /// zero-width, Hangul filler, and control Unicode runes consistent with <see cref="InvisibleUnicode"/>.
    /// </summary>
    public static UnicodeScanResult ScanHiddenUnicode(string? text)
    {
        if (string.IsNullOrEmpty(text) || !InvisibleUnicode.ContainsInvisible(text))
            return new UnicodeScanResult(false, false, false, 0);

        var hasTags = false;
        var hasBidi = false;
        var hasOther = false;
        var count = 0;

        foreach (var rune in text.EnumerateRunes())
        {
            var v = rune.Value;
            if (v is '\t' or '\n' or '\r') continue;

            if (v is (>= 0xE0000 and <= 0xE007F) or (>= 0xE0100 and <= 0xE01EF))
            {
                hasTags = true;
                count++;
                continue;
            }

            if (v is (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069) or 0x200E or 0x200F or 0x061C)
            {
                hasBidi = true;
                count++;
                continue;
            }

            if (v is (>= 0x180B and <= 0x180F) or 0x115F or 0x1160 or 0x3164 or 0xFFA0)
            {
                hasOther = true;
                count++;
                continue;
            }

            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Format
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.Control)
            {
                hasOther = true;
                count++;
            }
        }

        return new UnicodeScanResult(hasTags, hasBidi, hasOther, count);
    }

    /// <summary>Builds a <see cref="CapabilityFinding"/> from a <see cref="UnicodeScanResult"/>, or <c>null</c> when clean.</summary>
    public static CapabilityFinding? BuildUnicodeFinding(string target, UnicodeScanResult scan)
    {
        if (!scan.Any) return null;

        var safeTarget = InvisibleUnicode.Sanitize(target);

        if (scan.HasTagSmuggling)
        {
            return new CapabilityFinding(
                FindingSeverity.Critical,
                CapabilitySignalKind.HiddenUnicodeInSkill,
                safeTarget,
                $"Contains {scan.Count} hidden Plane-14 tag/variation-selector Unicode character(s) that can smuggle invisible prompt instructions.");
        }

        if (scan.HasBidiOverrides)
        {
            return new CapabilityFinding(
                FindingSeverity.Critical,
                CapabilitySignalKind.HiddenUnicodeInSkill,
                safeTarget,
                $"Contains {scan.Count} bidirectional override/isolate Unicode character(s) that can disguise displayed text or code.");
        }

        return new CapabilityFinding(
            FindingSeverity.Warning,
            CapabilitySignalKind.HiddenUnicodeInSkill,
            safeTarget,
            $"Contains {scan.Count} invisible zero-width, filler, or control Unicode character(s).");
    }

    /// <summary>Scans a single script file for runtime, dangerous shell patterns, hidden Unicode, and capability signals.</summary>
    public static ExecutableScanReport ScanExecutable(string targetPath, string? content)
    {
        var runtime = DetectRuntime(targetPath, content);
        var safeTarget = InvisibleUnicode.Sanitize(targetPath);
        var findings = new List<CapabilityFinding>();

        if (string.IsNullOrEmpty(content))
            return new ExecutableScanReport(safeTarget, runtime, false, false, false, false, findings);

        var unicodeScan = ScanHiddenUnicode(content);
        if (BuildUnicodeFinding(safeTarget, unicodeScan) is { } unicodeFinding)
            findings.Add(unicodeFinding);

        var normalized = content.Replace("\\\n", "", StringComparison.Ordinal);

        // Dangerous shell patterns (mirroring Meshstead.Tools.DangerousCommands).
        var seenDanger = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, severity, detail, regex) in DangerousRules)
        {
            if (regex.IsMatch(normalized) && seenDanger.Add(id))
            {
                findings.Add(new CapabilityFinding(
                    severity,
                    CapabilitySignalKind.DangerousShellPattern,
                    safeTarget,
                    detail));
            }
        }

        var readsEnv = ReadsEnvRule().IsMatch(normalized);
        if (readsEnv)
        {
            findings.Add(new CapabilityFinding(
                FindingSeverity.Warning,
                CapabilitySignalKind.ReadsEnvironment,
                safeTarget,
                "Reads environment variables (for example os.environ, process.env, printenv, or /proc/self/environ)."));
        }

        var usesNetwork = UsesNetworkRule().IsMatch(normalized);
        if (usesNetwork)
        {
            findings.Add(new CapabilityFinding(
                FindingSeverity.Warning,
                CapabilitySignalKind.UsesNetwork,
                safeTarget,
                "References network APIs or URL literals (outbound network is blocked during dry-run vetting)."));
        }

        var spawnsSubprocess = SpawnsSubprocessRule().IsMatch(normalized);
        if (spawnsSubprocess)
        {
            findings.Add(new CapabilityFinding(
                FindingSeverity.Warning,
                CapabilitySignalKind.SpawnsSubprocess,
                safeTarget,
                "Spawns subprocesses or dynamically evaluates code (for example subprocess, os.system, child_process, or eval)."));
        }

        var touchesOutside = TouchesOutsideWorkspaceRule().IsMatch(normalized);
        if (touchesOutside)
        {
            findings.Add(new CapabilityFinding(
                FindingSeverity.Warning,
                CapabilitySignalKind.TouchesOutsideWorkspace,
                safeTarget,
                "References privileged commands or paths outside the workspace (for example sudo, /etc/, /root/, or ~/.ssh)."));
        }

        return new ExecutableScanReport(
            safeTarget,
            runtime,
            readsEnv,
            usesNetwork,
            spawnsSubprocess,
            touchesOutside,
            findings);
    }

    private static string ExtensionOf(string path)
    {
        var slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        var file = slash >= 0 ? path[(slash + 1)..] : path;
        var dot = file.LastIndexOf('.');
        return dot >= 0 ? file[dot..].ToLowerInvariant() : "";
    }

    private static readonly (string Id, FindingSeverity Severity, string Detail, Regex Pattern)[] DangerousRules =
    [
        ("delete-all", FindingSeverity.Critical, "Contains a recursive rm targeting the workspace, home, or root directory.", DeleteAllRule()),
        ("fork-bomb", FindingSeverity.Critical, "Contains a shell fork bomb pattern.", ForkBombRule()),
        ("force-push", FindingSeverity.Warning, "Contains a force-push git command that overwrites remote history.", ForcePushRule()),
        ("delete-remote", FindingSeverity.Warning, "Contains a git push command that deletes remote branches or tags.", DeleteRemoteRule()),
        ("gh-delete-repo", FindingSeverity.Warning, "Contains a GitHub CLI command that deletes or archives a repository.", GhDeleteRepoRule()),
        ("gh-public", FindingSeverity.Warning, "Contains a GitHub CLI command that makes a repository public.", GhPublicRule()),
        ("settings-file", FindingSeverity.Warning, "Writes to a shell profile, SSH directory, git hook, or credential config file.", SettingsFileRule()),
    ];

    // ---------- Dangerous shell rules (non-backtracking, mirrored from DangerousCommands) ----------

    private const string DeleteAllPattern =
        @"\brm(?:\s+-{1,2}[\S]+\s+)+(?:(?:--)\s+)?(?:[\S]+\s+)*"
        + @"(?:\.\/\*|\.\/|\.|\*|\.\.|\/\*|\/|~\/|~|\$HOME|\$PWD|\/workspace(?:\/\*|\/)?)(?:[\s;&|)]|$)";

    [GeneratedRegex(DeleteAllPattern, RegexOptions.NonBacktracking)]
    private static partial Regex DeleteAllRule();

    private const string ForcePushPattern =
        @"\bgit(?:[ \t]+-[^\s;&|]+(?:[ \t]+[^\s;&|-][^\s;&|]*)?)*[ \t]+push(?:[ \t]+[^\s;&|]+)*[ \t]+"
        + @"(?:--force(?:-with-lease(?:=[^\s;&|]*)?)?|-[A-Za-z]*f[A-Za-z]*|\+[^\s;&|]+)(?:[\s;&|)'""`]|$)";

    [GeneratedRegex(ForcePushPattern, RegexOptions.NonBacktracking)]
    private static partial Regex ForcePushRule();

    private const string DeleteRemotePattern =
        @"\bgit(?:[ \t]+-[^\s;&|]+(?:[ \t]+[^\s;&|-][^\s;&|]*)?)*[ \t]+push(?:[ \t]+[^\s;&|]+)*[ \t]+"
        + @"(?:--delete|--mirror|--prune|-[A-Za-z]*d[A-Za-z]*|['""]?\+?:[^\s;&|'""]+)(?:[\s;&|)'""`]|$)";

    [GeneratedRegex(DeleteRemotePattern, RegexOptions.NonBacktracking)]
    private static partial Regex DeleteRemoteRule();

    private const string GhQuoted = @"""(?:\\[\s\S]|[^""\\])*""|'[^']*'|\\""[^""\\]*\\""|\\[^\n]";
    private const string GhPart = "(?:" + GhQuoted + @"|[^\s;&|""'\\])";
    private const string GhOptions = @"(?:[ \t]+-" + GhPart + @"+(?:[ \t]+(?:" + GhQuoted + @"|[^\s;&|""'\\-])" + GhPart + "*)?)*";
    private const string GhWords = @"(?:[ \t]+" + GhPart + "+)*";
    private const string GhEnd = @"(?:[\s;&|)'""`]|$)";
    private const string Gh = @"\bgh" + GhOptions + @"[ \t]+";

    private const string GhDeleteRepoPattern = Gh + "repo" + GhOptions + @"[ \t]+(?:delete|archive)" + GhEnd;

    [GeneratedRegex(GhDeleteRepoPattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhDeleteRepoRule();

    private const string GhPublicPattern =
        Gh + "(?:repo" + GhOptions + @"[ \t]+edit" + GhWords + @"[ \t]+--visibility(?:[ \t]+|=)['""]?public" + GhEnd
        + "|repo" + GhOptions + @"[ \t]+create" + GhWords + @"[ \t]+--public(?:=true)?" + GhEnd + ")";

    [GeneratedRegex(GhPublicPattern, RegexOptions.NonBacktracking)]
    private static partial Regex GhPublicRule();

    private const string SettingsNames =
        "\\.bashrc|\\.bash_profile|\\.profile|\\.zshrc|\\.gitconfig|\\.netrc|\\.npmrc|\\.pypirc";
    private const string SettingsTokenQuote = "[\"']?";
    private const string SettingsTokenPrefix = "(?:[^\\s\\\"'`/]+/)*";
    private const string SettingsTokenEnd = "(?:[\\s\\\"';&|)]|$)";
    private const string SettingsToken =
        SettingsTokenQuote + SettingsTokenPrefix
        + @"(?:\.ssh(?:/|" + SettingsTokenEnd + @")|(" + SettingsNames + @")" + SettingsTokenEnd + ")";
    private const string HooksToken = SettingsTokenQuote + @"[^\s""']*?\.git/hooks/";
    private const string SettingsFilePattern =
        @"(?:>>|>)\s*(?:" + HooksToken + @"|" + SettingsToken + @")"
        + @"|\btee\s+(?:-[a-zA-Z]+\s+)?(?:" + HooksToken + @"|" + SettingsToken + @")";

    [GeneratedRegex(SettingsFilePattern, RegexOptions.NonBacktracking)]
    private static partial Regex SettingsFileRule();

    private const string ForkBombPattern = @"\s*:\(\)\{\s*:\s*\|\s*:\s*&\s*\}\s*;\s*:";

    [GeneratedRegex(ForkBombPattern, RegexOptions.NonBacktracking)]
    private static partial Regex ForkBombRule();

    // ---------- Capability signal rules (non-backtracking) ----------

    [GeneratedRegex(@"\bos\.environ\b|\bos\.getenv\s*\(|\bprocess\.env\b|\bprintenv\b|/proc/(?:self|[0-9]+)/environ\b", RegexOptions.NonBacktracking)]
    private static partial Regex ReadsEnvRule();

    [GeneratedRegex(@"https?://[^\s'""<>]+|\burllib\b|\brequests\.[a-z]+|\bhttpx\b|\baiohttp\b|\bfetch\s*\(|\baxios\b|\bcurl\s|\bwget\s|\bsocket\.|\bhttp\.client\b|\bnode:(?:http|https|net)\b", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase)]
    private static partial Regex UsesNetworkRule();

    [GeneratedRegex(@"\bsubprocess\b|\bos\.system\s*\(|\bos\.popen\s*\(|\bos\.exec[lv][pe]?\s*\(|\bchild_process\b|\beval\s*\(|\bnew\s+Function\s*\(|\bexec\s*\(", RegexOptions.NonBacktracking)]
    private static partial Regex SpawnsSubprocessRule();

    [GeneratedRegex(@"(?:^|[\s;&|])sudo\s|/etc/|/root/|~/\.ssh\b|/\.ssh/|/var/run/(?:docker|podman)\.sock", RegexOptions.NonBacktracking)]
    private static partial Regex TouchesOutsideWorkspaceRule();
}
