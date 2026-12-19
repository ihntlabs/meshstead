namespace Meshstead.NodeProtocol;

/// <summary>
/// Wall-3 strict minimal environment allowlist for <c>device_exec</c> child processes.
/// Strips <c>MESHSTEAD_NODE_TOKEN</c>, <c>AWS_*</c>, <c>GITHUB_TOKEN</c>, <c>GH_TOKEN</c>,
/// <c>OPENAI_API_KEY</c>, <c>ANTHROPIC_API_KEY</c>, <c>SSH_AUTH_SOCK</c>, and all other non-allowlisted
/// secrets by default, while allowing explicit per-name opt-ins from <c>policy.json</c> <c>allowedEnv</c>
/// (never permitting <c>MESHSTEAD_NODE_*</c>).
/// </summary>
public static class NodeEnvironmentFilter
{
    private static readonly HashSet<string> UnixAllowlist = new(StringComparer.Ordinal)
    {
        "PATH",
        "HOME",
        "USER",
        "LOGNAME",
        "SHELL",
        "LANG",
        "TERM",
        "TMPDIR",
        "TMP",
        "TEMP",
        "XDG_RUNTIME_DIR",
        "XDG_CACHE_HOME",
        "XDG_CONFIG_HOME",
        "XDG_DATA_HOME",
        "TZ",
        "COLORTERM",
        "NO_COLOR",
        "EDITOR",
        "VISUAL",
        "PAGER",
        "PWD",
    };

    private static readonly HashSet<string> WindowsAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH",
        "USERPROFILE",
        "HOMEDRIVE",
        "HOMEPATH",
        "USERNAME",
        "COMSPEC",
        "SYSTEMROOT",
        "WINDIR",
        "TEMP",
        "TMP",
        "PATHEXT",
        "PROGRAMFILES",
        "PROGRAMFILES(X86)",
        "COMMONPROGRAMFILES",
        "LOCALAPPDATA",
        "APPDATA",
        "OS",
        "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE",
        "LANG",
        "TERM",
    };

    private static readonly HashSet<string> DevToolchainAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "SHELL",
        "DOTNET_ROOT",
        "DOTNET_CLI_HOME",
        "DOTNET_MULTILEVEL_LOOKUP",
        "DOTNET_NOLOGO",
        "DOTNET_CLI_TELEMETRY_OPTOUT",
        "NUGET_PACKAGES",
        "PNPM_HOME",
        "NVM_DIR",
        "NVM_BIN",
        "FNM_DIR",
        "FNM_MULTISHELL_PATH",
        "VOLTA_HOME",
        "BUN_INSTALL",
        "NODE_PATH",
        "NODE_EXTRA_CA_CERTS",
        "COREPACK_HOME",
        "CARGO_HOME",
        "RUSTUP_HOME",
        "GOPATH",
        "GOROOT",
        "GOMODCACHE",
        "GOPRIVATE",
        "UV_CACHE_DIR",
        "UV_PYTHON_INSTALL_DIR",
        "UV_TOOL_DIR",
        "VIRTUAL_ENV",
        "CONDA_PREFIX",
        "PYENV_ROOT",
        "PIP_INDEX_URL",
        "JAVA_HOME",
        "ANDROID_HOME",
        "DOCKER_HOST",
        "CONTAINER_HOST",
        "PODMAN_HOST",
        "SSL_CERT_FILE",
        "SSL_CERT_DIR",
    };

    /// <summary>
    /// Returns true when <paramref name="name"/> matches a secret-bearing naming pattern
    /// (<c>*KEY*</c>, <c>*TOKEN*</c>, <c>*SECRET*</c>, <c>*PASSWORD*</c>, case-insensitive).
    /// </summary>
    public static bool IsSecretLikeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        return name.Contains("KEY", StringComparison.OrdinalIgnoreCase)
            || name.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
            || name.Contains("SECRET", StringComparison.OrdinalIgnoreCase)
            || name.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Filters <paramref name="source"/> according to the configured <see cref="NodeWorkspacePosture"/>.
    /// <list type="bullet">
    /// <item><see cref="NodeWorkspacePosture.Scrubbed"/>: minimal OS env only; rejects secret-like names and <c>SSH_AUTH_SOCK</c>.</item>
    /// <item><see cref="NodeWorkspacePosture.DevToolchain"/>: <c>Scrubbed</c> + allowlisted SDK env vars + <c>XDG_*</c>/<c>LC_*</c> (and <c>SSH_AUTH_SOCK</c> only when <paramref name="allowSshAuthSock"/> is true); still rejects secret-like names.</item>
    /// <item><see cref="NodeWorkspacePosture.Unconfined"/>: inherits user env EXCEPT permanently hard-blocking <c>MESHSTEAD_NODE_*</c>.</item>
    /// </list>
    /// </summary>
    public static Dictionary<string, string> FilterForPosture(
        IEnumerable<KeyValuePair<string, string?>> source,
        NodeWorkspacePosture posture,
        bool allowSshAuthSock = false,
        IReadOnlySet<string>? extraAllowed = null,
        bool? isWindows = null)
    {
        var win = isWindows ?? OperatingSystem.IsWindows();
        var result = new Dictionary<string, string>(win ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            if (string.IsNullOrEmpty(key) || value is null) continue;
            if (IsAllowedForPosture(key, posture, allowSshAuthSock, extraAllowed, win))
                result[key] = value;
        }
        return result;
    }

    public static bool IsAllowedForPosture(
        string name,
        NodeWorkspacePosture posture,
        bool allowSshAuthSock = false,
        IReadOnlySet<string>? extraAllowed = null,
        bool? isWindows = null)
    {
        // MESHSTEAD_NODE_* is permanently hard-blocked across ALL postures, including Unconfined.
        if (IsHardBlocked(name))
            return false;

        if (posture == NodeWorkspacePosture.Unconfined)
            return true;

        // Scrubbed and DevToolchain always reject secret-named environment variables.
        if (IsSecretLikeName(name))
            return false;

        var win = isWindows ?? OperatingSystem.IsWindows();
        if (string.Equals(name, "SSH_AUTH_SOCK", StringComparison.OrdinalIgnoreCase))
            return posture == NodeWorkspacePosture.DevToolchain && allowSshAuthSock;

        if (posture == NodeWorkspacePosture.DevToolchain)
        {
            if (DevToolchainAllowlist.Contains(name))
                return true;
            if (name.StartsWith("XDG_", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("LC_", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return IsAllowed(name, extraAllowed, win);
    }

    public static Dictionary<string, string> BuildFromCurrentProcessForPosture(
        NodeWorkspacePosture posture,
        bool allowSshAuthSock = false,
        IReadOnlySet<string>? extraAllowed = null)
    {
        var entries = new List<KeyValuePair<string, string?>>();
        var raw = Environment.GetEnvironmentVariables();
        foreach (System.Collections.DictionaryEntry entry in raw)
        {
            if (entry.Key is string k && entry.Value is string v)
                entries.Add(new KeyValuePair<string, string?>(k, v));
        }
        return FilterForPosture(entries, posture, allowSshAuthSock, extraAllowed);
    }

    /// <summary>
    /// Removes hard-blocked <c>MESHSTEAD_NODE_*</c> environment variables in place from a helper subprocess
    /// environment (e.g. native dialog, keychain, or screen capture helpers) while preserving GUI/session variables
    /// (<c>DISPLAY</c>, <c>WAYLAND_DISPLAY</c>, <c>XDG_RUNTIME_DIR</c>, <c>DBUS_SESSION_BUS_ADDRESS</c>, etc.).
    /// </summary>
    public static void StripHardBlocked(IDictionary<string, string?> environment)
    {
        var toRemove = new List<string>();
        foreach (var key in environment.Keys)
        {
            if (IsHardBlocked(key))
                toRemove.Add(key);
        }
        foreach (var key in toRemove)
            environment.Remove(key);
    }

    /// <summary>
    /// Variables that are unconditionally stripped even if listed in <c>policy.json</c> <c>allowedEnv</c>.
    /// </summary>
    public static bool IsHardBlocked(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        return name.StartsWith("MESHSTEAD_NODE_", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAllowed(string name, IReadOnlySet<string>? extraAllowed = null, bool? isWindows = null)
    {
        if (IsHardBlocked(name))
            return false;

        var win = isWindows ?? OperatingSystem.IsWindows();
        if (win)
        {
            if (WindowsAllowlist.Contains(name))
                return true;
        }
        else
        {
            if (UnixAllowlist.Contains(name))
                return true;
            if (name.StartsWith("LC_", StringComparison.Ordinal))
                return true;
        }

        if (extraAllowed is not null && extraAllowed.Count > 0)
        {
            if (extraAllowed.Contains(name))
                return true;
            if (win)
            {
                foreach (var allowed in extraAllowed)
                {
                    if (string.Equals(allowed, name, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Filters <paramref name="source"/> down to strictly allowlisted entries, returning a clean
    /// dictionary safe to assign to a child process environment.
    /// </summary>
    public static Dictionary<string, string> Filter(
        IEnumerable<KeyValuePair<string, string?>> source,
        IReadOnlySet<string>? extraAllowed = null,
        bool? isWindows = null)
    {
        var win = isWindows ?? OperatingSystem.IsWindows();
        var result = new Dictionary<string, string>(win ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            if (string.IsNullOrEmpty(key) || value is null) continue;
            if (IsAllowed(key, extraAllowed, win))
                result[key] = value;
        }
        return result;
    }

    public static Dictionary<string, string> BuildFromCurrentProcess(IReadOnlySet<string>? extraAllowed = null)
    {
        var entries = new List<KeyValuePair<string, string?>>();
        var raw = Environment.GetEnvironmentVariables();
        foreach (System.Collections.DictionaryEntry entry in raw)
        {
            if (entry.Key is string k && entry.Value is string v)
                entries.Add(new KeyValuePair<string, string?>(k, v));
        }
        return Filter(entries, extraAllowed);
    }
}
