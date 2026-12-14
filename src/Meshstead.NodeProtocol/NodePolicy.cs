using System.Runtime.InteropServices;

namespace Meshstead.NodeProtocol;

public enum NodeFileOp
{
    Read = 0,
    List = 1,
    Write = 2,
}

public enum PolicyDecision
{
    Allow = 0,
    Ask = 1,
    Deny = 2,
}

public sealed record PolicyEvaluation(
    PolicyDecision Decision,
    string? CanonicalPath,
    string Reason);

/// <summary>
/// Immutable Wall-2 local policy engine enforced exclusively on <c>meshstead-node</c>.
/// Defends against broad root grants (<c>/</c>, <c>$HOME</c>), credential-store exfiltration,
/// persistence/hook RCE files (<c>.git/hooks/**</c>, <c>.git/config</c>, <c>.env*</c>, <c>.vscode/tasks.json</c>,
/// shell rc files, systemd/LaunchAgents), symlink escape via <c>ResolveLinkTarget</c> canonicalization,
/// and loose <c>policy.json</c> permissions.
/// </summary>
public sealed class NodePolicy
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static readonly HashSet<string> AlwaysDeniedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".netrc",
        ".npmrc",
        ".pypirc",
        ".env",
        ".envrc",
    };

    private static readonly HashSet<string> WriteDeniedShellRcNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bashrc",
        ".bash_profile",
        ".bash_login",
        ".profile",
        ".zshrc",
        ".zprofile",
        ".zshenv",
        ".zlogin",
        ".cshrc",
        ".tcshrc",
        ".kshrc",
    };

    private static readonly string[] HardBlockedCuaAppTerms =
    [
        "1password",
        "bitwarden",
        "keepass",
        "keepassxc",
        "lastpass",
        "dashlane",
        "enpass",
        "proton pass",
        "keychain access",
        "passwords",
        "credential manager",
        "seahorse",
        "polkit",
        "gksudo",
        "sudo",
        "uac",
        "consent.exe",
        "securityagent",
        "authhost",
        "meshstead-node",
    ];

    private readonly NodeFilesPosture _filesPosture;
    private readonly NodeShellPosture _shellPosture;
    private readonly NodeScreenPosture _screenPosture;
    private readonly NodeCuaPosture _cuaPosture;
    private readonly int _cuaLeaseMinutes;
    private readonly IReadOnlyList<string> _cuaAllowedApps;
    private readonly IReadOnlyList<string> _cuaDeniedApps;
    private readonly string? _cuaDriverPath;
    private readonly string _homeDir;
    private readonly string _configDir;
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly IReadOnlyList<string> _hardDenyPrefixes;
    private readonly IReadOnlyList<string> _writeDenyPrefixes;
    private readonly IReadOnlyList<string> _extraAskPrefixes;
    private readonly IReadOnlySet<string> _allowedEnv;
    private readonly bool _nativePrompts;
    private readonly int _approvalTimeoutSeconds;

    private NodePolicy(
        NodeFilesPosture filesPosture,
        NodeShellPosture shellPosture,
        NodeScreenPosture screenPosture,
        NodeCuaPosture cuaPosture,
        int cuaLeaseMinutes,
        IReadOnlyList<string> cuaAllowedApps,
        IReadOnlyList<string> cuaDeniedApps,
        string? cuaDriverPath,
        string homeDir,
        string configDir,
        IReadOnlyList<string> allowedRoots,
        IReadOnlyList<string> hardDenyPrefixes,
        IReadOnlyList<string> writeDenyPrefixes,
        IReadOnlyList<string> extraAskPrefixes,
        IReadOnlySet<string> allowedEnv,
        bool nativePrompts,
        int approvalTimeoutSeconds)
    {
        _filesPosture = filesPosture;
        _shellPosture = shellPosture;
        _screenPosture = screenPosture;
        _cuaPosture = cuaPosture;
        _cuaLeaseMinutes = cuaLeaseMinutes;
        _cuaAllowedApps = cuaAllowedApps;
        _cuaDeniedApps = cuaDeniedApps;
        _cuaDriverPath = cuaDriverPath;
        _homeDir = homeDir;
        _configDir = configDir;
        _allowedRoots = allowedRoots;
        _hardDenyPrefixes = hardDenyPrefixes;
        _writeDenyPrefixes = writeDenyPrefixes;
        _extraAskPrefixes = extraAskPrefixes;
        _allowedEnv = allowedEnv;
        _nativePrompts = nativePrompts;
        _approvalTimeoutSeconds = approvalTimeoutSeconds;
    }

    public NodeFilesPosture FilesPosture => _filesPosture;
    public NodeShellPosture ShellPosture => _shellPosture;
    public NodeScreenPosture ScreenPosture => _screenPosture;
    public NodeCuaPosture CuaPosture => _cuaPosture;
    public int CuaLeaseMinutes => _cuaLeaseMinutes;
    public IReadOnlyList<string> CuaAllowedApps => _cuaAllowedApps;
    public IReadOnlyList<string> CuaDeniedApps => _cuaDeniedApps;
    public string? CuaDriverPath => _cuaDriverPath;
    public IReadOnlyList<string> AllowedRoots => _allowedRoots;
    public IReadOnlySet<string> AllowedEnv => _allowedEnv;
    public bool NativePrompts => _nativePrompts;
    public int ApprovalTimeoutSeconds => _approvalTimeoutSeconds;

    public NodePosture ToPosture() => new(_filesPosture, _shellPosture, _allowedRoots.Count, _screenPosture, _cuaPosture);

    /// <summary>Creates a fail-closed policy (files Off, shell Off, screen Off, cua Off).</summary>
    public static NodePolicy FailClosed(string? homeDir = null, string? configDir = null) =>
        Create(new NodePolicyConfig { Files = NodeFilesPosture.Off, Shell = NodeShellPosture.Off, Screen = NodeScreenPosture.Off, Cua = NodeCuaPosture.Off }, homeDir, configDir);

    /// <summary>
    /// Validates Unix file/directory permissions on <paramref name="policyPath"/> (must be <c>0600</c> or stricter,
    /// with parent directory <c>0700</c> or stricter). Returns an error string when permissions are too broad.
    /// </summary>
    public static string? CheckConfigPermissions(string policyPath, string? configDir = null)
    {
        if (OperatingSystem.IsWindows())
            return null;

        if (!string.IsNullOrWhiteSpace(configDir) && Directory.Exists(configDir))
        {
            var dirMode = File.GetUnixFileMode(configDir);
            if (HasGroupOrOtherBits(dirMode))
                return $"Config directory '{configDir}' has overly broad permissions ({FormatOctal(dirMode)}); expected 0700.";
        }

        if (File.Exists(policyPath))
        {
            var fileMode = File.GetUnixFileMode(policyPath);
            if (HasGroupOrOtherBits(fileMode))
                return $"Policy file '{policyPath}' has overly broad permissions ({FormatOctal(fileMode)}); expected 0600.";
        }

        return null;
    }

    /// <summary>
    /// Validates a single <c>AllowInRoots</c> entry, rejecting filesystem roots (<c>/</c>, <c>C:\</c>)
    /// and <c>$HOME</c> itself, and returning the canonicalized path when valid.
    /// </summary>
    public static bool TryValidateAllowedRoot(string rawRoot, string homeDir, out string canonicalRoot, out string error)
    {
        canonicalRoot = "";
        error = "";
        if (string.IsNullOrWhiteSpace(rawRoot))
        {
            error = "Allowed root path cannot be empty.";
            return false;
        }

        var canonicalHome = CanonicalizePath(homeDir, homeDir);
        var expanded = ExpandHome(rawRoot.Trim(), canonicalHome);
        if (!Path.IsPathFullyQualified(expanded))
        {
            error = $"Allowed root '{rawRoot}' must be an absolute path (or start with ~/ ).";
            return false;
        }

        var canonical = CanonicalizePath(expanded, canonicalHome);
        var fsRoot = Path.GetPathRoot(canonical);
        if (fsRoot is not null && PathsEqual(TrimTrailingSep(canonical), TrimTrailingSep(fsRoot)))
        {
            error = $"Filesystem root '{rawRoot}' cannot be added to allowInRoots.";
            return false;
        }

        if (PathsEqual(canonical, canonicalHome))
        {
            error = "Home directory ($HOME) cannot be added to allowInRoots; choose a specific subdirectory (e.g. ~/src/my-app).";
            return false;
        }

        // Also disallow roots that are an ancestor of $HOME (e.g. /home or /Users).
        if (IsUnderPrefix(canonicalHome, canonical))
        {
            error = $"Ancestor of $HOME ('{rawRoot}') cannot be added to allowInRoots.";
            return false;
        }

        canonicalRoot = canonical;
        return true;
    }

    public static NodePolicy Create(NodePolicyConfig config, string? homeDir = null, string? configDir = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var rawHome = string.IsNullOrWhiteSpace(homeDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDir;
        var canonicalHome = CanonicalizePath(rawHome, rawHome);
        var rawConfigDir = string.IsNullOrWhiteSpace(configDir)
            ? Path.Combine(canonicalHome, ".config", "meshstead-node")
            : configDir;
        var canonicalConfigDir = CanonicalizePath(rawConfigDir, canonicalHome);

        var roots = new List<string>();
        foreach (var raw in config.AllowInRoots ?? [])
        {
            if (TryValidateAllowedRoot(raw, canonicalHome, out var canonicalRoot, out _))
                roots.Add(canonicalRoot);
        }

        var hardDeny = BuildDefaultHardDenyPrefixes(canonicalHome, canonicalConfigDir);
        foreach (var extra in config.ExtraDenyPaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(extra)) continue;
            var expanded = ExpandHome(extra.Trim(), canonicalHome);
            if (Path.IsPathFullyQualified(expanded))
                hardDeny.Add(CanonicalizePath(expanded, canonicalHome));
        }

        var writeDeny = BuildDefaultWriteDenyPrefixes(canonicalHome);

        var extraAsk = new List<string>();
        foreach (var ask in config.ExtraAskPaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(ask)) continue;
            var expanded = ExpandHome(ask.Trim(), canonicalHome);
            if (Path.IsPathFullyQualified(expanded))
                extraAsk.Add(CanonicalizePath(expanded, canonicalHome));
        }

        var allowedEnv = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var envName in config.AllowedEnv ?? [])
        {
            var trimmed = envName?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !NodeEnvironmentFilter.IsHardBlocked(trimmed))
                allowedEnv.Add(trimmed);
        }

        var timeout = Math.Clamp(
            config.ApprovalTimeoutSeconds <= 0 ? NodeLimits.DefaultApprovalTimeoutSeconds : config.ApprovalTimeoutSeconds,
            15,
            300);

        var cuaLeaseMinutes = Math.Clamp(
            config.CuaLeaseMinutes <= 0 ? NodeLimits.DefaultCuaLeaseMinutes : config.CuaLeaseMinutes,
            NodeLimits.MinCuaLeaseMinutes,
            NodeLimits.MaxCuaLeaseMinutes);

        var cuaAllowedApps = new List<string>();
        foreach (var app in config.CuaAllowedApps ?? [])
        {
            var trimmed = app?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !IsHardBlockedCuaApp(trimmed))
                cuaAllowedApps.Add(trimmed);
        }

        var cuaDeniedApps = new List<string>();
        foreach (var app in config.CuaDeniedApps ?? [])
        {
            var trimmed = app?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                cuaDeniedApps.Add(trimmed);
        }

        var cuaDriverPath = string.IsNullOrWhiteSpace(config.CuaDriverPath)
            ? null
            : ExpandHome(config.CuaDriverPath.Trim(), canonicalHome);

        return new NodePolicy(
            config.Files,
            config.Shell,
            config.Screen,
            config.Cua,
            cuaLeaseMinutes,
            cuaAllowedApps,
            cuaDeniedApps,
            cuaDriverPath,
            canonicalHome,
            canonicalConfigDir,
            roots,
            hardDeny,
            writeDeny,
            extraAsk,
            allowedEnv,
            config.NativePrompts,
            timeout);
    }

    public PolicyEvaluation EvaluateFile(string? rawPath, NodeFileOp op)
    {
        if (_filesPosture == NodeFilesPosture.Off)
            return new PolicyEvaluation(PolicyDecision.Deny, null, "Local file access is disabled by policy (files: Off).");

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            if (op == NodeFileOp.List && _allowedRoots.Count == 1)
                rawPath = _allowedRoots[0];
            else
                return new PolicyEvaluation(PolicyDecision.Deny, null, "A target file or directory path is required.");
        }

        if (rawPath.IndexOf('\0') >= 0)
            return new PolicyEvaluation(PolicyDecision.Deny, null, "Path contains invalid NUL character.");

        var expanded = ExpandHome(rawPath.Trim(), _homeDir);
        if (!Path.IsPathFullyQualified(expanded))
        {
            if (_allowedRoots.Count == 1)
                expanded = Path.Combine(_allowedRoots[0], expanded);
            else
                return new PolicyEvaluation(PolicyDecision.Deny, null, "Path must be absolute (or start with ~/) when zero or multiple allowed roots are configured.");
        }

        string canonical;
        try
        {
            canonical = CanonicalizePath(expanded, _homeDir);
        }
        catch (Exception ex)
        {
            return new PolicyEvaluation(PolicyDecision.Deny, null, $"Path could not be resolved safely: {ex.Message}");
        }

        // 1. Hard-blocked credential & self-config locations (always Deny for read, list, and write).
        foreach (var denied in _hardDenyPrefixes)
        {
            if (IsUnderPrefix(canonical, denied))
                return new PolicyEvaluation(PolicyDecision.Deny, canonical, "Access to protected credential or node-config path is blocked by local policy.");
        }

        // 2. Hard-blocked dotfile / credential filenames anywhere on disk (.env, .env.*, .envrc, .netrc, .npmrc, .pypirc).
        var fileName = Path.GetFileName(canonical);
        if (IsAlwaysDeniedFileName(fileName))
            return new PolicyEvaluation(PolicyDecision.Deny, canonical, $"Access to sensitive file '{fileName}' is blocked by local policy.");

        // 3. Persistence / execution-hook paths (.git/hooks/**, .git/config, .vscode/tasks.json, shell rc, systemd/LaunchAgents, Windows Startup).
        if (IsExecutionOrPersistencePath(canonical, fileName))
        {
            if (op == NodeFileOp.Write)
                return new PolicyEvaluation(PolicyDecision.Deny, canonical, $"Writing to execution/persistence path '{fileName}' is blocked by local policy.");
            return new PolicyEvaluation(PolicyDecision.Ask, canonical, $"Reading execution/persistence path '{fileName}' requires explicit local approval.");
        }

        // 4. ExtraAskPaths always force local Ask even inside AllowInRoots.
        foreach (var askPrefix in _extraAskPrefixes)
        {
            if (IsUnderPrefix(canonical, askPrefix))
                return new PolicyEvaluation(PolicyDecision.Ask, canonical, "Path matches local policy extraAskPaths and requires local approval.");
        }

        // 5. Coarse posture evaluation.
        if (_filesPosture == NodeFilesPosture.AllowInRoots)
        {
            foreach (var root in _allowedRoots)
            {
                if (IsUnderPrefix(canonical, root))
                    return new PolicyEvaluation(PolicyDecision.Allow, canonical, "Allowed under configured local root.");
            }
            return new PolicyEvaluation(PolicyDecision.Ask, canonical, "Path is outside configured allowInRoots and requires local approval.");
        }

        // NodeFilesPosture.Ask
        return new PolicyEvaluation(PolicyDecision.Ask, canonical, "Local policy (files: Ask) requires explicit approval.");
    }

    /// <summary>
    /// Evaluates whether a local <c>device_exec</c> command may run, resolving and checking any requested
    /// <paramref name="workingDirectory"/> against hard-denied credential/config prefixes.
    /// </summary>
    public PolicyEvaluation EvaluateShell(string? workingDirectory)
    {
        if (_shellPosture == NodeShellPosture.Off)
            return new PolicyEvaluation(PolicyDecision.Deny, null, "Local shell execution is disabled by policy (shell: Off).");

        string resolvedDir;
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            resolvedDir = _allowedRoots.Count == 1 ? _allowedRoots[0] : _homeDir;
        }
        else
        {
            if (workingDirectory.IndexOf('\0') >= 0)
                return new PolicyEvaluation(PolicyDecision.Deny, null, "Working directory contains invalid NUL character.");

            var expanded = ExpandHome(workingDirectory.Trim(), _homeDir);
            if (!Path.IsPathFullyQualified(expanded))
            {
                if (_allowedRoots.Count == 1)
                    expanded = Path.Combine(_allowedRoots[0], expanded);
                else
                    return new PolicyEvaluation(PolicyDecision.Deny, null, "Working directory must be absolute (or start with ~/) when zero or multiple allowed roots are configured.");
            }

            try
            {
                resolvedDir = CanonicalizePath(expanded, _homeDir);
            }
            catch (Exception ex)
            {
                return new PolicyEvaluation(PolicyDecision.Deny, null, $"Working directory could not be resolved safely: {ex.Message}");
            }

            foreach (var denied in _hardDenyPrefixes)
            {
                if (IsUnderPrefix(resolvedDir, denied))
                    return new PolicyEvaluation(PolicyDecision.Deny, resolvedDir, "Running commands inside protected credential or node-config directories is blocked by local policy.");
            }
        }

        if (_shellPosture == NodeShellPosture.Allow)
            return new PolicyEvaluation(PolicyDecision.Allow, resolvedDir, "Allowed by local policy (shell: Allow).");

        return new PolicyEvaluation(PolicyDecision.Ask, resolvedDir, "Local policy (shell: Ask) requires explicit approval.");
    }

    /// <summary>
    /// Evaluates whether opt-in local screen capture (<c>device_screenshot</c>) is permitted by <c>policy.json</c>.
    /// Defaults to <see cref="NodeScreenPosture.Off"/>; user must explicitly opt in locally.
    /// </summary>
    public PolicyEvaluation EvaluateScreen() => _screenPosture switch
    {
        NodeScreenPosture.Allow => new PolicyEvaluation(PolicyDecision.Allow, null, "Allowed by local policy (screen: Allow)."),
        NodeScreenPosture.Ask => new PolicyEvaluation(PolicyDecision.Ask, null, "Local policy (screen: Ask) requires explicit approval before capturing the screen."),
        _ => new PolicyEvaluation(PolicyDecision.Deny, null, "Local screen capture is disabled by policy (screen: Off). Opt in locally with `meshstead-node policy set-screen ask`."),
    };

    /// <summary>
    /// Returns true when <paramref name="appName"/> or <paramref name="windowTitle"/> matches a permanently
    /// hard-blocked sensitive application (password managers, OS keychains, privilege elevation prompts, or
    /// <c>meshstead-node</c> itself). Hard-blocked apps can NEVER be overridden by <see cref="CuaAllowedApps"/>.
    /// </summary>
    public static bool IsHardBlockedCuaApp(string? appName, string? windowTitle = null) =>
        MatchesAnyTerm(appName, windowTitle, HardBlockedCuaAppTerms);

    /// <summary>Returns true when the window/app is blocked either by hard-blocked sensitive app rules or <see cref="CuaDeniedApps"/>.</summary>
    public bool IsCuaAppDenied(string? appName, string? windowTitle = null) =>
        IsHardBlockedCuaApp(appName, windowTitle) || MatchesAnyTerm(appName, windowTitle, _cuaDeniedApps);

    /// <summary>
    /// Evaluates whether a local <c>device_cua</c> desktop-control action is permitted under <c>policy.json</c>.
    /// Defaults to <see cref="NodeCuaPosture.Off"/>; hard-blocked sensitive apps are always denied regardless of allowlists.
    /// </summary>
    public PolicyEvaluation EvaluateCua(string action, string? appName = null, string? windowTitle = null)
    {
        if (_cuaPosture == NodeCuaPosture.Off)
        {
            return new PolicyEvaluation(
                PolicyDecision.Deny,
                null,
                "Desktop control (CUA) is disabled by policy (cua: Off). Opt in locally with `meshstead-node policy set-cua lease` or `meshstead-node policy set-cua ask`.");
        }

        if (IsHardBlockedCuaApp(appName, windowTitle))
        {
            return new PolicyEvaluation(
                PolicyDecision.Deny,
                null,
                "Target application or window is permanently blocked for desktop control (sensitive credential, elevation, or node-control app).");
        }

        if (MatchesAnyTerm(appName, windowTitle, _cuaDeniedApps))
        {
            return new PolicyEvaluation(
                PolicyDecision.Deny,
                null,
                "Target application or window is blocked by local policy (cuaDeniedApps).");
        }

        var normalizedAction = (action ?? "").Trim().ToLowerInvariant();
        if (_cuaAllowedApps.Count > 0
            && normalizedAction is not ("list_windows" or "wait" or "revoke_lease")
            && !MatchesAnyTerm(appName, windowTitle, _cuaAllowedApps))
        {
            return new PolicyEvaluation(
                PolicyDecision.Deny,
                null,
                "Target application or window is not in local policy cuaAllowedApps.");
        }

        if (normalizedAction == "revoke_lease")
            return new PolicyEvaluation(PolicyDecision.Allow, null, "Revoking an active CUA lease is always allowed.");

        return _cuaPosture switch
        {
            NodeCuaPosture.Ask => new PolicyEvaluation(PolicyDecision.Ask, null, "Local policy (cua: Ask) requires explicit approval for each desktop control action."),
            NodeCuaPosture.Lease => new PolicyEvaluation(PolicyDecision.Allow, null, "Allowed under local policy (cua: Lease)."),
            _ => new PolicyEvaluation(PolicyDecision.Deny, null, "Desktop control (CUA) is disabled by policy (cua: Off)."),
        };
    }

    private static bool MatchesAnyTerm(string? appName, string? windowTitle, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0) return false;
        var hasApp = !string.IsNullOrWhiteSpace(appName);
        var hasTitle = !string.IsNullOrWhiteSpace(windowTitle);
        if (!hasApp && !hasTitle) return false;

        foreach (var term in terms)
        {
            if (string.IsNullOrWhiteSpace(term)) continue;
            if (hasApp && appName!.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
            if (hasTitle && windowTitle!.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsAlwaysDeniedFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        if (AlwaysDeniedFileNames.Contains(fileName)) return true;
        if (fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private bool IsExecutionOrPersistencePath(string canonicalPath, string fileName)
    {
        // Check home-anchored persistence directories (systemd user, LaunchAgents, Windows Startup, fish config).
        foreach (var prefix in _writeDenyPrefixes)
        {
            if (IsUnderPrefix(canonicalPath, prefix))
                return true;
        }

        // Shell rc files directly under $HOME (or anywhere).
        if (WriteDeniedShellRcNames.Contains(fileName))
            return true;

        // Normalize separators to '/' for segment pattern matching.
        var normalized = canonicalPath.Replace('\\', '/');

        // .git/hooks/** or .git/config anywhere inside any repo
        if (ContainsSegmentSequence(normalized, ".git", "hooks")
            || EndsWithSegmentSequence(normalized, ".git", "config")
            || EndsWithSegmentSequence(normalized, ".vscode", "tasks.json")
            || EndsWithSegmentSequence(normalized, ".config", "fish", "config.fish"))
        {
            return true;
        }

        return false;
    }

    private static List<string> BuildDefaultHardDenyPrefixes(string homeDir, string configDir)
    {
        var list = new List<string>
        {
            configDir,
            CanonicalizePath(Path.Combine(homeDir, ".config", "meshstead-node"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, ".ssh"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, ".gnupg"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, ".aws"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, ".kube"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, ".docker", "config.json"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, ".config", "gh"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, ".config", "gcloud"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, ".azure"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, "Library", "Keychains"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, ".local", "share", "keyrings"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, ".password-store"), homeDir),
        };

        if (!OperatingSystem.IsWindows())
        {
            list.Add("/etc/shadow");
            list.Add("/etc/gshadow");
            list.Add("/etc/sudoers");
            list.Add("/etc/sudoers.d");
        }
        else
        {
            list.Add(CanonicalizePath(Path.Combine(homeDir, "AppData", "Roaming", "Microsoft", "Credentials"), homeDir));
            list.Add(CanonicalizePath(Path.Combine(homeDir, "AppData", "Local", "Microsoft", "Credentials"), homeDir));
            list.Add(CanonicalizePath(Path.Combine(homeDir, "AppData", "Roaming", "meshstead-node"), homeDir));
        }

        return list;
    }

    private static List<string> BuildDefaultWriteDenyPrefixes(string homeDir)
    {
        var list = new List<string>
        {
            CanonicalizePath(Path.Combine(homeDir, ".config", "systemd", "user"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, "Library", "LaunchAgents"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, "Library", "LaunchDaemons"), homeDir),
            CanonicalizePath(Path.Combine(homeDir, "AppData", "Roaming", "Microsoft", "Windows", "Start Menu", "Programs", "Startup"), homeDir),
        };
        if (!OperatingSystem.IsWindows())
        {
            list.Add("/etc/systemd");
            list.Add("/etc/cron.d");
            list.Add("/etc/cron.daily");
            list.Add("/etc/cron.hourly");
            list.Add("/etc/profile.d");
        }
        return list;
    }

    /// <summary>
    /// Resolves <paramref name="path"/> to a fully-qualified canonical path, resolving symlinks on the target
    /// or its nearest existing ancestor via <c>ResolveLinkTarget(returnFinalTarget: true)</c>.
    /// </summary>
    public static string CanonicalizePath(string path, string? homeDir = null)
    {
        var effectiveHome = string.IsNullOrWhiteSpace(homeDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDir;
        var expanded = ExpandHome(path, effectiveHome);
        var full = Path.GetFullPath(expanded);

        // Walk up to the nearest existing file or directory, resolve symlinks along its chain, then re-append tail segments.
        var tail = new Stack<string>();
        var current = TrimTrailingSep(full);
        var root = TrimTrailingSep(Path.GetPathRoot(full) ?? "/");

        while (!string.IsNullOrEmpty(current) && !PathsEqual(current, root))
        {
            if (File.Exists(current) || Directory.Exists(current) || IsSymlink(current))
            {
                var resolved = ResolveAllAncestors(current);
                while (tail.Count > 0)
                    resolved = Path.Combine(resolved, tail.Pop());
                return TrimTrailingSep(Path.GetFullPath(resolved));
            }

            var name = Path.GetFileName(current);
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || PathsEqual(parent, current))
                break;
            tail.Push(name);
            current = TrimTrailingSep(parent);
        }

        return TrimTrailingSep(full);
    }

    private static string ResolveAllAncestors(string existingPath)
    {
        var full = Path.GetFullPath(existingPath);
        var root = Path.GetPathRoot(full) ?? Path.DirectorySeparatorChar.ToString();
        var rel = full[root.Length..];
        var parts = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

        var current = root;
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            try
            {
                FileSystemInfo info = Directory.Exists(current)
                    ? new DirectoryInfo(current)
                    : new FileInfo(current);
                if (info.LinkTarget is not null)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null)
                        current = target.FullName;
                }
            }
            catch
            {
                // Leave current as-is if metadata cannot be queried (e.g. permission denied on intermediate dir);
                // subsequent open/policy checks will fail closed.
            }
        }
        return current;
    }

    private static bool IsSymlink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string ExpandHome(string path, string homeDir)
    {
        if (path == "~") return homeDir;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Combine(homeDir, path[2..]);
        return path;
    }

    private static bool IsUnderPrefix(string candidate, string prefix)
    {
        var c = TrimTrailingSep(candidate);
        var p = TrimTrailingSep(prefix);
        if (PathsEqual(c, p)) return true;
        if (!c.StartsWith(p, PathComparison)) return false;
        if (p.Length == 0) return false;
        if (p[^1] == Path.DirectorySeparatorChar || p[^1] == Path.AltDirectorySeparatorChar) return true;
        return c.Length > p.Length && (c[p.Length] == Path.DirectorySeparatorChar || c[p.Length] == Path.AltDirectorySeparatorChar);
    }

    private static bool ContainsSegmentSequence(string slashPath, string first, string second)
    {
        var needle = "/" + first + "/" + second;
        var idx = slashPath.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            var after = idx + needle.Length;
            if (after == slashPath.Length || slashPath[after] == '/')
                return true;
            idx = slashPath.IndexOf(needle, idx + 1, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static bool EndsWithSegmentSequence(string slashPath, params string[] segments)
    {
        var needle = "/" + string.Join('/', segments);
        return slashPath.EndsWith(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathsEqual(string a, string b) => string.Equals(a, b, PathComparison);

    private static string TrimTrailingSep(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var root = Path.GetPathRoot(path);
        if (root is not null && PathsEqual(path, root)) return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool HasGroupOrOtherBits(UnixFileMode mode) =>
        (mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                 | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0;

    private static string FormatOctal(UnixFileMode mode) => "0" + Convert.ToString((int)mode & 0xFFF, 8).PadLeft(3, '0');
}
