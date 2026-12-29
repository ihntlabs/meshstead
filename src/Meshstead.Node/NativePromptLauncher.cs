using System.Diagnostics;
using System.Globalization;
using System.Text;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

public enum NativePromptBackend
{
    None = 0,
    MacOsascript = 1,
    WindowsPowerShell = 2,
    LinuxZenity = 3,
    LinuxNotifySend = 4,
}

public sealed record NativePromptInvocation(
    NativePromptBackend Backend,
    string FileName,
    IReadOnlyList<string> Arguments);

/// <summary>
/// Zero-dependency native OS approval prompt launcher for <c>meshstead-node</c>:
/// <list type="bullet">
/// <item>macOS: <c>osascript</c> (<c>display dialog</c> with safe <c>argv</c> passing, default Deny)</item>
/// <item>Windows &amp; WSL2: <c>powershell.exe</c> Win32 <c>MessageBox</c> (Base64-decoded UTF-8 strings, default No)</item>
/// <item>Linux desktop: <c>zenity --question --no-markup --default-cancel</c>, falling back to <c>notify-send</c></item>
/// <item>Headless / SSH / missing GUI: cleanly returns <c>null</c> so foreground terminal <c>meshstead-node approve</c> handles it.</item>
/// </list>
/// </summary>
public sealed class NativePromptLauncher
{
    private const int MaxDialogBodyChars = 900;

    public static NativePromptBackend DetectBackend() =>
        DetectBackend(
            isMac: OperatingSystem.IsMacOS(),
            isWindows: OperatingSystem.IsWindows(),
            isLinux: OperatingSystem.IsLinux(),
            isWsl: IsWslEnvironment(),
            hasDisplay: HasLinuxDisplay(),
            commandExists: FindExecutable);

    internal static NativePromptBackend DetectBackend(
        bool isMac,
        bool isWindows,
        bool isLinux,
        bool isWsl,
        bool hasDisplay,
        Func<string, string?> commandExists)
    {
        if (isMac)
            return commandExists("osascript") is not null ? NativePromptBackend.MacOsascript : NativePromptBackend.None;

        if (isWindows)
            return commandExists("powershell.exe") is not null ? NativePromptBackend.WindowsPowerShell : NativePromptBackend.None;

        if (isLinux)
        {
            if (hasDisplay && commandExists("zenity") is not null)
                return NativePromptBackend.LinuxZenity;

            if (isWsl && ResolveWslPowerShell(commandExists) is not null)
                return NativePromptBackend.WindowsPowerShell;

            if (hasDisplay && commandExists("notify-send") is not null)
                return NativePromptBackend.LinuxNotifySend;
        }

        return NativePromptBackend.None;
    }

    public static NativePromptInvocation? BuildInvocation(
        NativePromptBackend backend,
        NodeApprovalPrompt prompt,
        int timeoutSeconds,
        Func<string, string?>? commandExists = null)
    {
        if (backend == NativePromptBackend.None)
            return null;

        var finder = commandExists ?? FindExecutable;
        var title = FormatTitle(prompt);
        var fullBody = FormatBody(prompt, truncate: false);
        // Never display a truncated clickable OS approval dialog; fall back to the foreground CLI prompt
        // which prints the full command verbatim. Informational desktop notifications still use a preview.
        if (backend != NativePromptBackend.LinuxNotifySend && fullBody.Length > MaxDialogBodyChars)
            return null;
        var body = backend == NativePromptBackend.LinuxNotifySend ? FormatBody(prompt, truncate: true) : fullBody;
        var clampedTimeout = Math.Clamp(timeoutSeconds, 15, 300);

        return backend switch
        {
            NativePromptBackend.MacOsascript => BuildOsascript(finder, title, body, clampedTimeout),
            NativePromptBackend.WindowsPowerShell => BuildPowerShell(finder, title, body),
            NativePromptBackend.LinuxZenity => BuildZenity(finder, title, body, clampedTimeout),
            NativePromptBackend.LinuxNotifySend => BuildNotifySend(finder, title, body, prompt.ApprovalId),
            _ => null,
        };
    }

    /// <summary>
    /// Shows a native OS approval dialog for <paramref name="prompt"/>, returning a decision if the user
    /// responded in the dialog or <c>null</c> to fall back to <c>meshstead-node approve</c>.
    /// Kills the native dialog process immediately if <paramref name="ct"/> is cancelled (e.g. resolved via CLI or <c>NodeCancel</c>).
    /// </summary>
    public async Task<NodeApprovalDecision?> PromptAsync(NodeApprovalPrompt prompt, CancellationToken ct)
    {
        var backend = DetectBackend();
        if (backend == NativePromptBackend.None)
            return null;

        var remaining = (int)Math.Ceiling(Math.Max(15, (prompt.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds));
        var invocation = BuildInvocation(backend, prompt, remaining);
        if (invocation is null)
        {
            if (backend != NativePromptBackend.LinuxNotifySend && FormatBody(prompt, truncate: false).Length > MaxDialogBodyChars)
            {
                Console.Error.WriteLine(
                    $"  [notice] Native OS approval dialog skipped because details exceed {MaxDialogBodyChars} chars; review the full command above and run: meshstead-node approve {prompt.ApprovalId}");
            }
            return null;
        }

        var psi = new ProcessStartInfo
        {
            FileName = invocation.FileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in invocation.Arguments)
            psi.ArgumentList.Add(arg);
        NodeEnvironmentFilter.StripHardBlocked(psi.Environment);

        Process? process = null;
        try
        {
            process = new Process { StartInfo = psi };
            if (!process.Start())
                return null;

            try { process.StandardInput.Close(); } catch { }

            if (invocation.Backend == NativePromptBackend.LinuxNotifySend)
            {
                // notify-send is informational only; user approves via `meshstead-node approve <id>`.
                try { await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); } catch { }
                return null;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
            _ = await stderrTask.ConfigureAwait(false);

            return ParseResult(invocation.Backend, process.ExitCode, stdout);
        }
        catch (OperationCanceledException)
        {
            KillQuietly(process);
            return null;
        }
        catch
        {
            KillQuietly(process);
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    internal static NodeApprovalDecision? ParseResult(NativePromptBackend backend, int exitCode, string stdout)
    {
        switch (backend)
        {
            case NativePromptBackend.MacOsascript:
                if (exitCode == 0 && stdout.Contains("button returned:Allow Once", StringComparison.Ordinal))
                    return NodeApprovalDecision.AllowOnce;
                // User cancelled/denied (osascript cancel button exits 1 with -128) or gave up.
                if (exitCode == 0 && stdout.Contains("gave up:true", StringComparison.Ordinal))
                    return NodeApprovalDecision.Deny;
                if (exitCode == 1)
                    return NodeApprovalDecision.Deny;
                return null;

            case NativePromptBackend.WindowsPowerShell:
                if (exitCode == 0 && string.Equals(stdout, "Yes", StringComparison.OrdinalIgnoreCase))
                    return NodeApprovalDecision.AllowOnce;
                if (exitCode == 0 && string.Equals(stdout, "No", StringComparison.OrdinalIgnoreCase))
                    return NodeApprovalDecision.Deny;
                return null;

            case NativePromptBackend.LinuxZenity:
                if (exitCode == 0)
                    return NodeApprovalDecision.AllowOnce;
                if (exitCode is 1 or 5) // 1 = Cancel/Deny, 5 = Timeout
                    return NodeApprovalDecision.Deny;
                return null;

            default:
                return null;
        }
    }

    private static NativePromptInvocation? BuildOsascript(Func<string, string?> finder, string title, string body, int timeoutSeconds)
    {
        var bin = finder("osascript");
        if (bin is null) return null;

        // Pass title & body via argv so arbitrary quotes/backslashes in commands can never break out of AppleScript.
        var script = string.Create(
            CultureInfo.InvariantCulture,
            $"on run argv\nset msg to item 1 of argv\nset ttl to item 2 of argv\ndisplay dialog msg with title ttl buttons {{\"Deny\", \"Allow Once\"}} default button \"Deny\" cancel button \"Deny\" giving up after {timeoutSeconds}\nend run");

        return new NativePromptInvocation(
            NativePromptBackend.MacOsascript,
            bin,
            ["-e", script, "--", body, title]);
    }

    private static NativePromptInvocation? BuildPowerShell(Func<string, string?> finder, string title, string body)
    {
        var bin = OperatingSystem.IsWindows()
            ? finder("powershell.exe")
            : ResolveWslPowerShell(finder);
        if (bin is null) return null;

        // Base64-encode title & body as UTF-8 and decode inside PowerShell, eliminating all quoting/injection risk
        // across both native Windows and WSL2 interop.
        var titleB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(title));
        var bodyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(body));
        var psScript =
            "Add-Type -AssemblyName System.Windows.Forms; " +
            $"$t = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{titleB64}')); " +
            $"$b = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{bodyB64}')); " +
            "$r = [System.Windows.Forms.MessageBox]::Show($b, $t, " +
            "[System.Windows.Forms.MessageBoxButtons]::YesNo, " +
            "[System.Windows.Forms.MessageBoxIcon]::Warning, " +
            "[System.Windows.Forms.MessageBoxDefaultButton]::Button2); " +
            "Write-Output $r.ToString()";

        var encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));
        return new NativePromptInvocation(
            NativePromptBackend.WindowsPowerShell,
            bin,
            ["-NoProfile", "-NonInteractive", "-STA", "-EncodedCommand", encodedCommand]);
    }

    private static NativePromptInvocation? BuildZenity(Func<string, string?> finder, string title, string body, int timeoutSeconds)
    {
        var bin = finder("zenity");
        if (bin is null) return null;

        return new NativePromptInvocation(
            NativePromptBackend.LinuxZenity,
            bin,
            [
                "--question",
                "--no-markup",
                "--default-cancel",
                "--title=" + title,
                "--text=" + body,
                "--ok-label=Allow Once",
                "--cancel-label=Deny",
                "--timeout=" + timeoutSeconds.ToString(CultureInfo.InvariantCulture),
            ]);
    }

    private static NativePromptInvocation? BuildNotifySend(Func<string, string?> finder, string title, string body, string approvalId)
    {
        var bin = finder("notify-send");
        if (bin is null) return null;

        var text = $"{body}\n\nApprove in terminal: meshstead-node approve {approvalId}";
        return new NativePromptInvocation(
            NativePromptBackend.LinuxNotifySend,
            bin,
            ["--app-name=Meshstead Node", "--urgency=critical", "--", title, text]);
    }

    internal static string FormatTitle(NodeApprovalPrompt prompt)
    {
        var agent = string.IsNullOrWhiteSpace(prompt.AgentName) ? "Meshstead agent" : prompt.AgentName;
        return $"Meshstead Local Approval — {agent} ({prompt.Tool})";
    }

    internal static string FormatBody(NodeApprovalPrompt prompt, bool truncate = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine(prompt.Summary);
        if (!string.IsNullOrWhiteSpace(prompt.Detail))
        {
            sb.AppendLine();
            sb.AppendLine(prompt.Detail);
        }
        else if (!string.IsNullOrWhiteSpace(prompt.Path))
        {
            sb.AppendLine();
            sb.AppendLine($"Path: {prompt.Path}");
        }
        sb.AppendLine();
        sb.Append($"Approval ID: {prompt.ApprovalId}");

        var text = sb.ToString();
        return !truncate || text.Length <= MaxDialogBodyChars ? text : text[..MaxDialogBodyChars] + "\n… [truncated]";
    }

    private static bool HasLinuxDisplay() =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))
        || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    private static bool IsWslEnvironment()
    {
        if (!OperatingSystem.IsLinux()) return false;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WSL_DISTRO_NAME"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WSL_INTEROP")))
        {
            return true;
        }
        try
        {
            if (File.Exists("/proc/version"))
            {
                var version = File.ReadAllText("/proc/version");
                return version.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
                    || version.Contains("WSL", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return false;
    }

    private static string? ResolveWslPowerShell(Func<string, string?> finder)
    {
        const string canonicalWslPath = "/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe";
        if (File.Exists(canonicalWslPath))
            return canonicalWslPath;
        return finder("powershell.exe");
    }

    private static string? FindExecutable(string name)
    {
        if (Path.IsPathFullyQualified(name))
            return File.Exists(name) ? name : null;

        if (!OperatingSystem.IsWindows())
        {
            foreach (var common in new[] { "/usr/bin/" + name, "/bin/" + name, "/usr/local/bin/" + name })
            {
                if (File.Exists(common)) return common;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), name);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { }
        }
        return null;
    }

    private static void KillQuietly(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { }
    }
}
