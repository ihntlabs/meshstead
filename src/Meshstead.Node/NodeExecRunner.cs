using System.Globalization;
using System.Text;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Executes <c>device_exec</c> locally under <see cref="NodePolicy"/> (Wall 2),
/// <see cref="NodeEnvironmentFilter"/> (Wall 3 clean child env allowlist),
/// <see cref="NodeProcessGroup"/> (full process-group teardown on timeout or cancel),
/// and a 256 KB UTF-8 stdout/stderr cap that keeps draining excess output to prevent pipe deadlocks.
/// </summary>
public sealed class NodeExecRunner(
    NodePolicyHolder policyHolder,
    ILocalApprovalBroker approvals,
    string? ownToken = null,
    Action<NodeApprovalPrompt>? onLocalPrompt = null)
{
    public NodeExecRunner(
        NodePolicy policy,
        ILocalApprovalBroker approvals,
        string? ownToken = null,
        Action<NodeApprovalPrompt>? onLocalPrompt = null)
        : this(new NodePolicyHolder(policy), approvals, ownToken, onLocalPrompt) { }

    private NodePolicy policy => policyHolder.Current;
    public async Task<NodeToolResponse> ExecuteAsync(
        NodeToolRequest request,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        // Defense in depth: strictly reject any "secrets" property even if somehow sent over the wire.
        if (HasSecretsProperty(request.ArgumentsJson))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: "device_exec does not accept a \"secrets\" parameter.");
        }

        DeviceExecArgs? args;
        try
        {
            args = string.IsNullOrWhiteSpace(request.ArgumentsJson)
                ? null
                : JsonSerializer.Deserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.DeviceExecArgs);
        }
        catch (JsonException)
        {
            args = null;
        }

        if (args is null || string.IsNullOrWhiteSpace(args.Command))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: "Give the command to run in \"command\".");
        }

        if (NodeSecretScrubber.ContainsRedactionMarker(args.Command))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: NodeSecretScrubber.MaskedContent);
        }

        if (Encoding.UTF8.GetByteCount(args.Command) > NodeLimits.MaxCommandBytes)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.TooLarge,
                ErrorMessage: string.Create(CultureInfo.InvariantCulture, $"Command exceeds {NodeLimits.MaxCommandBytes} bytes."));
        }

        var eval = policy.EvaluateShell(args.WorkingDirectory);
        if (eval.Decision == PolicyDecision.Deny)
        {
            var code = policy.ShellPosture == NodeShellPosture.Off
                ? NodeToolErrorCode.PolicyOff
                : NodeToolErrorCode.PathDenied;
            return new NodeToolResponse(request.CallKey, Ok: false, Content: "", ErrorCode: code, ErrorMessage: eval.Reason);
        }

        var workingDir = eval.CanonicalPath!;
        if (!Directory.Exists(workingDir))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.NotFound,
                ErrorMessage: $"Working directory does not exist: {workingDir}");
        }

        if (eval.Decision == PolicyDecision.Ask)
        {
            var summary = BuildSummary(args.Command);
            var detail = BuildApprovalDetail(args.Command, workingDir, request.DangerWarnings);
            var approvalTimeout = TimeSpan.FromSeconds(policy.ApprovalTimeoutSeconds);
            var decision = await approvals.RequestApprovalAsync(
                request.CallKey,
                request.Tool,
                summary,
                workingDir,
                detail,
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
                    ErrorMessage: "The command was denied or timed out on the local device.");
            }

            if (onStatus is not null)
                await onStatus(new NodeToolStatusUpdate(request.CallKey, "running", summary)).ConfigureAwait(false);
        }

        // Wall-2 TOCTOU guard: re-verify working_directory after approval wait in case it or an ancestor
        // was swapped to a symlink pointing into a hard-denied directory (~/.ssh, ~/.config/meshstead-node).
        if (VerifyWorkingDirNotSwapped(args.WorkingDirectory, eval, request.CallKey) is { } swapped)
            return swapped;

        if (!Directory.Exists(workingDir))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.NotFound,
                ErrorMessage: $"Working directory does not exist: {workingDir}");
        }

        var requestedTimeout = args.TimeoutSeconds ?? (request.TimeoutSeconds > 0 ? request.TimeoutSeconds : NodeLimits.DefaultExecTimeoutSeconds);
        var serverCap = request.TimeoutSeconds > 0
            ? Math.Min(request.TimeoutSeconds, NodeLimits.MaxExecTimeoutSeconds)
            : NodeLimits.MaxExecTimeoutSeconds;
        var timeoutSeconds = Math.Clamp(requestedTimeout, 1, serverCap);

        var cleanEnv = NodeEnvironmentFilter.BuildFromCurrentProcess(policy.AllowedEnv);
        return await RunProcessAsync(request.CallKey, args.Command, workingDir, cleanEnv, timeoutSeconds, ct).ConfigureAwait(false);
    }

    private async Task<NodeToolResponse> RunProcessAsync(
        string callKey,
        string command,
        string workingDir,
        IReadOnlyDictionary<string, string> cleanEnv,
        int timeoutSeconds,
        CancellationToken ct)
    {
        using var group = NodeProcessGroup.StartShell(command, workingDir, cleanEnv);

        var budget = new OutputBudget(NodeLimits.MaxExecOutputBytes);
        var stdoutTask = DrainPipeAsync(group.Process.StandardOutput.BaseStream, budget);
        var stderrTask = DrainPipeAsync(group.Process.StandardError.BaseStream, budget);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        var timedOut = false;
        var cancelled = false;
        try
        {
            await group.Process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested;
            cancelled = ct.IsCancellationRequested;
            group.Kill();
            try
            {
                await group.Process.WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(3))
                    .ConfigureAwait(false);
            }
            catch { }
        }

        // Wait briefly for pipe readers to observe EOF after process exit/kill.
        string stdout = "";
        string stderr = "";
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            stdout = Encoding.UTF8.GetString(stdoutTask.Result);
            stderr = Encoding.UTF8.GetString(stderrTask.Result);
        }
        catch
        {
            if (stdoutTask.IsCompletedSuccessfully)
                stdout = Encoding.UTF8.GetString(stdoutTask.Result);
            if (stderrTask.IsCompletedSuccessfully)
                stderr = Encoding.UTF8.GetString(stderrTask.Result);
        }

        if (cancelled)
        {
            return new NodeToolResponse(
                callKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.Cancelled,
                ErrorMessage: "Local command execution was cancelled and the process group was terminated.");
        }

        var truncated = budget.Truncated;
        var sb = new StringBuilder();
        if (timedOut)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Timed out after {timeoutSeconds}s (process group terminated)."));
        }
        else
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Exit code: {group.Process.ExitCode}"));
        }

        if (!string.IsNullOrEmpty(stdout))
            sb.AppendLine(stdout.TrimEnd('\r', '\n'));

        if (!string.IsNullOrEmpty(stderr))
        {
            sb.AppendLine("[stderr]");
            sb.AppendLine(stderr.TrimEnd('\r', '\n'));
        }

        if (truncated)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"[output truncated at {NodeLimits.MaxExecOutputBytes / 1024} KB]"));

        var scrubbed = NodeSecretScrubber.Scrub(sb.ToString().TrimEnd(), ownToken);
        if (timedOut)
        {
            return new NodeToolResponse(
                callKey,
                Ok: false,
                Content: scrubbed,
                ErrorCode: NodeToolErrorCode.TimedOut,
                ErrorMessage: scrubbed,
                Truncated: truncated);
        }

        return new NodeToolResponse(
            callKey,
            Ok: true,
            Content: scrubbed,
            Truncated: truncated);
    }

    /// <summary>
    /// Reads all bytes from <paramref name="stream"/> until EOF. Stores up to the remaining shared byte
    /// budget and discards any excess bytes without stopping reads, so child processes never deadlock on full pipes.
    /// </summary>
    private static async Task<byte[]> DrainPipeAsync(Stream stream, OutputBudget budget)
    {
        var captured = new MemoryStream();
        var chunk = new byte[8192];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(chunk).ConfigureAwait(false);
                if (read == 0) break;

                var take = budget.Reserve(read);
                if (take > 0)
                    captured.Write(chunk, 0, take);
            }
        }
        catch
        {
            // Pipe closed/broken on process kill; return whatever was captured so far.
        }

        return captured.ToArray();
    }

    private sealed class OutputBudget(int maxBytes)
    {
        private int _remaining = maxBytes;
        private int _truncated;

        public bool Truncated => Volatile.Read(ref _truncated) != 0;

        public int Reserve(int requested)
        {
            while (true)
            {
                var current = Volatile.Read(ref _remaining);
                if (current <= 0)
                {
                    Volatile.Write(ref _truncated, 1);
                    return 0;
                }

                var take = Math.Min(current, requested);
                if (Interlocked.CompareExchange(ref _remaining, current - take, current) == current)
                {
                    if (take < requested)
                        Volatile.Write(ref _truncated, 1);
                    return take;
                }
            }
        }
    }

    private NodeToolResponse? VerifyWorkingDirNotSwapped(string? rawWorkingDir, PolicyEvaluation authorizedEval, string callKey)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var reEval = policy.EvaluateShell(rawWorkingDir);
        if (reEval.Decision == PolicyDecision.Deny
            || reEval.CanonicalPath is null
            || authorizedEval.CanonicalPath is null
            || !string.Equals(reEval.CanonicalPath, authorizedEval.CanonicalPath, comparison))
        {
            return new NodeToolResponse(
                callKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.PathDenied,
                ErrorMessage: "Working directory changed or escaped local policy between authorization and execution (TOCTOU guard).");
        }

        var reCanonical = NodePolicy.CanonicalizePath(authorizedEval.CanonicalPath);
        if (!string.Equals(reCanonical, authorizedEval.CanonicalPath, comparison))
        {
            return new NodeToolResponse(
                callKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.PathDenied,
                ErrorMessage: "Working directory ancestor became a symlink after authorization (TOCTOU guard).");
        }

        return null;
    }

    private static bool HasSecretsProperty(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("secrets", out var el)
                && el.ValueKind != JsonValueKind.Null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string BuildSummary(string command)
    {
        var singleLine = command.Replace('\r', ' ').Replace('\n', ' ').Trim();
        const int maxLen = 120;
        var preview = singleLine.Length <= maxLen ? singleLine : singleLine[..maxLen] + "…";
        return $"Run command: {preview}";
    }

    private static string BuildApprovalDetail(string command, string workingDir, IReadOnlyList<string>? dangerWarnings)
    {
        var sb = new StringBuilder();
        if (dangerWarnings is { Count: > 0 })
        {
            sb.AppendLine("WARNINGS:");
            foreach (var warning in dangerWarnings)
                sb.AppendLine($"  - {warning}");
            sb.AppendLine();
        }
        sb.AppendLine($"Working directory: {workingDir}");
        sb.AppendLine("Command:");
        sb.Append(command.Length <= 800 ? command : command[..800] + "\n... [truncated]");
        return sb.ToString();
    }
}
