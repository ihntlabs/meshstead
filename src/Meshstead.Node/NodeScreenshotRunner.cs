using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

public enum ScreenshotBackend
{
    None = 0,
    MacScreencapture = 1,
    LinuxGrim = 2,
    LinuxScrot = 3,
    LinuxGnomeScreenshot = 4,
    WindowsPowerShell = 5,
}

public sealed record ScreenshotInvocation(
    ScreenshotBackend Backend,
    string FileName,
    IReadOnlyList<string> Arguments,
    bool OutputsBase64ToStdout,
    string? OutputFilePath);

public sealed record ScreenshotCaptureResult(
    bool Ok,
    byte[]? PngBytes,
    string? ErrorMessage = null,
    NodeToolErrorCode ErrorCode = NodeToolErrorCode.None);

/// <summary>Injectable capture delegate for deterministic testing of <see cref="NodeScreenshotRunner"/>.</summary>
public delegate Task<ScreenshotCaptureResult> ScreenshotCaptureHandler(int? display, CancellationToken ct);

/// <summary>
/// Executes opt-in <c>device_screenshot</c> locally under <see cref="NodePolicy.EvaluateScreen"/> (<c>screen: Off</c> default),
/// prompting via <see cref="ILocalApprovalBroker"/> when <c>screen: Ask</c>, capturing PNG bytes via zero-dependency
/// platform tools (<c>screencapture</c>, <c>grim</c>/<c>scrot</c>/<c>gnome-screenshot</c>, PowerShell <c>CopyFromScreen</c>),
/// and validating PNG magic bytes + <see cref="NodeLimits.MaxScreenshotBytes"/> before transfer.
/// </summary>
public sealed class NodeScreenshotRunner(
    NodePolicyHolder policyHolder,
    ILocalApprovalBroker approvals,
    string? ownToken = null,
    Action<NodeApprovalPrompt>? onLocalPrompt = null,
    ScreenshotCaptureHandler? captureOverride = null)
{
    public NodeScreenshotRunner(
        NodePolicy policy,
        ILocalApprovalBroker approvals,
        string? ownToken = null,
        Action<NodeApprovalPrompt>? onLocalPrompt = null,
        ScreenshotCaptureHandler? captureOverride = null)
        : this(new NodePolicyHolder(policy), approvals, ownToken, onLocalPrompt, captureOverride) { }

    private NodePolicy policy => policyHolder.Current;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool HasValidPngSignature(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= PngSignature.Length && bytes[..PngSignature.Length].SequenceEqual(PngSignature);

    public static ScreenshotBackend DetectBackend() =>
        DetectBackend(
            isMac: OperatingSystem.IsMacOS(),
            isWindows: OperatingSystem.IsWindows(),
            isLinux: OperatingSystem.IsLinux(),
            isWsl: IsWslEnvironment(),
            hasWayland: !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")),
            hasX11: !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")),
            commandExists: FindExecutable);

    internal static ScreenshotBackend DetectBackend(
        bool isMac,
        bool isWindows,
        bool isLinux,
        bool isWsl,
        bool hasWayland,
        bool hasX11,
        Func<string, string?> commandExists)
    {
        if (isMac)
            return commandExists("screencapture") is not null ? ScreenshotBackend.MacScreencapture : ScreenshotBackend.None;

        if (isWindows)
            return commandExists("powershell.exe") is not null ? ScreenshotBackend.WindowsPowerShell : ScreenshotBackend.None;

        if (isLinux)
        {
            if (hasWayland && commandExists("grim") is not null)
                return ScreenshotBackend.LinuxGrim;

            if (hasX11 && commandExists("scrot") is not null)
                return ScreenshotBackend.LinuxScrot;

            if ((hasX11 || hasWayland) && commandExists("gnome-screenshot") is not null)
                return ScreenshotBackend.LinuxGnomeScreenshot;

            if (isWsl && ResolveWslPowerShell(commandExists) is not null)
                return ScreenshotBackend.WindowsPowerShell;
        }

        return ScreenshotBackend.None;
    }

    public static ScreenshotInvocation? BuildInvocation(
        ScreenshotBackend backend,
        int? display,
        string outputFilePath,
        Func<string, string?>? commandExists = null)
    {
        if (backend == ScreenshotBackend.None)
            return null;

        var finder = commandExists ?? FindExecutable;
        return backend switch
        {
            ScreenshotBackend.MacScreencapture => BuildMacScreencapture(finder, display, outputFilePath),
            ScreenshotBackend.LinuxGrim => BuildLinuxGrim(finder, outputFilePath),
            ScreenshotBackend.LinuxScrot => BuildLinuxScrot(finder, outputFilePath),
            ScreenshotBackend.LinuxGnomeScreenshot => BuildLinuxGnomeScreenshot(finder, outputFilePath),
            ScreenshotBackend.WindowsPowerShell => BuildWindowsPowerShell(finder, display),
            _ => null,
        };
    }

    public async Task<NodeToolResponse> ExecuteAsync(
        NodeToolRequest request,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        var args = ParseArgs(request.ArgumentsJson);
        if (args?.Display is { } disp && (disp < 1 || disp > 16))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: "\"display\" must be an integer between 1 and 16.");
        }

        var eval = policy.EvaluateScreen();
        if (eval.Decision == PolicyDecision.Deny)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.PolicyOff,
                ErrorMessage: eval.Reason);
        }

        var summary = args?.Display is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Capture screenshot of display {args.Display.Value}")
            : "Capture screenshot of primary display";

        if (eval.Decision == PolicyDecision.Ask)
        {
            var approvalTimeout = TimeSpan.FromSeconds(policy.ApprovalTimeoutSeconds);
            var decision = await approvals.RequestApprovalAsync(
                request.CallKey,
                request.Tool,
                summary,
                path: null,
                detail: "A PNG screenshot of your screen will be uploaded privately to this 1-on-1 chat.",
                request.AgentName,
                approvalTimeout,
                async prompt =>
                {
                    onLocalPrompt?.Invoke(prompt);
                    if (onStatus is not null)
                        await onStatus(new NodeToolStatusUpdate(request.CallKey, "awaiting_approval", summary, prompt.ApprovalId)).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);

            if (decision != NodeApprovalDecision.AllowOnce)
            {
                return new NodeToolResponse(
                    request.CallKey,
                    Ok: false,
                    Content: "",
                    ErrorCode: NodeToolErrorCode.ApprovalDenied,
                    ErrorMessage: "Screen capture was denied or timed out on the local device.");
            }

            if (onStatus is not null)
                await onStatus(new NodeToolStatusUpdate(request.CallKey, "running", summary)).ConfigureAwait(false);
        }

        var timeoutSecs = Math.Clamp(
            request.TimeoutSeconds > 0 ? request.TimeoutSeconds : NodeLimits.ScreenshotTimeoutSeconds,
            5,
            NodeLimits.ScreenshotTimeoutSeconds);
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSecs));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        ScreenshotCaptureResult captured;
        try
        {
            captured = captureOverride is not null
                ? await captureOverride(args?.Display, linked.Token).ConfigureAwait(false)
                : await CapturePlatformAsync(args?.Display, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.TimedOut,
                ErrorMessage: $"Screen capture timed out after {timeoutSecs} seconds.");
        }

        if (!captured.Ok || captured.PngBytes is not { Length: > 0 } pngBytes)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: captured.ErrorCode == NodeToolErrorCode.None ? NodeToolErrorCode.ProcessFailed : captured.ErrorCode,
                ErrorMessage: NodeSecretScrubber.Scrub(captured.ErrorMessage ?? "Screen capture failed.", ownToken));
        }

        if (pngBytes.Length > NodeLimits.MaxScreenshotBytes)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.TooLarge,
                ErrorMessage: string.Create(
                    CultureInfo.InvariantCulture,
                    $"Captured screenshot ({pngBytes.Length} bytes) exceeds the {NodeLimits.MaxScreenshotBytes} byte limit."));
        }

        if (!HasValidPngSignature(pngBytes))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.BinaryFile,
                ErrorMessage: "Screen capture output did not contain a valid PNG signature.");
        }

        return new NodeToolResponse(
            request.CallKey,
            Ok: true,
            Content: string.Create(CultureInfo.InvariantCulture, $"Captured PNG screenshot ({pngBytes.Length} bytes)."),
            HasBinary: true,
            BinaryMediaType: "image/png",
            BinaryLength: pngBytes.Length)
        {
            BinaryData = pngBytes,
        };
    }

    private static async Task<ScreenshotCaptureResult> CapturePlatformAsync(int? display, CancellationToken ct)
    {
        var backend = DetectBackend();
        if (backend == ScreenshotBackend.None)
        {
            return new ScreenshotCaptureResult(
                Ok: false,
                PngBytes: null,
                ErrorMessage: "No supported screen capture tool was found on this machine (expected screencapture on macOS, grim/scrot/gnome-screenshot on Linux, or PowerShell on Windows/WSL2).",
                ErrorCode: NodeToolErrorCode.ProcessFailed);
        }

        string? tempDir = null;
        string outputPath = "";
        try
        {
            if (backend != ScreenshotBackend.WindowsPowerShell)
            {
                tempDir = Path.Combine(Path.GetTempPath(), "meshstead-node-shot-" + Guid.NewGuid().ToString("N")[..12]);
                if (!OperatingSystem.IsWindows())
                    Directory.CreateDirectory(tempDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                else
                    Directory.CreateDirectory(tempDir);
                outputPath = Path.Combine(tempDir, "capture.png");
            }

            var invocation = BuildInvocation(backend, display, outputPath);
            if (invocation is null)
            {
                return new ScreenshotCaptureResult(
                    Ok: false,
                    PngBytes: null,
                    ErrorMessage: "Could not build platform screen capture command.",
                    ErrorCode: NodeToolErrorCode.ProcessFailed);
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

            using var process = new Process { StartInfo = psi };
            if (!process.Start())
            {
                return new ScreenshotCaptureResult(
                    Ok: false,
                    PngBytes: null,
                    ErrorMessage: $"Failed to start '{invocation.FileName}'.",
                    ErrorCode: NodeToolErrorCode.ProcessFailed);
            }

            try { process.StandardInput.Close(); } catch { }

            try
            {
                var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
                var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
                var stdout = await stdoutTask.ConfigureAwait(false);
                var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

                if (process.ExitCode != 0)
                {
                    var detail = string.IsNullOrWhiteSpace(stderr) ? $"exit code {process.ExitCode}" : stderr;
                    return new ScreenshotCaptureResult(
                        Ok: false,
                        PngBytes: null,
                        ErrorMessage: $"Screen capture tool failed ({detail}).",
                        ErrorCode: NodeToolErrorCode.ProcessFailed);
                }

                if (invocation.OutputsBase64ToStdout)
                {
                    var b64 = stdout.Trim();
                    if (string.IsNullOrEmpty(b64))
                    {
                        return new ScreenshotCaptureResult(
                            Ok: false,
                            PngBytes: null,
                            ErrorMessage: "Windows screen capture returned empty output.",
                            ErrorCode: NodeToolErrorCode.ProcessFailed);
                    }

                    // Rough pre-check on Base64 length before decoding.
                    var maxB64Len = ((NodeLimits.MaxScreenshotBytes + 2) / 3) * 4 + 64;
                    if (b64.Length > maxB64Len)
                    {
                        return new ScreenshotCaptureResult(
                            Ok: false,
                            PngBytes: null,
                            ErrorMessage: $"Captured screenshot exceeds the {NodeLimits.MaxScreenshotBytes} byte limit.",
                            ErrorCode: NodeToolErrorCode.TooLarge);
                    }

                    byte[] bytes;
                    try
                    {
                        bytes = Convert.FromBase64String(b64);
                    }
                    catch (FormatException)
                    {
                        return new ScreenshotCaptureResult(
                            Ok: false,
                            PngBytes: null,
                            ErrorMessage: "Windows screen capture did not return valid Base64 PNG output.",
                            ErrorCode: NodeToolErrorCode.ProcessFailed);
                    }

                    return new ScreenshotCaptureResult(Ok: true, PngBytes: bytes);
                }

                if (!File.Exists(outputPath))
                {
                    return new ScreenshotCaptureResult(
                        Ok: false,
                        PngBytes: null,
                        ErrorMessage: "Screen capture tool completed without producing a PNG file.",
                        ErrorCode: NodeToolErrorCode.ProcessFailed);
                }

                var info = new FileInfo(outputPath);
                if (info.Length == 0)
                {
                    return new ScreenshotCaptureResult(
                        Ok: false,
                        PngBytes: null,
                        ErrorMessage: "Screen capture produced an empty file.",
                        ErrorCode: NodeToolErrorCode.ProcessFailed);
                }

                if (info.Length > NodeLimits.MaxScreenshotBytes)
                {
                    return new ScreenshotCaptureResult(
                        Ok: false,
                        PngBytes: null,
                        ErrorMessage: string.Create(
                            CultureInfo.InvariantCulture,
                            $"Captured screenshot ({info.Length} bytes) exceeds the {NodeLimits.MaxScreenshotBytes} byte limit."),
                        ErrorCode: NodeToolErrorCode.TooLarge);
                }

                var fileBytes = await File.ReadAllBytesAsync(outputPath, ct).ConfigureAwait(false);
                return new ScreenshotCaptureResult(Ok: true, PngBytes: fileBytes);
            }
            catch (OperationCanceledException)
            {
                KillQuietly(process);
                throw;
            }
        }
        finally
        {
            if (tempDir is not null)
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    private static ScreenshotInvocation? BuildMacScreencapture(Func<string, string?> finder, int? display, string outputFilePath)
    {
        var bin = finder("screencapture");
        if (bin is null) return null;

        var args = new List<string> { "-x", "-t", "png" };
        if (display is > 0)
        {
            args.Add("-D");
            args.Add(display.Value.ToString(CultureInfo.InvariantCulture));
        }
        args.Add(outputFilePath);
        return new ScreenshotInvocation(ScreenshotBackend.MacScreencapture, bin, args, OutputsBase64ToStdout: false, OutputFilePath: outputFilePath);
    }

    private static ScreenshotInvocation? BuildLinuxGrim(Func<string, string?> finder, string outputFilePath)
    {
        var bin = finder("grim");
        if (bin is null) return null;
        return new ScreenshotInvocation(ScreenshotBackend.LinuxGrim, bin, ["-t", "png", outputFilePath], OutputsBase64ToStdout: false, OutputFilePath: outputFilePath);
    }

    private static ScreenshotInvocation? BuildLinuxScrot(Func<string, string?> finder, string outputFilePath)
    {
        var bin = finder("scrot");
        if (bin is null) return null;
        return new ScreenshotInvocation(ScreenshotBackend.LinuxScrot, bin, [outputFilePath], OutputsBase64ToStdout: false, OutputFilePath: outputFilePath);
    }

    private static ScreenshotInvocation? BuildLinuxGnomeScreenshot(Func<string, string?> finder, string outputFilePath)
    {
        var bin = finder("gnome-screenshot");
        if (bin is null) return null;
        return new ScreenshotInvocation(ScreenshotBackend.LinuxGnomeScreenshot, bin, ["-f", outputFilePath], OutputsBase64ToStdout: false, OutputFilePath: outputFilePath);
    }

    private static ScreenshotInvocation? BuildWindowsPowerShell(Func<string, string?> finder, int? display)
    {
        var bin = OperatingSystem.IsWindows()
            ? finder("powershell.exe")
            : ResolveWslPowerShell(finder);
        if (bin is null) return null;

        // 0-based index when display is specified (1-based on wire), otherwise primary screen.
        var screenSelect = display is > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"$idx = {display.Value - 1}; if ($idx -lt 0 -or $idx -ge $screens.Length) {{ [Console]::Error.WriteLine('Display index out of range.'); exit 2 }}; $target = $screens[$idx]; ")
            : "$target = [System.Windows.Forms.Screen]::PrimaryScreen; if ($null -eq $target) { $target = $screens[0] }; ";

        var psScript =
            "Add-Type -AssemblyName System.Windows.Forms, System.Drawing; " +
            "$screens = [System.Windows.Forms.Screen]::AllScreens; " +
            "if ($screens.Length -eq 0) { [Console]::Error.WriteLine('No display detected.'); exit 2 }; " +
            screenSelect +
            "$bounds = $target.Bounds; " +
            "$bmp = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height; " +
            "$g = [System.Drawing.Graphics]::FromImage($bmp); " +
            "try { $g.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size); " +
            "$ms = New-Object System.IO.MemoryStream; " +
            "try { $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); " +
            "[Console]::Out.Write([Convert]::ToBase64String($ms.ToArray())) } " +
            "finally { $ms.Dispose() } } " +
            "finally { $g.Dispose(); $bmp.Dispose() }";

        var encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));
        return new ScreenshotInvocation(
            ScreenshotBackend.WindowsPowerShell,
            bin,
            ["-NoProfile", "-NonInteractive", "-STA", "-EncodedCommand", encodedCommand],
            OutputsBase64ToStdout: true,
            OutputFilePath: null);
    }

    private static DeviceScreenshotArgs? ParseArgs(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize(json, NodeProtocolJsonContext.Default.DeviceScreenshotArgs);
        }
        catch (JsonException)
        {
            return null;
        }
    }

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
            foreach (var common in new[] { "/usr/bin/" + name, "/bin/" + name, "/usr/local/bin/" + name, "/usr/sbin/" + name })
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

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { }
    }
}
