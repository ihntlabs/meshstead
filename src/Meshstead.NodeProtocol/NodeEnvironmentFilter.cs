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
