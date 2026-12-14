using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Executes opt-in <c>device_cua</c> desktop control actions locally under <see cref="NodePolicy.EvaluateCua"/>,
/// <see cref="NodeCuaLeaseManager"/>, <see cref="ILocalApprovalBroker"/>, <see cref="CuaDriverMcpClient"/>,
/// and <see cref="NodeSecretScrubber"/>.
/// </summary>
public sealed partial class NodeCuaRunner(
    NodePolicyHolder policyHolder,
    ILocalApprovalBroker approvals,
    NodeCuaLeaseManager leaseManager,
    CuaDriverMcpClient driver,
    string? ownToken = null,
    Action<NodeApprovalPrompt>? onLocalPrompt = null,
    TimeProvider? clock = null)
{
    public NodeCuaRunner(
        NodePolicy policy,
        ILocalApprovalBroker approvals,
        NodeCuaLeaseManager leaseManager,
        CuaDriverMcpClient driver,
        string? ownToken = null,
        Action<NodeApprovalPrompt>? onLocalPrompt = null,
        TimeProvider? clock = null)
        : this(new NodePolicyHolder(policy), approvals, leaseManager, driver, ownToken, onLocalPrompt, clock) { }

    private NodePolicy policy => policyHolder.Current;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _leasePromptLock = new(1, 1);
    private readonly ConcurrentDictionary<string, WindowMetadata> _knownWindows = new(StringComparer.OrdinalIgnoreCase);

    private sealed record WindowMetadata(string? App, string? Title, int? Pid = null, string? WindowId = null);

    [GeneratedRegex(@"^\s*-\s+(?<app>.+?)\s+\(pid\s+(?<pid>\d+)\)\s+""(?<title>.*)""\s+\[window_id:\s*(?<win>[^\]]+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex PlainTextWindowLineRegex();

    private static readonly HashSet<string> SupportedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "list_windows",
        "capture",
        "click",
        "double_click",
        "right_click",
        "type",
        "press_key",
        "hotkey",
        "scroll",
        "wait",
        "revoke_lease",
    };

    public async Task<NodeToolResponse> ExecuteAsync(
        NodeToolRequest request,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        var args = ParseArgs(request.ArgumentsJson);
        if (args is null || string.IsNullOrWhiteSpace(args.Action))
        {
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Provide \"action\" (list_windows, capture, click, double_click, right_click, type, press_key, hotkey, scroll, wait, revoke_lease).");
        }

        var action = args.Action.Trim().ToLowerInvariant();
        if (!SupportedActions.Contains(action))
        {
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, $"Unsupported device_cua action '{args.Action}'.");
        }

        // Validate delivery_mode early if supplied (defaults to "background" unless explicitly "foreground").
        var deliveryMode = "background";
        if (!string.IsNullOrWhiteSpace(args.DeliveryMode))
        {
            var dm = args.DeliveryMode.Trim().ToLowerInvariant();
            if (dm is not ("background" or "foreground"))
                return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "\"delivery_mode\" must be \"background\" or \"foreground\".");
            deliveryMode = dm;
        }

        // Resolve target window metadata from our list_windows cache so callers cannot bypass
        // hard-blocked / denied app rules by omitting or spoofing args.App.
        var (policyDenied, eval, resolvedTarget) = EvaluateTargetPolicy(action, args, refreshed: false);
        if (policyDenied is not null)
            return Error(request.CallKey, policyDenied.Value.Code, policyDenied.Value.Message);

        // revoke_lease requires no driver call or approval prompt once CUA policy is enabled.
        if (action == "revoke_lease")
        {
            var revoked = leaseManager.Revoke(args.Reason ?? "Revoked via device_cua revoke_lease");
            return new NodeToolResponse(
                request.CallKey,
                Ok: true,
                Content: revoked ? "Active CUA desktop control lease revoked." : "No active CUA desktop control lease.");
        }

        // Validate action-specific arguments before prompting the user locally.
        if (ValidateActionArgs(action, args) is { } validationError)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, validationError);

        // Enforce local approval: Ask prompts every action; Lease prompts once per CuaLeaseMinutes window.
        if (await AuthorizeExecutionAsync(request, action, args, eval, onStatus, ct).ConfigureAwait(false) is { } authFailure)
            return authFailure;

        if (action == "wait")
        {
            var ms = args.Ms ?? 1000;
            await Task.Delay(TimeSpan.FromMilliseconds(ms), _clock, ct).ConfigureAwait(false);
            return new NodeToolResponse(
                request.CallKey,
                Ok: true,
                Content: string.Create(CultureInfo.InvariantCulture, $"Waited {ms} ms."));
        }

        var timeoutSecs = Math.Clamp(
            request.TimeoutSeconds > 0 ? request.TimeoutSeconds : NodeLimits.DefaultCuaTimeoutSeconds,
            5,
            NodeLimits.DefaultCuaTimeoutSeconds * 2);
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSecs), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        // Refresh window metadata after authorization & inside timeout so cua-driver is never spawned
        // before user approval and uncached/newly-opened sensitive windows or allowlists fail closed.
        if (action is not ("list_windows" or "wait" or "revoke_lease") && !resolvedTarget)
        {
            var hasExplicitId = !string.IsNullOrWhiteSpace(args.WindowId) || args.Pid is not null;
            if ((hasExplicitId || policy.CuaAllowedApps.Count > 0 || !string.IsNullOrWhiteSpace(args.App))
                && await driver.SupportsToolAsync("list_windows", linked.Token).ConfigureAwait(false))
            {
                using var refreshDoc = JsonDocument.Parse("{}");
                CuaMcpCallResult refreshRes;
                try
                {
                    refreshRes = await driver.CallToolAsync("list_windows", refreshDoc.RootElement, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    return Error(
                        request.CallKey,
                        NodeToolErrorCode.TimedOut,
                        string.Create(CultureInfo.InvariantCulture, $"device_cua action '{action}' timed out after {timeoutSecs} seconds."));
                }

                if (refreshRes.Ok)
                    _ = IndexAndFilterWindowsOutput(refreshRes.Text);

                (policyDenied, eval, resolvedTarget) = EvaluateTargetPolicy(action, args, refreshed: true);
                if (policyDenied is not null)
                    return Error(request.CallKey, policyDenied.Value.Code, policyDenied.Value.Message);
            }
        }

        // Global OS chords (hotkey/press_key without pid/window_id): resolve the desktop shell window
        // (e.g. "Program Manager" / explorer.exe on Windows, Finder on macOS) when cua-driver requires pid.
        var effectiveArgs = args;
        if (action is "hotkey" or "press_key"
            && args.Pid is null
            && string.IsNullOrWhiteSpace(args.WindowId)
            && await driver.SupportsToolAsync("list_windows", linked.Token).ConfigureAwait(false))
        {
            if (FindDesktopShellTarget() is null)
            {
                using var shellRefreshDoc = JsonDocument.Parse("{}");
                CuaMcpCallResult shellRefreshRes;
                try
                {
                    shellRefreshRes = await driver.CallToolAsync("list_windows", shellRefreshDoc.RootElement, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    return Error(
                        request.CallKey,
                        NodeToolErrorCode.TimedOut,
                        string.Create(CultureInfo.InvariantCulture, $"device_cua action '{action}' timed out after {timeoutSecs} seconds."));
                }

                if (shellRefreshRes.Ok)
                    _ = IndexAndFilterWindowsOutput(shellRefreshRes.Text);
            }

            if (FindDesktopShellTarget() is { } shellTarget)
            {
                var shellEval = policy.EvaluateCua(action, shellTarget.App, shellTarget.Title);
                if (shellEval.Decision == PolicyDecision.Deny)
                    return Error(request.CallKey, NodeToolErrorCode.AppBlocked, shellEval.Reason);

                effectiveArgs = args with
                {
                    Pid = shellTarget.Pid,
                    WindowId = shellTarget.WindowId,
                };
                resolvedTarget = true;
            }
        }

        var (mcpTool, mcpArgs) = BuildMcpCall(action, effectiveArgs, deliveryMode, omitAppWhenTargetResolved: resolvedTarget);
        CuaMcpCallResult result;
        try
        {
            result = await driver.CallToolAsync(mcpTool, mcpArgs, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Error(
                request.CallKey,
                NodeToolErrorCode.TimedOut,
                string.Create(CultureInfo.InvariantCulture, $"device_cua action '{action}' timed out after {timeoutSecs} seconds."));
        }

        if (!result.Ok)
        {
            return Error(
                request.CallKey,
                result.ErrorCode == NodeToolErrorCode.None ? NodeToolErrorCode.ProcessFailed : result.ErrorCode,
                NodeSecretScrubber.Scrub(result.ErrorMessage ?? $"device_cua action '{action}' failed.", ownToken));
        }

        var outputText = result.Text;
        if (action == "list_windows")
        {
            outputText = IndexAndFilterWindowsOutput(outputText);
        }
        else if (ContainsDeniedWindowMetadata(outputText))
        {
            return Error(
                request.CallKey,
                NodeToolErrorCode.AppBlocked,
                "Blocked sensitive or denied application window metadata returned by cua-driver.");
        }

        var scrubbed = NodeSecretScrubber.Scrub(outputText, ownToken);
        var (bounded, truncated) = TruncateUtf8(scrubbed, NodeLimits.MaxToolOutputBytes);

        if (result.ImageBytes is { Length: > 0 } pngBytes)
        {
            var content = string.IsNullOrWhiteSpace(bounded)
                ? string.Create(CultureInfo.InvariantCulture, $"Captured CUA window PNG ({pngBytes.Length} bytes).")
                : bounded;
            return new NodeToolResponse(
                request.CallKey,
                Ok: true,
                Content: content,
                Truncated: truncated,
                HasBinary: true,
                BinaryMediaType: result.ImageMediaType ?? "image/png",
                BinaryLength: pngBytes.Length)
            {
                BinaryData = pngBytes,
            };
        }

        return new NodeToolResponse(
            request.CallKey,
            Ok: true,
            Content: bounded,
            Truncated: truncated);
    }

    private ((NodeToolErrorCode Code, string Message)? Denied, PolicyEvaluation EffectiveEval, bool ResolvedTarget) EvaluateTargetPolicy(
        string action,
        DeviceCuaArgs args,
        bool refreshed)
    {
        // Fast-path Off check regardless of target metadata.
        if (policy.CuaPosture == NodeCuaPosture.Off)
        {
            var offEval = policy.EvaluateCua(action, args.App, null);
            return ((NodeToolErrorCode.PolicyOff, offEval.Reason), offEval, false);
        }

        WindowMetadata? byWin = !string.IsNullOrWhiteSpace(args.WindowId)
            && _knownWindows.TryGetValue("win:" + args.WindowId.Trim(), out var w)
            ? w
            : null;
        WindowMetadata? byPid = args.Pid is { } pid
            && _knownWindows.TryGetValue(string.Create(CultureInfo.InvariantCulture, $"pid:{pid}"), out var p)
            ? p
            : null;
        var resolvedTarget = byWin is not null || byPid is not null;

        // Check cached metadata first so hard-blocked or denied windows can never be spoofed via args.App.
        if (byWin is not null)
        {
            var winEval = policy.EvaluateCua(action, byWin.App, byWin.Title);
            if (winEval.Decision == PolicyDecision.Deny)
                return ((NodeToolErrorCode.AppBlocked, winEval.Reason), winEval, true);
        }

        if (byPid is not null)
        {
            var pidEval = policy.EvaluateCua(action, byPid.App, byPid.Title);
            if (pidEval.Decision == PolicyDecision.Deny)
                return ((NodeToolErrorCode.AppBlocked, pidEval.Reason), pidEval, true);
        }

        // Fail closed when cuaAllowedApps is active and an explicit window_id/pid could not be verified after refresh.
        if (refreshed
            && policy.CuaAllowedApps.Count > 0
            && (!string.IsNullOrWhiteSpace(args.WindowId) || args.Pid is not null)
            && !resolvedTarget)
        {
            var unverifiedEval = new PolicyEvaluation(PolicyDecision.Deny, null, "Target window_id/pid could not be verified against cuaAllowedApps.");
            return ((NodeToolErrorCode.AppBlocked, unverifiedEval.Reason), unverifiedEval, false);
        }

        // Also check explicitly passed args.App (and any cached window title for that app).
        var effectiveApp = byWin?.App ?? byPid?.App ?? args.App;
        var effectiveTitle = byWin?.Title ?? byPid?.Title;

        if (!resolvedTarget && !string.IsNullOrWhiteSpace(args.App))
        {
            foreach (var cached in _knownWindows.Values)
            {
                if (!string.IsNullOrWhiteSpace(cached.App)
                    && cached.App.Contains(args.App.Trim(), StringComparison.OrdinalIgnoreCase)
                    && policy.IsCuaAppDenied(cached.App, cached.Title))
                {
                    var cachedDeniedEval = policy.EvaluateCua(action, cached.App, cached.Title);
                    if (cachedDeniedEval.Decision == PolicyDecision.Deny)
                        return ((NodeToolErrorCode.AppBlocked, cachedDeniedEval.Reason), cachedDeniedEval, false);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(args.App))
        {
            var appEval = policy.EvaluateCua(action, args.App, effectiveTitle);
            if (appEval.Decision == PolicyDecision.Deny)
                return ((NodeToolErrorCode.AppBlocked, appEval.Reason), appEval, resolvedTarget);
        }

        var combinedEval = policy.EvaluateCua(action, effectiveApp, effectiveTitle);
        if (combinedEval.Decision == PolicyDecision.Deny)
            return ((NodeToolErrorCode.AppBlocked, combinedEval.Reason), combinedEval, resolvedTarget);

        return (null, combinedEval, resolvedTarget);
    }

    private async Task<NodeToolResponse?> AuthorizeExecutionAsync(
        NodeToolRequest request,
        string action,
        DeviceCuaArgs args,
        PolicyEvaluation eval,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        var targetLabel = DescribeTarget(args);

        if (eval.Decision == PolicyDecision.Ask)
        {
            var summary = $"Desktop control ({action}){targetLabel}";
            var detail = BuildApprovalDetail(action, args, isLease: false);
            return await PromptOnceAsync(request, summary, detail, onStatus, ct).ConfigureAwait(false);
        }

        if (policy.CuaPosture == NodeCuaPosture.Lease)
        {
            if (leaseManager.TryGetActive(out _))
                return null;

            await _leasePromptLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (leaseManager.TryGetActive(out _))
                    return null;

                var minutes = policy.CuaLeaseMinutes;
                var summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Grant {minutes}-minute desktop control lease (starting with {action}{targetLabel})");
                var detail = BuildApprovalDetail(action, args, isLease: true);
                var (failure, grantedMinutes) = await PromptOnceWithLeaseAsync(request, summary, detail, onStatus, ct).ConfigureAwait(false);
                if (failure is not null)
                    return failure;

                ct.ThrowIfCancellationRequested();
                // LeaseMinutes == 0 means "allow this single action once without opening a lease".
                if (grantedMinutes != 0)
                {
                    var effectiveMinutes = Math.Clamp(
                        grantedMinutes ?? minutes,
                        NodeLimits.MinCuaLeaseMinutes,
                        NodeLimits.MaxCuaLeaseMinutes);
                    leaseManager.Grant(TimeSpan.FromMinutes(effectiveMinutes), request.AgentName, args.Reason);
                }
                return null;
            }
            finally
            {
                _leasePromptLock.Release();
            }
        }

        return null;
    }

    private async Task<NodeToolResponse?> PromptOnceAsync(
        NodeToolRequest request,
        string summary,
        string detail,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        var (failure, _) = await PromptOnceWithLeaseAsync(request, summary, detail, onStatus, ct).ConfigureAwait(false);
        return failure;
    }

    private async Task<(NodeToolResponse? Failure, int? LeaseMinutes)> PromptOnceWithLeaseAsync(
        NodeToolRequest request,
        string summary,
        string detail,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        var approvalTimeout = TimeSpan.FromSeconds(policy.ApprovalTimeoutSeconds);
        Func<NodeApprovalPrompt, Task> onPrompted = async prompt =>
        {
            onLocalPrompt?.Invoke(prompt);
            if (onStatus is not null)
                await onStatus(new NodeToolStatusUpdate(request.CallKey, "awaiting_approval", summary, prompt.ApprovalId)).ConfigureAwait(false);
        };

        var outcome = approvals is LocalApprovalQueue queue
            ? await queue.RequestApprovalWithOutcomeAsync(
                request.CallKey, request.Tool, summary, path: null, detail: detail,
                request.AgentName, approvalTimeout, onPrompted, ct).ConfigureAwait(false)
            : new NodeApprovalOutcome(await approvals.RequestApprovalAsync(
                request.CallKey, request.Tool, summary, path: null, detail: detail,
                request.AgentName, approvalTimeout, onPrompted, ct).ConfigureAwait(false));

        if (onStatus is not null)
            await onStatus(new NodeToolStatusUpdate(request.CallKey, "running", summary)).ConfigureAwait(false);

        if (outcome.Decision != NodeApprovalDecision.AllowOnce)
        {
            return (Error(
                request.CallKey,
                NodeToolErrorCode.ApprovalDenied,
                "Desktop control (CUA) action was denied or timed out on the local device."), null);
        }

        return (null, outcome.LeaseMinutes);
    }

    private string DescribeTarget(DeviceCuaArgs args)
    {
        WindowMetadata? cached = null;
        if (!string.IsNullOrWhiteSpace(args.WindowId))
            _knownWindows.TryGetValue("win:" + args.WindowId.Trim(), out cached);
        else if (args.Pid is { } pid)
            _knownWindows.TryGetValue(string.Create(CultureInfo.InvariantCulture, $"pid:{pid}"), out cached);

        var app = cached?.App ?? args.App;
        if (!string.IsNullOrWhiteSpace(app))
            return $" on {app}";
        if (!string.IsNullOrWhiteSpace(args.WindowId))
            return $" on window {args.WindowId}";
        if (args.Pid is { } p)
            return string.Create(CultureInfo.InvariantCulture, $" on pid {p}");
        return "";
    }

    private string BuildApprovalDetail(string action, DeviceCuaArgs args, bool isLease)
    {
        var sb = new StringBuilder();
        if (isLease)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Grants temporary desktop control for {policy.CuaLeaseMinutes} minute(s). Revoke anytime with `meshstead-node cua revoke`."));
        }
        sb.AppendLine($"Action: {action}");
        if (!string.IsNullOrWhiteSpace(args.Reason))
            sb.AppendLine($"Reason: {args.Reason}");
        if (!string.IsNullOrWhiteSpace(args.Text))
        {
            var preview = args.Text.Length > 120 ? args.Text[..120] + "..." : args.Text;
            sb.AppendLine($"Text: {preview}");
        }
        return sb.ToString().TrimEnd();
    }

    private static string? ValidateActionArgs(string action, DeviceCuaArgs args) => action switch
    {
        "click" or "double_click" or "right_click" =>
            string.IsNullOrWhiteSpace(args.ElementToken) && (args.X is null || args.Y is null)
                ? $"Action '{action}' requires either \"element_token\" or both \"x\" and \"y\"."
                : null,

        "type" =>
            string.IsNullOrEmpty(args.Text)
                ? "Action 'type' requires non-empty \"text\"."
                : NodeSecretScrubber.ContainsRedactionMarker(args.Text)
                    ? NodeSecretScrubber.MaskedContent
                    : null,

        "press_key" =>
            string.IsNullOrWhiteSpace(args.Key)
                ? "Action 'press_key' requires non-empty \"key\"."
                : null,

        "hotkey" =>
            args.Keys is null || args.Keys.Count == 0 || args.Keys.All(string.IsNullOrWhiteSpace)
                ? "Action 'hotkey' requires a non-empty \"keys\" array."
                : null,

        "scroll" =>
            args.DeltaX is null && args.DeltaY is null
                ? "Action 'scroll' requires \"delta_x\" and/or \"delta_y\"."
                : null,

        "wait" =>
            args.Ms is < 0 or > 30_000
                ? "Action 'wait' requires \"ms\" between 0 and 30000."
                : null,

        _ => null,
    };

    private (string ToolName, JsonElement Arguments) BuildMcpCall(
        string action,
        DeviceCuaArgs args,
        string deliveryMode,
        bool omitAppWhenTargetResolved = false)
    {
        var toolName = action switch
        {
            "capture" => "get_window_state",
            _ => action,
        };

        // Fill pid from cached window metadata when caller passed only window_id.
        var effectivePid = args.Pid;
        if (effectivePid is null
            && !string.IsNullOrWhiteSpace(args.WindowId)
            && _knownWindows.TryGetValue("win:" + args.WindowId.Trim(), out var cachedMeta))
        {
            effectivePid = cachedMeta.Pid;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();

            if (action == "list_windows")
            {
                WriteOptionalString(writer, "app", args.App);
                WriteOptionalString(writer, "query", args.Query);
            }
            else if (action == "capture")
            {
                if (effectivePid is { } pid)
                    writer.WriteNumber("pid", pid);
                WriteWindowId(writer, args.WindowId);
                writer.WriteBoolean("include_screenshot", args.IncludeScreenshot ?? true);
                WriteOptionalString(writer, "query", args.Query);
                WriteOptionalString(writer, "since", args.Since);
            }
            else
            {
                if (effectivePid is { } pid)
                    writer.WriteNumber("pid", pid);
                WriteWindowId(writer, args.WindowId);
                if (!omitAppWhenTargetResolved)
                    WriteOptionalString(writer, "app", args.App);
                writer.WriteString("delivery_mode", deliveryMode);

                switch (action)
                {
                    case "capture":
                        writer.WriteBoolean("include_screenshot", args.IncludeScreenshot ?? true);
                        WriteOptionalString(writer, "since", args.Since);
                        break;

                    case "click":
                    case "double_click":
                    case "right_click":
                        WriteOptionalString(writer, "element_token", args.ElementToken);
                        if (args.X is { } x) writer.WriteNumber("x", x);
                        if (args.Y is { } y) writer.WriteNumber("y", y);
                        break;

                    case "type":
                        WriteOptionalString(writer, "element_token", args.ElementToken);
                        if (args.X is { } tx) writer.WriteNumber("x", tx);
                        if (args.Y is { } ty) writer.WriteNumber("y", ty);
                        writer.WriteString("text", args.Text ?? "");
                        if (args.Clear is { } clear) writer.WriteBoolean("clear", clear);
                        break;

                    case "press_key":
                        writer.WriteString("key", args.Key ?? "");
                        break;

                    case "hotkey":
                        writer.WritePropertyName("keys");
                        writer.WriteStartArray();
                        foreach (var k in args.Keys ?? [])
                        {
                            if (!string.IsNullOrWhiteSpace(k))
                                writer.WriteStringValue(k);
                        }
                        writer.WriteEndArray();
                        break;

                    case "scroll":
                        WriteOptionalString(writer, "element_token", args.ElementToken);
                        if (args.X is { } sx) writer.WriteNumber("x", sx);
                        if (args.Y is { } sy) writer.WriteNumber("y", sy);
                        if (args.DeltaX is { } dx) writer.WriteNumber("delta_x", dx);
                        if (args.DeltaY is { } dy) writer.WriteNumber("delta_y", dy);
                        break;
                }
            }

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.ToArray());
        return (toolName, doc.RootElement.Clone());
    }

    private string IndexAndFilterWindowsOutput(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return rawText;

        // First try structured JSON (either top-level array or object containing "windows" array).
        try
        {
            using var doc = JsonDocument.Parse(rawText);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                return FilterJsonWindowArray(root);
            }

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("windows", out var windowsProp) && windowsProp.ValueKind == JsonValueKind.Array)
            {
                using var ms = new MemoryStream();
                using (var writer = new Utf8JsonWriter(ms))
                {
                    writer.WriteStartObject();
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, "windows", StringComparison.Ordinal))
                        {
                            writer.WritePropertyName("windows");
                            WriteFilteredWindowArray(writer, prop.Value);
                        }
                        else
                        {
                            prop.WriteTo(writer);
                        }
                    }
                    writer.WriteEndObject();
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
        catch (JsonException)
        {
            // Fall through to plain-text line filtering.
        }

        // Plain-text fallback: parse real cua-driver lines into _knownWindows and drop blocked/overlay windows.
        var lines = rawText.Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            var match = PlainTextWindowLineRegex().Match(line);
            if (match.Success)
            {
                var app = match.Groups["app"].Value.Trim();
                var title = match.Groups["title"].Value;
                var winId = match.Groups["win"].Value.Trim();
                int? parsedPid = int.TryParse(match.Groups["pid"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;

                var meta = new WindowMetadata(app, title, parsedPid, string.IsNullOrWhiteSpace(winId) ? null : winId);
                if (!string.IsNullOrWhiteSpace(winId))
                    _knownWindows["win:" + winId] = meta;
                if (parsedPid is { } pidVal)
                    _knownWindows[string.Create(CultureInfo.InvariantCulture, $"pid:{pidVal}")] = meta;

                if (policy.IsCuaAppDenied(app, title) || IsOverlayWindow(app, title))
                    continue;
            }
            else if (policy.IsCuaAppDenied(line, line) || IsOverlayWindow(line, line))
            {
                continue;
            }

            kept.Add(line);
        }
        return string.Join('\n', kept);
    }

    private WindowMetadata? FindDesktopShellTarget()
    {
        WindowMetadata? fallbackShell = null;
        foreach (var entry in _knownWindows)
        {
            if (!entry.Key.StartsWith("win:", StringComparison.OrdinalIgnoreCase))
                continue;
            var meta = entry.Value;
            if (meta.Pid is null || string.IsNullOrWhiteSpace(meta.WindowId))
                continue;
            if (policy.IsCuaAppDenied(meta.App, meta.Title) || IsOverlayWindow(meta.App, meta.Title))
                continue;

            if (string.Equals(meta.Title, "Program Manager", StringComparison.OrdinalIgnoreCase)
                || string.Equals(meta.App, "Finder", StringComparison.OrdinalIgnoreCase))
            {
                return meta;
            }

            if (fallbackShell is null
                && !string.IsNullOrWhiteSpace(meta.App)
                && (meta.App.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
                    || meta.App.Equals("explorer", StringComparison.OrdinalIgnoreCase)))
            {
                fallbackShell = meta;
            }
        }
        return fallbackShell;
    }

    private static bool IsOverlayWindow(string? app, string? title) =>
        (!string.IsNullOrWhiteSpace(title) && title.Contains("Cua.AgentCursorOverlay", StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrWhiteSpace(app) && app.Contains("cua-driver", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(title) && title.Contains("Overlay", StringComparison.OrdinalIgnoreCase));

    private bool ContainsDeniedWindowMetadata(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(rawText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (IsWindowObjectDenied(doc.RootElement))
                return true;

            foreach (var nestedKey in (ReadOnlySpan<string>)["window", "target", "metadata"])
            {
                if (doc.RootElement.TryGetProperty(nestedKey, out var nested)
                    && nested.ValueKind == JsonValueKind.Object
                    && IsWindowObjectDenied(nested))
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON responses don't carry structured window metadata.
        }

        return false;
    }

    private bool IsWindowObjectDenied(JsonElement obj)
    {
        var app = ReadFirstStringProperty(obj, "app", "app_name", "appName", "process", "process_name", "owner", "owner_name");
        var title = ReadFirstStringProperty(obj, "title", "window_title", "windowTitle", "name");
        var windowId = ReadFirstStringOrNumberProperty(obj, "window_id", "windowId", "id", "hwnd");
        var pid = ReadFirstIntProperty(obj, "pid", "process_id", "processId");

        if (app is not null || title is not null)
        {
            var meta = new WindowMetadata(app, title, pid, string.IsNullOrWhiteSpace(windowId) ? null : windowId);
            if (!string.IsNullOrWhiteSpace(windowId))
                _knownWindows["win:" + windowId] = meta;
            if (pid is { } p)
                _knownWindows[string.Create(CultureInfo.InvariantCulture, $"pid:{p}")] = meta;

            if (policy.IsCuaAppDenied(app, title))
                return true;

            if (policy.CuaAllowedApps.Count > 0
                && policy.EvaluateCua("capture", app, title).Decision == PolicyDecision.Deny)
            {
                return true;
            }
        }

        return false;
    }

    private string FilterJsonWindowArray(JsonElement array)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
            WriteFilteredWindowArray(writer, array);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private void WriteFilteredWindowArray(Utf8JsonWriter writer, JsonElement array)
    {
        writer.WriteStartArray();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                item.WriteTo(writer);
                continue;
            }

            var app = ReadFirstStringProperty(item, "app", "app_name", "appName", "process", "process_name", "owner", "owner_name");
            var title = ReadFirstStringProperty(item, "title", "window_title", "windowTitle", "name");
            var windowId = ReadFirstStringOrNumberProperty(item, "window_id", "windowId", "id", "hwnd");
            var pid = ReadFirstIntProperty(item, "pid", "process_id", "processId");

            var meta = new WindowMetadata(app, title, pid, string.IsNullOrWhiteSpace(windowId) ? null : windowId);
            if (!string.IsNullOrWhiteSpace(windowId))
                _knownWindows["win:" + windowId] = meta;
            if (pid is { } p)
                _knownWindows[string.Create(CultureInfo.InvariantCulture, $"pid:{p}")] = meta;

            // Never expose hard-blocked, user-denied, or CUA overlay windows to the LLM.
            if (policy.IsCuaAppDenied(app, title) || IsOverlayWindow(app, title))
                continue;

            item.WriteTo(writer);
        }
        writer.WriteEndArray();
    }

    private static string? ReadFirstStringProperty(JsonElement obj, params string[] names)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                {
                    var val = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(val)) return val;
                }
            }
        }
        return null;
    }

    private static string? ReadFirstStringOrNumberProperty(JsonElement obj, params string[] names)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    var s = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
                }
                else if (prop.Value.ValueKind == JsonValueKind.Number)
                {
                    if (prop.Value.TryGetInt64(out var l))
                        return l.ToString(CultureInfo.InvariantCulture);
                    return prop.Value.GetDouble().ToString(CultureInfo.InvariantCulture);
                }
            }
        }
        return null;
    }

    private static int? ReadFirstIntProperty(JsonElement obj, params string[] names)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var i))
                    return i;
                if (prop.Value.ValueKind == JsonValueKind.String && int.TryParse(prop.Value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                    return parsed;
            }
        }
        return null;
    }

    private static void WriteOptionalString(Utf8JsonWriter writer, string propertyName, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            writer.WriteString(propertyName, value);
    }

    private static void WriteWindowId(Utf8JsonWriter writer, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var trimmed = value.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric)
            && (trimmed == "0" || !trimmed.StartsWith('0')))
        {
            writer.WriteNumber("window_id", numeric);
        }
        else
        {
            writer.WriteString("window_id", trimmed);
        }
    }

    private static (string Text, bool Truncated) TruncateUtf8(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text))
            return (text, false);

        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
            return (text, false);

        const string suffix = "\n... [truncated]";
        var suffixBytes = Encoding.UTF8.GetByteCount(suffix);
        var limit = Math.Max(0, maxBytes - suffixBytes);

        // Walk back to a UTF-8 character boundary so we never emit broken multi-byte sequences.
        while (limit > 0 && (bytes[limit] & 0b1100_0000) == 0b1000_0000)
            limit--;

        return (Encoding.UTF8.GetString(bytes, 0, limit) + suffix, true);
    }

    private static DeviceCuaArgs? ParseArgs(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize(json, NodeProtocolJsonContext.Default.DeviceCuaArgs);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static NodeToolResponse Error(string callKey, NodeToolErrorCode code, string message) =>
        new(callKey, Ok: false, Content: "", ErrorCode: code, ErrorMessage: message);
}
