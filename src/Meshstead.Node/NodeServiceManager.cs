using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Meshstead.Node;

public enum ServicePlatform
{
    LinuxSystemd = 0,
    MacOsLaunchd = 1,
    WindowsScheduledTask = 2,
}

public sealed record ServiceCommandResult(int ExitCode, string Stdout, string Stderr);

/// <summary>Injectable process runner for deterministic testing of service install/uninstall/status operations.</summary>
public delegate ServiceCommandResult ServiceCommandRunner(string fileName, IReadOnlyList<string> arguments);

public sealed record ServiceOperationResult(
    bool Ok,
    string Message,
    string? ManifestPath = null,
    string? RenderedManifest = null);

public sealed record ServiceStatusResult(
    bool Installed,
    bool Running,
    string Summary,
    string? ManifestPath = null,
    string? RawDetail = null);

/// <summary>
/// Renders and manages per-user background service definitions for <c>meshstead-node run</c>:
/// <list type="bullet">
/// <item>Linux: <c>systemd --user</c> unit (<c>~/.config/systemd/user/meshstead-node.service</c>)</item>
/// <item>macOS: <c>launchd</c> user agent plist (<c>~/Library/LaunchAgents/dev.meshstead.node.plist</c>)</item>
/// <item>Windows: Task Scheduler logon task (<c>MeshsteadNode</c>) via <c>schtasks.exe</c> + XML manifest</item>
/// </list>
/// Rejects control characters and strictly escapes systemd, XML/plist, and Windows argument syntax.
/// </summary>
public sealed class NodeServiceManager
{
    public const string SystemdUnitName = "meshstead-node.service";
    public const string LaunchdLabel = "dev.meshstead.node";
    public const string WindowsTaskName = "MeshsteadNode";

    private readonly ServicePlatform _platform;
    private readonly string _homeDir;
    private readonly string? _xdgConfigHome;
    private readonly ServiceCommandRunner _runner;
    private readonly Func<string?> _uidProvider;

    public NodeServiceManager(
        ServicePlatform? platform = null,
        string? homeDir = null,
        string? xdgConfigHome = null,
        ServiceCommandRunner? runner = null,
        Func<string?>? uidProvider = null)
    {
        _platform = platform ?? DetectCurrentPlatform();
        _homeDir = string.IsNullOrWhiteSpace(homeDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDir;
        _xdgConfigHome = xdgConfigHome ?? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        _runner = runner ?? RunProcess;
        _uidProvider = uidProvider ?? ResolveUnixUid;
    }

    public ServicePlatform Platform => _platform;

    public static ServicePlatform DetectCurrentPlatform()
    {
        if (OperatingSystem.IsMacOS()) return ServicePlatform.MacOsLaunchd;
        if (OperatingSystem.IsWindows()) return ServicePlatform.WindowsScheduledTask;
        return ServicePlatform.LinuxSystemd;
    }

    public string? GetManifestPath() => GetManifestPath(_platform, _homeDir, _xdgConfigHome);

    public static string? GetManifestPath(ServicePlatform platform, string homeDir, string? xdgConfigHome = null) =>
        platform switch
        {
            ServicePlatform.LinuxSystemd => Path.Combine(
                string.IsNullOrWhiteSpace(xdgConfigHome) ? Path.Combine(homeDir, ".config") : xdgConfigHome,
                "systemd",
                "user",
                SystemdUnitName),
            ServicePlatform.MacOsLaunchd => Path.Combine(homeDir, "Library", "LaunchAgents", $"{LaunchdLabel}.plist"),
            ServicePlatform.WindowsScheduledTask => null,
            _ => null,
        };

    public string RenderManifest(string executablePath, string? customConfigDir = null, bool lanBridge = false, Meshstead.NodeProtocol.NodeDeviceProfile? profile = null)
    {
        var effectiveProfile = profile ?? (lanBridge ? Meshstead.NodeProtocol.NodeDeviceProfile.LanBridge : Meshstead.NodeProtocol.NodeDeviceProfile.Personal);
        return _platform switch
        {
            ServicePlatform.LinuxSystemd => RenderSystemdUnit(executablePath, customConfigDir, lanBridge: effectiveProfile == Meshstead.NodeProtocol.NodeDeviceProfile.LanBridge, profile: effectiveProfile),
            ServicePlatform.MacOsLaunchd => RenderLaunchdPlist(executablePath, _homeDir, customConfigDir, lanBridge: effectiveProfile == Meshstead.NodeProtocol.NodeDeviceProfile.LanBridge, profile: effectiveProfile),
            ServicePlatform.WindowsScheduledTask => RenderWindowsTaskXml(executablePath, customConfigDir, lanBridge: effectiveProfile == Meshstead.NodeProtocol.NodeDeviceProfile.LanBridge, profile: effectiveProfile),
            _ => throw new NotSupportedException($"Unsupported service platform '{_platform}'."),
        };
    }

    private static string? ProfileCliArg(Meshstead.NodeProtocol.NodeDeviceProfile profile) => profile switch
    {
        Meshstead.NodeProtocol.NodeDeviceProfile.LanBridge => "lan-bridge",
        Meshstead.NodeProtocol.NodeDeviceProfile.WorkspaceHost => "workspace-host",
        _ => null,
    };

    public static string RenderSystemdUnit(string executablePath, string? customConfigDir = null, bool lanBridge = false, Meshstead.NodeProtocol.NodeDeviceProfile? profile = null)
    {
        ValidatePath(executablePath, nameof(executablePath));
        var escapedExe = EscapeSystemdArg(executablePath);
        var effectiveProfile = profile ?? (lanBridge ? Meshstead.NodeProtocol.NodeDeviceProfile.LanBridge : Meshstead.NodeProtocol.NodeDeviceProfile.Personal);
        var profileArg = ProfileCliArg(effectiveProfile);
        var runArgs = profileArg is not null ? $"run --profile {profileArg}" : "run";
        var description = effectiveProfile switch
        {
            Meshstead.NodeProtocol.NodeDeviceProfile.LanBridge => "Description=Meshstead Node LAN Bridge",
            Meshstead.NodeProtocol.NodeDeviceProfile.WorkspaceHost => "Description=Meshstead Node Workspace Host",
            _ => "Description=Meshstead Node Local Device Bridge",
        };

        var sb = new StringBuilder();
        sb.AppendLine("[Unit]");
        sb.AppendLine(description);
        sb.AppendLine("After=network-online.target");
        sb.AppendLine("Wants=network-online.target");
        sb.AppendLine();
        sb.AppendLine("[Service]");
        sb.AppendLine("Type=simple");
        sb.AppendLine($"ExecStart={escapedExe} {runArgs}");
        sb.AppendLine("Restart=on-failure");
        sb.AppendLine("RestartSec=5");
        if (!string.IsNullOrWhiteSpace(customConfigDir))
        {
            ValidatePath(customConfigDir, nameof(customConfigDir));
            sb.AppendLine($"Environment={EscapeSystemdArg($"MESHSTEAD_NODE_HOME={customConfigDir}")}");
        }
        sb.AppendLine("NoNewPrivileges=true");
        sb.AppendLine();
        sb.AppendLine("[Install]");
        sb.AppendLine("WantedBy=default.target");
        return sb.ToString();
    }

    public static string RenderLaunchdPlist(string executablePath, string homeDir, string? customConfigDir = null, bool lanBridge = false, Meshstead.NodeProtocol.NodeDeviceProfile? profile = null)
    {
        ValidatePath(executablePath, nameof(executablePath));
        ValidatePath(homeDir, nameof(homeDir));

        var effectiveProfile = profile ?? (lanBridge ? Meshstead.NodeProtocol.NodeDeviceProfile.LanBridge : Meshstead.NodeProtocol.NodeDeviceProfile.Personal);
        var profileArg = ProfileCliArg(effectiveProfile);
        var logPath = Path.Combine(homeDir, "Library", "Logs", "meshstead-node.log");
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">");
        sb.AppendLine("<plist version=\"1.0\">");
        sb.AppendLine("<dict>");
        sb.AppendLine("  <key>Label</key>");
        sb.AppendLine($"  <string>{EscapeXml(LaunchdLabel)}</string>");
        sb.AppendLine("  <key>ProgramArguments</key>");
        sb.AppendLine("  <array>");
        sb.AppendLine($"    <string>{EscapeXml(executablePath)}</string>");
        sb.AppendLine("    <string>run</string>");
        if (profileArg is not null)
        {
            sb.AppendLine("    <string>--profile</string>");
            sb.AppendLine($"    <string>{profileArg}</string>");
        }
        sb.AppendLine("  </array>");
        if (!string.IsNullOrWhiteSpace(customConfigDir))
        {
            ValidatePath(customConfigDir, nameof(customConfigDir));
            sb.AppendLine("  <key>EnvironmentVariables</key>");
            sb.AppendLine("  <dict>");
            sb.AppendLine("    <key>MESHSTEAD_NODE_HOME</key>");
            sb.AppendLine($"    <string>{EscapeXml(customConfigDir)}</string>");
            sb.AppendLine("  </dict>");
        }
        sb.AppendLine("  <key>RunAtLoad</key>");
        sb.AppendLine("  <true/>");
        sb.AppendLine("  <key>KeepAlive</key>");
        sb.AppendLine("  <dict>");
        sb.AppendLine("    <key>SuccessfulExit</key>");
        sb.AppendLine("    <false/>");
        sb.AppendLine("  </dict>");
        sb.AppendLine("  <key>ThrottleInterval</key>");
        sb.AppendLine("  <integer>5</integer>");
        sb.AppendLine("  <key>StandardOutPath</key>");
        sb.AppendLine($"  <string>{EscapeXml(logPath)}</string>");
        sb.AppendLine("  <key>StandardErrorPath</key>");
        sb.AppendLine($"  <string>{EscapeXml(logPath)}</string>");
        sb.AppendLine("</dict>");
        sb.AppendLine("</plist>");
        return sb.ToString();
    }

    public static string RenderWindowsTaskXml(string executablePath, string? customConfigDir = null, bool lanBridge = false, Meshstead.NodeProtocol.NodeDeviceProfile? profile = null)
    {
        ValidatePath(executablePath, nameof(executablePath));

        var effectiveProfile = profile ?? (lanBridge ? Meshstead.NodeProtocol.NodeDeviceProfile.LanBridge : Meshstead.NodeProtocol.NodeDeviceProfile.Personal);
        var profileArg = ProfileCliArg(effectiveProfile);
        var arguments = profileArg is not null ? $"run --profile {profileArg}" : "run";
        if (!string.IsNullOrWhiteSpace(customConfigDir))
        {
            ValidatePath(customConfigDir, nameof(customConfigDir));
            arguments = $"{arguments} --home {EscapeWindowsArgument(customConfigDir)}";
        }

        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
        sb.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
        sb.AppendLine("  <RegistrationInfo>");
        sb.AppendLine("    <Description>Meshstead Node Local Device Bridge</Description>");
        sb.AppendLine("  </RegistrationInfo>");
        sb.AppendLine("  <Triggers>");
        sb.AppendLine("    <LogonTrigger>");
        sb.AppendLine("      <Enabled>true</Enabled>");
        sb.AppendLine("    </LogonTrigger>");
        sb.AppendLine("  </Triggers>");
        sb.AppendLine("  <Principals>");
        sb.AppendLine("    <Principal id=\"Author\">");
        sb.AppendLine("      <LogonType>InteractiveToken</LogonType>");
        sb.AppendLine("      <RunLevel>LeastPrivilege</RunLevel>");
        sb.AppendLine("    </Principal>");
        sb.AppendLine("  </Principals>");
        sb.AppendLine("  <Settings>");
        sb.AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>");
        sb.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
        sb.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
        sb.AppendLine("    <AllowHardTerminate>true</AllowHardTerminate>");
        sb.AppendLine("    <StartWhenAvailable>true</StartWhenAvailable>");
        sb.AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>");
        sb.AppendLine("    <AllowStartOnDemand>true</AllowStartOnDemand>");
        sb.AppendLine("    <Enabled>true</Enabled>");
        sb.AppendLine("    <Hidden>false</Hidden>");
        sb.AppendLine("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
        sb.AppendLine("    <RestartOnFailure>");
        sb.AppendLine("      <Interval>PT1M</Interval>");
        sb.AppendLine("      <Count>3</Count>");
        sb.AppendLine("    </RestartOnFailure>");
        sb.AppendLine("  </Settings>");
        sb.AppendLine("  <Actions Context=\"Author\">");
        sb.AppendLine("    <Exec>");
        sb.AppendLine($"      <Command>{EscapeXml(executablePath)}</Command>");
        sb.AppendLine($"      <Arguments>{EscapeXml(arguments)}</Arguments>");
        sb.AppendLine("    </Exec>");
        sb.AppendLine("  </Actions>");
        sb.AppendLine("</Task>");
        return sb.ToString();
    }

    public ServiceOperationResult Install(string executablePath, string? customConfigDir = null, bool printOnly = false, bool lanBridge = false, Meshstead.NodeProtocol.NodeDeviceProfile? profile = null)
    {
        string manifest;
        try
        {
            manifest = RenderManifest(executablePath, customConfigDir, lanBridge, profile);
        }
        catch (ArgumentException ex)
        {
            return new ServiceOperationResult(false, ex.Message);
        }

        var path = GetManifestPath();
        if (printOnly)
            return new ServiceOperationResult(true, "Rendered service manifest.", path, manifest);

        return _platform switch
        {
            ServicePlatform.LinuxSystemd => InstallSystemd(path!, manifest),
            ServicePlatform.MacOsLaunchd => InstallLaunchd(path!, manifest),
            ServicePlatform.WindowsScheduledTask => InstallWindowsTask(manifest),
            _ => new ServiceOperationResult(false, $"Unsupported service platform '{_platform}'."),
        };
    }

    public ServiceOperationResult Uninstall() =>
        _platform switch
        {
            ServicePlatform.LinuxSystemd => UninstallSystemd(GetManifestPath()!),
            ServicePlatform.MacOsLaunchd => UninstallLaunchd(GetManifestPath()!),
            ServicePlatform.WindowsScheduledTask => UninstallWindowsTask(),
            _ => new ServiceOperationResult(false, $"Unsupported service platform '{_platform}'."),
        };

    public ServiceStatusResult GetStatus() =>
        _platform switch
        {
            ServicePlatform.LinuxSystemd => GetSystemdStatus(GetManifestPath()!),
            ServicePlatform.MacOsLaunchd => GetLaunchdStatus(GetManifestPath()!),
            ServicePlatform.WindowsScheduledTask => GetWindowsTaskStatus(),
            _ => new ServiceStatusResult(false, false, $"Unsupported service platform '{_platform}'."),
        };

    private ServiceOperationResult InstallSystemd(string unitPath, string content)
    {
        var dir = Path.GetDirectoryName(unitPath)!;
        Directory.CreateDirectory(dir);
        File.WriteAllText(unitPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var reload = _runner("systemctl", ["--user", "daemon-reload"]);
        if (reload.ExitCode != 0)
        {
            return new ServiceOperationResult(
                false,
                $"Wrote {unitPath}, but `systemctl --user daemon-reload` failed: {FormatError(reload)}",
                unitPath,
                content);
        }

        var enable = _runner("systemctl", ["--user", "enable", "--now", SystemdUnitName]);
        if (enable.ExitCode != 0)
        {
            return new ServiceOperationResult(
                false,
                $"Wrote {unitPath}, but `systemctl --user enable --now {SystemdUnitName}` failed: {FormatError(enable)}",
                unitPath,
                content);
        }

        return new ServiceOperationResult(true, $"Installed and started systemd user service at {unitPath}.", unitPath, content);
    }

    private ServiceOperationResult UninstallSystemd(string unitPath)
    {
        _ = _runner("systemctl", ["--user", "disable", "--now", SystemdUnitName]);
        var existed = File.Exists(unitPath);
        if (existed)
            File.Delete(unitPath);
        _ = _runner("systemctl", ["--user", "daemon-reload"]);

        return new ServiceOperationResult(
            true,
            existed
                ? $"Stopped and removed systemd user service ({unitPath})."
                : $"Systemd user service ({SystemdUnitName}) was not installed.",
            unitPath);
    }

    private ServiceStatusResult GetSystemdStatus(string unitPath)
    {
        var installed = File.Exists(unitPath);
        if (!installed)
            return new ServiceStatusResult(false, false, $"Not installed ({unitPath} not found).", unitPath);

        var active = _runner("systemctl", ["--user", "is-active", SystemdUnitName]);
        var enabled = _runner("systemctl", ["--user", "is-enabled", SystemdUnitName]);
        var activeText = string.IsNullOrWhiteSpace(active.Stdout) ? "unknown" : active.Stdout.Trim();
        var enabledText = string.IsNullOrWhiteSpace(enabled.Stdout) ? "unknown" : enabled.Stdout.Trim();
        var running = active.ExitCode == 0 && string.Equals(activeText, "active", StringComparison.OrdinalIgnoreCase);

        return new ServiceStatusResult(
            Installed: true,
            Running: running,
            Summary: $"Installed (systemd --user: {activeText}, {enabledText})",
            ManifestPath: unitPath,
            RawDetail: $"is-active={activeText}; is-enabled={enabledText}");
    }

    private ServiceOperationResult InstallLaunchd(string plistPath, string content)
    {
        var dir = Path.GetDirectoryName(plistPath)!;
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(_homeDir, "Library", "Logs"));
        File.WriteAllText(plistPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var domain = ResolveLaunchdDomain();
        // Best-effort bootout of any prior copy before bootstrapping the updated plist.
        _ = _runner("launchctl", ["bootout", domain, plistPath]);
        var boot = _runner("launchctl", ["bootstrap", domain, plistPath]);
        if (boot.ExitCode != 0)
        {
            return new ServiceOperationResult(
                false,
                $"Wrote {plistPath}, but `launchctl bootstrap {domain}` failed: {FormatError(boot)}",
                plistPath,
                content);
        }

        return new ServiceOperationResult(true, $"Installed and started launchd agent at {plistPath}.", plistPath, content);
    }

    private ServiceOperationResult UninstallLaunchd(string plistPath)
    {
        var domain = ResolveLaunchdDomain();
        _ = _runner("launchctl", ["bootout", domain, plistPath]);
        var existed = File.Exists(plistPath);
        if (existed)
            File.Delete(plistPath);

        return new ServiceOperationResult(
            true,
            existed
                ? $"Unloaded and removed launchd agent ({plistPath})."
                : $"launchd agent ({LaunchdLabel}) was not installed.",
            plistPath);
    }

    private ServiceStatusResult GetLaunchdStatus(string plistPath)
    {
        var installed = File.Exists(plistPath);
        if (!installed)
            return new ServiceStatusResult(false, false, $"Not installed ({plistPath} not found).", plistPath);

        var target = $"{ResolveLaunchdDomain()}/{LaunchdLabel}";
        var info = _runner("launchctl", ["print", target]);
        var running = info.ExitCode == 0
            && (info.Stdout.Contains("state = running", StringComparison.OrdinalIgnoreCase)
                || info.Stdout.Contains("pid =", StringComparison.OrdinalIgnoreCase));
        var stateLabel = running ? "running" : (info.ExitCode == 0 ? "loaded" : "not loaded");

        return new ServiceStatusResult(
            Installed: true,
            Running: running,
            Summary: $"Installed (launchd {LaunchdLabel}: {stateLabel})",
            ManifestPath: plistPath,
            RawDetail: info.Stdout.Trim());
    }

    private ServiceOperationResult InstallWindowsTask(string xml)
    {
        var tempXml = Path.Combine(Path.GetTempPath(), $"meshstead-node-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXml, xml, Encoding.Unicode);
            var create = _runner("schtasks.exe", ["/Create", "/TN", WindowsTaskName, "/XML", tempXml, "/F"]);
            if (create.ExitCode != 0)
            {
                return new ServiceOperationResult(
                    false,
                    $"Could not create Windows Scheduled Task '{WindowsTaskName}': {FormatError(create)}",
                    RenderedManifest: xml);
            }

            _ = _runner("schtasks.exe", ["/Run", "/TN", WindowsTaskName]);
            return new ServiceOperationResult(
                true,
                $"Installed and started Windows Scheduled Task '{WindowsTaskName}'.",
                RenderedManifest: xml);
        }
        finally
        {
            try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
        }
    }

    private ServiceOperationResult UninstallWindowsTask()
    {
        _ = _runner("schtasks.exe", ["/End", "/TN", WindowsTaskName]);
        var del = _runner("schtasks.exe", ["/Delete", "/TN", WindowsTaskName, "/F"]);
        if (del.ExitCode != 0)
        {
            var err = FormatError(del);
            if (err.Contains("cannot find", StringComparison.OrdinalIgnoreCase)
                || err.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
            {
                return new ServiceOperationResult(true, $"Windows Scheduled Task '{WindowsTaskName}' was not installed.");
            }
            return new ServiceOperationResult(false, $"Could not delete Windows Scheduled Task '{WindowsTaskName}': {err}");
        }

        return new ServiceOperationResult(true, $"Removed Windows Scheduled Task '{WindowsTaskName}'.");
    }

    private ServiceStatusResult GetWindowsTaskStatus()
    {
        var query = _runner("schtasks.exe", ["/Query", "/TN", WindowsTaskName, "/FO", "LIST"]);
        if (query.ExitCode != 0)
            return new ServiceStatusResult(false, false, $"Not installed (Scheduled Task '{WindowsTaskName}' not found).");

        var running = query.Stdout.Contains("Status:", StringComparison.OrdinalIgnoreCase)
            && query.Stdout.Contains("Running", StringComparison.OrdinalIgnoreCase);
        return new ServiceStatusResult(
            Installed: true,
            Running: running,
            Summary: $"Installed (Windows Scheduled Task '{WindowsTaskName}': {(running ? "Running" : "Ready")})",
            RawDetail: query.Stdout.Trim());
    }

    private string ResolveLaunchdDomain()
    {
        var uid = _uidProvider();
        return string.IsNullOrWhiteSpace(uid) ? "gui/501" : $"gui/{uid.Trim()}";
    }

    internal static void ValidatePath(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Path cannot be empty.", paramName);
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch == 0x7F)
                throw new ArgumentException($"Path '{paramName}' contains disallowed control characters.", paramName);
        }
    }

    /// <summary>
    /// Escapes a systemd unit value/argument by wrapping in double quotes and escaping <c>\</c>, <c>"</c>,
    /// and systemd specifier prefix <c>%</c> (<c>%%</c>).
    /// </summary>
    public static string EscapeSystemdArg(string value)
    {
        ValidatePath(value, nameof(value));
        var sb = new StringBuilder(value.Length + 8);
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case '"': sb.Append("\\\""); break;
                case '%': sb.Append("%%"); break;
                default: sb.Append(ch); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>Escapes text for safe inclusion inside XML / Apple plist element text.</summary>
    public static string EscapeXml(string value)
    {
        ValidatePath(value, nameof(value));
        var sb = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Quotes a single argument safely for Windows CreateProcess / Task Scheduler <c>&lt;Arguments&gt;</c>.</summary>
    public static string EscapeWindowsArgument(string value)
    {
        ValidatePath(value, nameof(value));
        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(ch);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    private static string FormatError(ServiceCommandResult result)
    {
        var msg = !string.IsNullOrWhiteSpace(result.Stderr) ? result.Stderr.Trim() : result.Stdout.Trim();
        return string.IsNullOrEmpty(msg)
            ? string.Create(CultureInfo.InvariantCulture, $"exit code {result.ExitCode}")
            : msg;
    }

    private static string? ResolveUnixUid()
    {
        if (OperatingSystem.IsWindows()) return null;
        var res = RunProcess("id", ["-u"]);
        return res.ExitCode == 0 ? res.Stdout.Trim() : null;
    }

    private static ServiceCommandResult RunProcess(string fileName, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        try
        {
            using var process = new Process { StartInfo = psi };
            if (!process.Start())
                return new ServiceCommandResult(-1, "", $"Failed to start '{fileName}'.");

            try { process.StandardInput.Close(); } catch { }
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(15_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new ServiceCommandResult(-1, "", $"Command '{fileName}' timed out.");
            }
            return new ServiceCommandResult(process.ExitCode, stdout, stderr);
        }
        catch (Exception ex)
        {
            return new ServiceCommandResult(-1, "", ex.Message);
        }
    }
}
