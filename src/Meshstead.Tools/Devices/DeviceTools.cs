using System.Globalization;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Devices;

internal enum DeviceCapabilityRequirement
{
    None = 0,
    Files = 1,
    Shell = 2,
    Screen = 3,
    Cua = 4,
}

/// <summary>
/// Shared Wall-1 eligibility gate, device resolution, pause check, <see cref="PauseableBudget"/> /
/// <see cref="ITurnLeaseExtender"/> coordination, and <see cref="INodeApprovalNotifier"/> live banner
/// broadcasting during local <c>Ask</c> approval waits for all <c>device_*</c> tools.
/// </summary>
internal static class DeviceToolRunner
{
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan WriteTimeout = ToolLimits.Ordinary;
    public static readonly TimeSpan ExecTimeout = ToolRegistry.MaxTimeout;
    public static readonly TimeSpan ScreenshotTimeout = TimeSpan.FromSeconds(60);
    public const int MaxExecCommandBytes = 32 * 1024;
    public const int MaxExecTimeoutSeconds = 600;
    public const int MaxScreenshotBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan LocalApprovalWindow = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan LeaseMargin = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxTotalExecution = TimeSpan.FromSeconds(630);

    public sealed record ResolvedDeviceCall(NodeBridgeDevice Device, string ArgumentsJson);

    public static async Task<(IReadOnlyList<NodeBridgeDevice>? Devices, string? Error)> CheckWall1EligibilityAsync(
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        var callScope = services.GetService<ToolCallScope>();
        if (callScope?.ParentSubagentRunId is not null || (callScope?.DelegationDepth ?? 0) != 0)
            return (null, NodeAccess.PrivateRoomOnlyRefusal);

        var session = services.GetRequiredService<IQuerySession>();
        var batch = session.CreateBatchQuery();
        var roomRead = batch.Load<Room>(ctx.Room.Value);
        var speakerRead = batch.Load<Person>(ctx.Speaker.Value);
        var orgRead = batch.Load<Organization>(ctx.Org.Value);
        await batch.Execute(ct).ConfigureAwait(false);

        var room = await roomRead.ConfigureAwait(false);
        var speaker = await speakerRead.ConfigureAwait(false);
        var org = await orgRead.ConfigureAwait(false);

        if (org is not null && !org.AllowPersonalDevices)
            return (null, NodeAccess.OrgDisabledRefusal);

        if (!NodeAccess.IsEligibleTurn(ctx, room, speaker, org, callScope?.ParentSubagentRunId, callScope?.DelegationDepth ?? 0))
            return (null, NodeAccess.PrivateRoomOnlyRefusal);

        var bridge = services.GetService<INodeBridge>() ?? NullNodeBridge.Instance;
        var devices = bridge.GetAvailableDevices(ctx.Org.Value, ctx.Speaker.Value);
        if (devices.Count == 0)
            return (null, "No paired device is currently online. Run `meshstead-node run` on your computer first.");

        return (devices, null);
    }

    public static async Task<(ResolvedDeviceCall? Resolved, string? Error)> PrepareAsync(
        ToolCall call,
        TurnContext ctx,
        IServiceProvider services,
        DeviceCapabilityRequirement requirement,
        CancellationToken ct)
    {
        var (devices, eligibilityError) = await CheckWall1EligibilityAsync(ctx, services, ct).ConfigureAwait(false);
        if (eligibilityError is not null || devices is null)
            return (null, eligibilityError ?? NodeAccess.PrivateRoomOnlyRefusal);

        string? requestedDevice = null;
        if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return (null, "The arguments must be a JSON object.");
                if (doc.RootElement.TryGetProperty("device", out var devEl) && devEl.ValueKind == JsonValueKind.String)
                {
                    var s = devEl.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s)) requestedDevice = s;
                }

                // Wall-3 redacted-secret clobber guard: refuse writing secret-redaction placeholders back to disk.
                if (call.Tool == DeviceWriteFileTool.Name
                    && doc.RootElement.TryGetProperty("content", out var contentEl)
                    && contentEl.ValueKind == JsonValueKind.String
                    && HoldsRedactionMarker(contentEl.GetString()))
                {
                    return (null, WriteFileTool.MaskedContent);
                }
                if (call.Tool == DeviceEditFileTool.Name)
                {
                    if ((doc.RootElement.TryGetProperty("old_text", out var oldEl) && oldEl.ValueKind == JsonValueKind.String && HoldsRedactionMarker(oldEl.GetString()))
                        || (doc.RootElement.TryGetProperty("new_text", out var newEl) && newEl.ValueKind == JsonValueKind.String && HoldsRedactionMarker(newEl.GetString())))
                    {
                        return (null, WriteFileTool.MaskedContent);
                    }
                }
            }
            catch (JsonException)
            {
                return (null, "The arguments were not valid JSON.");
            }
        }

        NodeBridgeDevice? chosen;
        if (requestedDevice is not null)
        {
            chosen = devices.FirstOrDefault(d =>
                (Guid.TryParse(requestedDevice, out var id) && d.DeviceId == id)
                || string.Equals(d.Slug, requestedDevice, StringComparison.OrdinalIgnoreCase)
                || string.Equals(d.Name, requestedDevice, StringComparison.OrdinalIgnoreCase));
            if (chosen is null)
            {
                var names = string.Join(", ", devices.Select(d => $"{d.Name} ({d.Slug})"));
                return (null, $"No online paired device matched \"{requestedDevice}\". Available: {names}.");
            }
        }
        else if (devices.Count == 1)
        {
            chosen = devices[0];
        }
        else
        {
            var names = string.Join(", ", devices.Select(d => $"{d.Name} ({d.Slug})"));
            return (null, $"Multiple paired devices are online ({names}). Specify \"device\" with the device slug or ID.");
        }

        if (chosen.Paused)
            return (null, $"Device '{chosen.Name}' is currently paused. Resume it in the chat header or Settings → Devices to use local tools.");

        if (requirement == DeviceCapabilityRequirement.Files && chosen.FilesPosture == NodeBridgeFilesPosture.Off)
            return (null, $"Local file access is disabled on '{chosen.Name}' (policy files: Off).");

        if (requirement == DeviceCapabilityRequirement.Shell && chosen.ShellPosture == NodeBridgeShellPosture.Off)
            return (null, $"Local shell execution is disabled on '{chosen.Name}' (policy shell: Off).");

        if (requirement == DeviceCapabilityRequirement.Screen && chosen.ScreenPosture == NodeBridgeScreenPosture.Off)
            return (null, $"Local screen capture is disabled on '{chosen.Name}' (policy screen: Off). Opt in locally with `meshstead-node policy set-screen ask`.");

        if (requirement == DeviceCapabilityRequirement.Cua && chosen.CuaPosture == NodeBridgeCuaPosture.Off)
            return (null, $"Local desktop control (CUA) is disabled on '{chosen.Name}' (policy cua: Off). Opt in locally with `meshstead-node policy set-cua lease` and check setup with `meshstead-node cua doctor`.");

        return (new ResolvedDeviceCall(chosen, call.ArgumentsJson), null);
    }

    internal static string? SlugifyDeviceName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            return null;
        var slug = new StringBuilder(32);
        var lastHyphen = false;
        foreach (var ch in deviceName)
        {
            if (slug.Length >= 24) break;
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                slug.Append(ch);
                lastHyphen = false;
            }
            else if (ch is >= 'A' and <= 'Z')
            {
                slug.Append((char)(ch + 32));
                lastHyphen = false;
            }
            else if (slug.Length > 0 && !lastHyphen)
            {
                slug.Append('-');
                lastHyphen = true;
            }
        }
        var stem = slug.ToString().Trim('-');
        return string.IsNullOrEmpty(stem) ? null : stem;
    }

    public static async Task<(NodeBridgeCallResult? Result, string? Error, NodeBridgeDevice? Device)> InvokeRawAsync(
        ToolCall call,
        TurnContext ctx,
        IServiceProvider services,
        DeviceCapabilityRequirement requirement,
        CancellationToken ct,
        IReadOnlyList<string>? dangerWarnings = null)
    {
        var (resolved, error) = await PrepareAsync(call, ctx, services, requirement, ct).ConfigureAwait(false);
        if (error is not null || resolved is null)
            return (null, error ?? NodeAccess.PrivateRoomOnlyRefusal, null);

        return await InvokeDeviceAsync(resolved, call, ctx, services, ct, dangerWarnings).ConfigureAwait(false);
    }

    public static async Task<(NodeBridgeCallResult? Result, string? Error, NodeBridgeDevice? Device)> InvokeDeviceAsync(
        ResolvedDeviceCall resolved,
        ToolCall call,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct,
        IReadOnlyList<string>? dangerWarnings = null)
    {

        var bridge = services.GetService<INodeBridge>() ?? NullNodeBridge.Instance;
        var approvalNotifier = services.GetService<INodeApprovalNotifier>() ?? NullNodeApprovalNotifier.Instance;
        var callScope = services.GetService<ToolCallScope>();
        var leaseExtender = services.GetService<ITurnLeaseExtender>();
        var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;

        var turnId = callScope?.TurnId ?? ctx.Turn.Value;
        var callId = string.IsNullOrEmpty(callScope?.CallId) ? call.CallId : callScope.CallId;
        var callKey = $"{turnId:N}:{callId}";
        var budget = callScope?.Budget > TimeSpan.Zero ? callScope.Budget : ReadTimeout;

        IDisposable? suspendedBudget = null;
        var budgetLock = new object();
        var emittedAwaiting = 0;
        var lastSummary = $"Run {call.Tool}";
        string? lastApprovalId = null;

        void ResumeIfSuspended()
        {
            IDisposable? toDispose;
            lock (budgetLock)
            {
                toDispose = suspendedBudget;
                suspendedBudget = null;
            }
            toDispose?.Dispose();
        }

        async Task OnStatusAsync(NodeBridgeStatusUpdate status)
        {
            if (string.Equals(status.State, "awaiting_approval", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(status.Summary))
                    lastSummary = status.Summary;
                lastApprovalId = status.ApprovalId;

                if (callScope is not null)
                {
                    var totalSuspended = callScope.TotalSuspended;
                    if (budget + totalSuspended + LocalApprovalWindow + LeaseMargin < MaxTotalExecution)
                    {
                        IDisposable? handle = null;
                        lock (budgetLock)
                        {
                            if (suspendedBudget is null && callScope.TrySuspendBudget(out handle))
                                suspendedBudget = handle;
                        }

                        if (handle is not null && leaseExtender is not null)
                        {
                            var remaining = callScope.RemainingBudget;
                            var newCallsEndBy = clock.GetUtcNow() + LocalApprovalWindow + remaining + LeaseMargin;
                            await leaseExtender.ExtendAsync(ctx.Thread.Value, turnId, callId, newCallsEndBy, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                }

                Volatile.Write(ref emittedAwaiting, 1);
                await approvalNotifier.NotifyAsync(new NodeApprovalBanner(
                    ctx.Thread.Value,
                    turnId,
                    ctx.Room.Value,
                    ctx.Org.Value,
                    ctx.Speaker.Value,
                    resolved.Device.DeviceId,
                    resolved.Device.Name,
                    callKey,
                    call.Tool,
                    lastSummary,
                    "awaiting_approval",
                    lastApprovalId), CancellationToken.None).ConfigureAwait(false);
            }
            else if (string.Equals(status.State, "running", StringComparison.OrdinalIgnoreCase))
            {
                ResumeIfSuspended();
                if (Interlocked.Exchange(ref emittedAwaiting, 0) != 0)
                {
                    await approvalNotifier.NotifyAsync(new NodeApprovalBanner(
                        ctx.Thread.Value,
                        turnId,
                        ctx.Room.Value,
                        ctx.Org.Value,
                        ctx.Speaker.Value,
                        resolved.Device.DeviceId,
                        resolved.Device.Name,
                        callKey,
                        call.Tool,
                        lastSummary,
                        "running",
                        lastApprovalId), CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        try
        {
            var req = new NodeBridgeCallRequest(
                resolved.Device.DeviceId,
                ctx,
                callKey,
                call.Tool,
                resolved.ArgumentsJson,
                ctx.Agent.Value,
                (int)Math.Ceiling(budget.TotalSeconds),
                callScope?.ParentSubagentRunId,
                callScope?.DelegationDepth ?? 0,
                dangerWarnings);

            var result = await bridge.InvokeAsync(req, OnStatusAsync, ct).ConfigureAwait(false);
            return (result, null, resolved.Device);
        }
        finally
        {
            ResumeIfSuspended();
            if (Interlocked.Exchange(ref emittedAwaiting, 0) != 0)
            {
                try
                {
                    await approvalNotifier.NotifyAsync(new NodeApprovalBanner(
                        ctx.Thread.Value,
                        turnId,
                        ctx.Room.Value,
                        ctx.Org.Value,
                        ctx.Speaker.Value,
                        resolved.Device.DeviceId,
                        resolved.Device.Name,
                        callKey,
                        call.Tool,
                        lastSummary,
                        "completed",
                        lastApprovalId), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    public static async Task<ToolResult> InvokeAsync(
        ToolCall call,
        TurnContext ctx,
        IServiceProvider services,
        DeviceCapabilityRequirement requirement,
        CancellationToken ct,
        IReadOnlyList<string>? dangerWarnings = null)
    {
        var visibility = Visibility.Of(Scope.Person(ctx.Speaker));
        var (result, error, _) = await InvokeRawAsync(call, ctx, services, requirement, ct, dangerWarnings).ConfigureAwait(false);
        if (error is not null || result is null)
            return ToolResult.Fail(error ?? NodeAccess.PrivateRoomOnlyRefusal, visibility);
        if (!result.Ok)
            return ToolResult.Fail(result.ErrorMessage ?? $"Device tool '{call.Tool}' failed ({result.ErrorCode ?? "unknown"}).", visibility);
        return ToolResult.Ok(result.Content, visibility);
    }

    internal static bool HoldsRedactionMarker(string? text) =>
        !string.IsNullOrEmpty(text)
        && (WriteFileTool.HoldsHidden(text)
            || text.Contains("[output not checked]", StringComparison.Ordinal));
}

/// <summary><c>device_status</c>: reports OS, architecture, coarse policy posture, and allowed roots of a paired local device.</summary>
public sealed class DeviceStatusTool : ITool
{
    public const string Name = "device_status";

    private const string Schema =
        """{"type":"object","properties":{"device":{"type":"string","description":"Optional paired device slug or ID. Required only when multiple devices are online."}}}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Checks the status, OS, policy posture, and allowed local roots of a paired personal device connected via meshstead-node. Available only in your private 1-on-1 chat.",
        Schema,
        ToolEffect.Read,
        DeviceToolRunner.ReadTimeout,
        Group: ToolGroups.Device);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, DeviceCapabilityRequirement.None, ct).ConfigureAwait(false);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        DeviceToolRunner.InvokeAsync(call, ctx, services, DeviceCapabilityRequirement.None, ct);
}

/// <summary><c>device_list_files</c>: lists files and subdirectories on a paired local device subject to local <c>policy.json</c>.</summary>
public sealed class DeviceListFilesTool : ITool
{
    public const string Name = "device_list_files";

    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"Directory path on the paired device (absolute or ~/...). Omit when a single allowed root is configured."},"recursive":{"type":"boolean","description":"List subdirectories recursively. Defaults to false."},"max_entries":{"type":"integer","minimum":1,"maximum":500,"description":"Maximum entries to return (default 200, max 500)."},"device":{"type":"string","description":"Optional paired device slug or ID. Required only when multiple devices are online."}}}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Lists files and directories on the user's paired local device (subject to the device's local policy.json). Available only in a private 1-on-1 chat.",
        Schema,
        ToolEffect.Read,
        DeviceToolRunner.ReadTimeout,
        Group: ToolGroups.Device);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, DeviceCapabilityRequirement.Files, ct).ConfigureAwait(false);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        DeviceToolRunner.InvokeAsync(call, ctx, services, DeviceCapabilityRequirement.Files, ct);
}

/// <summary><c>device_read_file</c>: reads paged UTF-8 text lines from a file on a paired local device subject to local <c>policy.json</c>.</summary>
public sealed class DeviceReadFileTool : ITool
{
    public const string Name = "device_read_file";

    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"File path on the paired device (absolute or ~/...)."},"start_line":{"type":"integer","minimum":1,"description":"First 1-based line number to read. Defaults to 1."},"max_lines":{"type":"integer","minimum":1,"maximum":2000,"description":"Maximum lines to read. Defaults to 400."},"device":{"type":"string","description":"Optional paired device slug or ID. Required only when multiple devices are online."}},"required":["path"]}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Reads a UTF-8 text file on the user's paired local device a page at a time (subject to local policy.json and secret scrubbing). Available only in a private 1-on-1 chat.",
        Schema,
        ToolEffect.Read,
        DeviceToolRunner.ReadTimeout,
        Group: ToolGroups.Device);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, DeviceCapabilityRequirement.Files, ct).ConfigureAwait(false);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        DeviceToolRunner.InvokeAsync(call, ctx, services, DeviceCapabilityRequirement.Files, ct);
}

/// <summary><c>device_edit_file</c>: exact search-and-replace edit on a paired local device subject to local <c>policy.json</c>.</summary>
public sealed class DeviceEditFileTool : ITool
{
    public const string Name = "device_edit_file";

    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"File path on the paired device (absolute or ~/...)."},"old_text":{"type":"string","description":"Exact text to replace."},"new_text":{"type":"string","description":"Replacement text."},"replace_all":{"type":"boolean","description":"Replace all occurrences instead of requiring a unique match. Defaults to false."},"device":{"type":"string","description":"Optional paired device slug or ID. Required only when multiple devices are online."}},"required":["path","old_text","new_text"]}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Edits part of a text file on the user's paired local device using exact search-and-replace (subject to local policy.json). Available only in a private 1-on-1 chat.",
        Schema,
        ToolEffect.Write,
        DeviceToolRunner.WriteTimeout,
        Group: ToolGroups.Device);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, DeviceCapabilityRequirement.Files, ct).ConfigureAwait(false);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        DeviceToolRunner.InvokeAsync(call, ctx, services, DeviceCapabilityRequirement.Files, ct);
}

/// <summary><c>device_write_file</c>: writes a UTF-8 text file on a paired local device subject to local <c>policy.json</c>.</summary>
public sealed class DeviceWriteFileTool : ITool
{
    public const string Name = "device_write_file";

    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"File path on the paired device (absolute or ~/...)."},"content":{"type":"string","description":"Full UTF-8 text content to write."},"create_directories":{"type":"boolean","description":"Create missing parent directories inside allowed roots. Defaults to false."},"device":{"type":"string","description":"Optional paired device slug or ID. Required only when multiple devices are online."}},"required":["path","content"]}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Creates or overwrites a UTF-8 text file on the user's paired local device (subject to local policy.json). Available only in a private 1-on-1 chat.",
        Schema,
        ToolEffect.Write,
        DeviceToolRunner.WriteTimeout,
        Group: ToolGroups.Device);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, DeviceCapabilityRequirement.Files, ct).ConfigureAwait(false);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        DeviceToolRunner.InvokeAsync(call, ctx, services, DeviceCapabilityRequirement.Files, ct);
}

/// <summary>
/// <c>device_exec</c>: runs a shell command on the user's paired local device via <c>ToolSends.LongQueue</c> (<c>630s</c> max).
/// Strictly omits any <c>secrets</c> property. Implements the role-split single-prompt model:
/// when local <c>shell</c> posture is <c>Allow</c>, <see cref="DangerousCommands.Check"/> raises a standard server
/// Approval Card (preserving <see cref="ApprovalAuthority.YoloHardlineKeys"/>); when <c>Ask</c>, skips the server
/// card and prompts once locally while suspending budget and broadcasting a live chat status banner.
/// </summary>
public sealed class DeviceExecTool : ITool
{
    public const string Name = "device_exec";

    // Strictly NO "secrets" property — server Vault / UserSecret values never cross /hubs/node.
    private const string Schema =
        """{"type":"object","properties":{"command":{"type":"string","description":"The shell command to run on the paired local device."},"working_directory":{"type":"string","description":"Optional working directory on the paired device (absolute or ~/...)."},"timeout_seconds":{"type":"integer","minimum":1,"maximum":600,"description":"Optional timeout in seconds (1 to 600)."},"device":{"type":"string","description":"Optional paired device slug or ID. Required only when multiple devices are online."}},"required":["command"]}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Runs a shell command on the user's paired local device under its local policy.json, clean environment allowlist, process-group timeout teardown, and 256 KB output cap. Available only in a private 1-on-1 chat when local shell policy is Ask or Allow.",
        Schema,
        ToolEffect.Write,
        DeviceToolRunner.ExecTimeout,
        Group: ToolGroups.Device);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (resolved, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, DeviceCapabilityRequirement.Shell, ct).ConfigureAwait(false);
        if (error is not null || resolved is null)
            return ApprovalNeed.Fails(error ?? NodeAccess.PrivateRoomOnlyRefusal);

        if (!TryReadArgs(call.ArgumentsJson, out var command, out var findings, out var argError))
            return ApprovalNeed.Fails(argError);

        // Role-split single-prompt UX:
        // - shell: Allow -> DangerousCommands triggers standard server Approval Card (preserving YoloHardlineKeys).
        // - shell: Ask   -> skip server card (zero double-prompt); user approves once locally with warnings shown.
        if (resolved.Device.ShellPosture == NodeBridgeShellPosture.Allow && findings.Count > 0)
            return CommandRun.Need(ctx, findings, command, "any local device command");

        return null;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var visibility = Visibility.Of(Scope.Person(ctx.Speaker));
        if (!TryReadArgs(call.ArgumentsJson, out _, out var findings, out var argError))
            return ToolResult.Fail(argError, visibility);

        IReadOnlyList<string>? warnings = findings.Count > 0
            ? findings.Select(f => f.Reason).ToList()
            : null;

        return await DeviceToolRunner.InvokeAsync(
            call,
            ctx,
            services,
            DeviceCapabilityRequirement.Shell,
            ct,
            dangerWarnings: warnings).ConfigureAwait(false);
    }

    private static bool TryReadArgs(
        string? argumentsJson,
        out string command,
        out IReadOnlyList<DangerFinding> findings,
        out string error)
    {
        command = "";
        findings = [];
        error = "";

        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            error = "Give the command to run in \"command\".";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "The arguments must be a JSON object.";
                return false;
            }

            // Strictly refuse any "secrets" property on device_exec.
            if (doc.RootElement.TryGetProperty("secrets", out var secretsEl) && secretsEl.ValueKind != JsonValueKind.Null)
            {
                error = "device_exec does not accept a \"secrets\" parameter; server secrets never cross to local devices.";
                return false;
            }

            if (!doc.RootElement.TryGetProperty("command", out var cmdEl)
                || cmdEl.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(cmdEl.GetString()))
            {
                error = "Give the command to run in \"command\".";
                return false;
            }

            var text = cmdEl.GetString()!;
            if (DeviceToolRunner.HoldsRedactionMarker(text))
            {
                error = WriteFileTool.MaskedContent;
                return false;
            }

            if (Encoding.UTF8.GetByteCount(text) > DeviceToolRunner.MaxExecCommandBytes)
            {
                error = string.Create(CultureInfo.InvariantCulture, $"The command is over {DeviceToolRunner.MaxExecCommandBytes:N0} bytes.");
                return false;
            }

            if (doc.RootElement.TryGetProperty("working_directory", out var cwdEl)
                && cwdEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
            {
                error = "\"working_directory\" must be a string path.";
                return false;
            }

            if (doc.RootElement.TryGetProperty("timeout_seconds", out var timeoutEl)
                && timeoutEl.ValueKind != JsonValueKind.Null)
            {
                if (timeoutEl.ValueKind != JsonValueKind.Number
                    || !timeoutEl.TryGetInt32(out var secs)
                    || secs < 1
                    || secs > DeviceToolRunner.MaxExecTimeoutSeconds)
                {
                    error = string.Create(
                        CultureInfo.InvariantCulture,
                        $"\"timeout_seconds\" must be from 1 to {DeviceToolRunner.MaxExecTimeoutSeconds}.");
                    return false;
                }
            }

            command = text;
            findings = DangerousCommands.Check(text);
            return true;
        }
        catch (JsonException)
        {
            error = "The arguments were not valid JSON.";
            return false;
        }
    }
}

/// <summary>
/// <c>device_screenshot</c>: opt-in local screen capture (<c>screen: Off</c> by default in <c>policy.json</c>).
/// Captures a PNG on the user's paired device under Wall 1 + Wall 2 approval, strictly validates PNG magic bytes
/// via <see cref="ChatAttachmentPolicy"/>, enforces size and thread artifact quotas via <see cref="ChatArtifactStore"/>,
/// persists bytes in <see cref="IArtifactFileStore"/>, and attaches a <see cref="FileOutput"/> strictly scoped to
/// <see cref="Scope.Person"/> for the speaking user.
/// </summary>
public sealed class DeviceScreenshotTool : ITool
{
    public const string Name = "device_screenshot";

    private const string Schema =
        """{"type":"object","properties":{"display":{"type":"integer","minimum":1,"maximum":16,"description":"Optional 1-based display index to capture (defaults to primary display)."},"title":{"type":"string","description":"Optional short filename or title for the screenshot."},"device":{"type":"string","description":"Optional paired device slug or ID. Required only when multiple devices are online."}}}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Captures a standalone full-monitor PNG screenshot on the user's paired local device (governed by local policy.json screen: Ask or Allow; independent of cua policy — use device_cua for window-level CUA capture) and attaches it privately to this 1-on-1 chat.",
        Schema,
        ToolEffect.Write,
        DeviceToolRunner.ScreenshotTimeout,
        Group: ToolGroups.Device);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, DeviceCapabilityRequirement.Screen, ct).ConfigureAwait(false);
        if (error is not null)
            return ApprovalNeed.Fails(error);

        if (!TryReadArgs(call.ArgumentsJson, out _, out _, out var argError))
            return ApprovalNeed.Fails(argError);

        return null;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var visibility = Visibility.Of(Scope.Person(ctx.Speaker));
        if (!TryReadArgs(call.ArgumentsJson, out var requestedDisplay, out var requestedTitle, out var argError))
            return ToolResult.Fail(argError, visibility);

        var artifactSettings = services.GetService<ArtifactSettings>() ?? new ArtifactSettings();
        var chatArtifacts = services.GetService<ChatArtifactStore>();
        var files = services.GetService<IArtifactFileStore>();
        if (files is null)
            return ToolResult.Fail("Artifact storage is not configured on this server.", visibility);

        var (sharedThisTurn, used) = chatArtifacts is not null
            ? await chatArtifacts.UsageAsync(ctx.Thread.Value, ctx.Turn.Value, ct).ConfigureAwait(false)
            : (0, 0L);

        if (sharedThisTurn >= artifactSettings.MaxFilesPerTurn)
            return ToolResult.Fail($"This reply has already shared {FileRun.Number(artifactSettings.MaxFilesPerTurn)} files, the most one reply may share.", visibility);

        var remainingBytes = artifactSettings.MaxThreadBytes - used;
        if (remainingBytes <= 0)
            return ToolResult.Fail($"This conversation has reached its {FileSizes.Text(artifactSettings.MaxThreadBytes)} shared-file limit.", visibility);

        var (result, error, device) = await DeviceToolRunner.InvokeRawAsync(
            call,
            ctx,
            services,
            DeviceCapabilityRequirement.Screen,
            ct).ConfigureAwait(false);
        if (error is not null || result is null)
            return ToolResult.Fail(error ?? NodeAccess.PrivateRoomOnlyRefusal, visibility);
        if (!result.Ok)
            return ToolResult.Fail(result.ErrorMessage ?? $"Device tool '{Name}' failed ({result.ErrorCode ?? "unknown"}).", visibility);

        var imageBytes = result.BinaryData;
        if (imageBytes is not { Length: > 0 })
            return ToolResult.Fail("The paired device did not return PNG screenshot bytes.", visibility);

        var maxAllowed = Math.Min(DeviceToolRunner.MaxScreenshotBytes, Math.Min(artifactSettings.MaxFileBytes, remainingBytes));
        if (imageBytes.Length > maxAllowed)
        {
            return ToolResult.Fail(
                $"The captured screenshot ({FileSizes.Text(imageBytes.Length)}) exceeds the {FileSizes.Text(maxAllowed)} limit.",
                visibility);
        }

        // Strict PNG magic-byte verification via ChatAttachmentPolicy (never trusts declared MIME alone).
        await using (var verifyStream = new MemoryStream(imageBytes, writable: false))
        {
            var (validated, validationError) = await ChatAttachmentPolicy.ValidateAsync(
                verifyStream,
                "image/png",
                "screenshot.png",
                imageBytes.Length,
                ct).ConfigureAwait(false);
            if (validationError is not null || validated is not { MediaType: "image/png" })
            {
                return ToolResult.Fail(
                    validationError ?? "Screenshot bytes failed strict PNG signature validation.",
                    visibility);
            }
        }

        var id = ArtifactIds.New();
        try
        {
            await using var writeStream = new MemoryStream(imageBytes, writable: false);
            var stored = await files.WriteAsync(ctx.Thread.Value, id, writeStream, maxAllowed, ct).ConfigureAwait(false);
            if (stored is null)
                return ToolResult.Fail("The captured screenshot could not be stored within the file size limit.", visibility);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var logger = services.GetService<ILogger<DeviceScreenshotTool>>();
            logger?.LogWarning("device_screenshot call {CallId} could not persist PNG for thread {ThreadId}: {Error}",
                call.CallId, ctx.Thread.Value, ex.GetType().Name);
            return ToolResult.Fail("The captured screenshot could not be saved.", visibility);
        }

        var title = BuildTitle(requestedTitle, device?.Name, requestedDisplay);
        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Captured screenshot '{title}' ({FileSizes.Text(imageBytes.Length)}, image/png) from {device?.Name ?? "paired device"}. It renders automatically inline in your private chat; do not link it.");
        return ToolResult.Ok(summary, visibility) with
        {
            Outputs = [new FileOutput(id, title, "png")],
        };
    }

    private static string BuildTitle(string? requestedTitle, string? deviceName, int? display)
    {
        var fallback = display is > 1
            ? string.Create(CultureInfo.InvariantCulture, $"screenshot-display-{display.Value}.png")
            : "screenshot.png";
        if (!string.IsNullOrWhiteSpace(requestedTitle))
        {
            var cleaned = ArtifactTitles.Clean(requestedTitle, fallback);
            return cleaned.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                ? cleaned
                : $"{cleaned}.png";
        }

        if (DeviceToolRunner.SlugifyDeviceName(deviceName) is { } stem)
        {
            var candidate = display is > 1
                ? string.Create(CultureInfo.InvariantCulture, $"{stem}-display-{display.Value}.png")
                : $"{stem}-screenshot.png";
            return ArtifactTitles.Clean(candidate, fallback);
        }

        return fallback;
    }

    private static bool TryReadArgs(
        string? argumentsJson,
        out int? display,
        out string? title,
        out string error)
    {
        display = null;
        title = null;
        error = "";

        if (string.IsNullOrWhiteSpace(argumentsJson))
            return true;

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "The arguments must be a JSON object.";
                return false;
            }

            if (doc.RootElement.TryGetProperty("display", out var dispEl) && dispEl.ValueKind != JsonValueKind.Null)
            {
                if (dispEl.ValueKind != JsonValueKind.Number || !dispEl.TryGetInt32(out var d) || d < 1 || d > 16)
                {
                    error = "\"display\" must be an integer between 1 and 16.";
                    return false;
                }
                display = d;
            }

            if (doc.RootElement.TryGetProperty("title", out var titleEl) && titleEl.ValueKind != JsonValueKind.Null)
            {
                if (titleEl.ValueKind != JsonValueKind.String)
                {
                    error = "\"title\" must be a string.";
                    return false;
                }
                var t = titleEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(t))
                {
                    if (t.Length > 100)
                    {
                        error = "\"title\" may not exceed 100 characters.";
                        return false;
                    }
                    title = t;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            error = "The arguments were not valid JSON.";
            return false;
        }
    }
}

/// <summary>
/// <c>device_cua</c>: opt-in local desktop control via <c>cua-driver</c> MCP (<c>cua: Off</c> by default in <c>policy.json</c>).
/// Implements the role-split single-prompt design: local <c>meshstead-node</c> owns the <c>Lease</c>/<c>Ask</c> approval
/// dialog so there is never a double prompt. When a CUA action returns a Set-of-Marks PNG screenshot, validates strict PNG
/// magic bytes via <see cref="ChatAttachmentPolicy"/>, persists to <see cref="IArtifactFileStore"/>, and attaches a
/// <see cref="PromptImageOutput"/> by default (model-only vision inspection) or a <see cref="FileOutput"/> when
/// <c>share: true</c> is requested and under <see cref="ArtifactSettings.MaxFilesPerTurn"/>.
/// </summary>
public sealed class DeviceCuaTool : ITool
{
    public const string Name = "device_cua";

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

    private const string Schema =
        """{"type":"object","properties":{"action":{"type":"string","enum":["list_windows","capture","click","double_click","right_click","type","press_key","hotkey","scroll","wait","revoke_lease"],"description":"Desktop control action to execute via cua-driver."},"device":{"type":"string","description":"Optional paired device slug or ID. Required only when multiple devices are online."},"pid":{"type":"integer","description":"Target process ID from list_windows."},"window_id":{"type":"string","description":"Target window ID from list_windows."},"app":{"type":"string","description":"Target application name filter or identifier."},"query":{"type":"string","description":"Optional title or app filter for list_windows."},"include_screenshot":{"type":"boolean","description":"Include an annotated Set-of-Marks PNG screenshot on capture. Defaults to true."},"since":{"type":"string","description":"Optional change token/revision from a prior capture for incremental diffs."},"element_token":{"type":"string","description":"Preferred Set-of-Marks element token from capture for click, type, or scroll."},"x":{"type":"number","description":"Fallback horizontal coordinate when element_token is unavailable."},"y":{"type":"number","description":"Fallback vertical coordinate when element_token is unavailable."},"text":{"type":"string","description":"Text to type for action 'type'."},"clear":{"type":"boolean","description":"Clear existing input before typing. Defaults to false."},"key":{"type":"string","description":"Key name for action 'press_key' (e.g. Enter, Tab, Escape)."},"keys":{"type":"array","items":{"type":"string"},"description":"Key combination for action 'hotkey' (e.g. ['Control','c'])."},"delta_x":{"type":"number","description":"Horizontal scroll delta for action 'scroll'."},"delta_y":{"type":"number","description":"Vertical scroll delta for action 'scroll'."},"delivery_mode":{"type":"string","enum":["background","foreground"],"description":"Input delivery mode. Defaults to 'background' to avoid stealing focus; pass 'foreground' only when required."},"ms":{"type":"integer","minimum":0,"maximum":30000,"description":"Wait duration in milliseconds for action 'wait' (0 to 30000)."},"reason":{"type":"string","description":"Short human-readable reason shown in the local lease/approval prompt or recorded on revoke_lease."},"share":{"type":"boolean","description":"When true, also renders a captured PNG inline in this private chat bubble (counts toward MaxFilesPerTurn). Defaults to false (model-only vision inspection)."}},"required":["action"]}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Controls desktop application windows on the user's paired local device via cua-driver MCP (governed by local policy.json cua: Ask or Lease, independent of screen policy). Start with list_windows, then capture for Set-of-Marks element tokens, and prefer element_token actions with default delivery_mode 'background'. 'Sent, effect not verified' means input was delivered without auto-capture (call capture to verify rather than retrying); hotkey/press_key may omit pid/window_id for global OS chords. Available only in a private 1-on-1 chat.",
        Schema,
        ToolEffect.Write,
        DeviceToolRunner.ScreenshotTimeout,
        Group: ToolGroups.Device);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, DeviceCapabilityRequirement.Cua, ct).ConfigureAwait(false);
        if (error is not null)
            return ApprovalNeed.Fails(error);

        if (!TryReadArgs(call.ArgumentsJson, out _, out _, out var argError))
            return ApprovalNeed.Fails(argError);

        // Role-split single-prompt design: local meshstead-node owns the Lease/Ask approval dialog,
        // so the server never shows a second approval card.
        return null;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var visibility = Visibility.Of(Scope.Person(ctx.Speaker));
        if (!TryReadArgs(call.ArgumentsJson, out var action, out var share, out var argError))
            return ToolResult.Fail(argError, visibility);

        var (result, error, device) = await DeviceToolRunner.InvokeRawAsync(
            call,
            ctx,
            services,
            DeviceCapabilityRequirement.Cua,
            ct).ConfigureAwait(false);
        if (error is not null || result is null)
            return ToolResult.Fail(error ?? NodeAccess.PrivateRoomOnlyRefusal, visibility);
        if (!result.Ok)
            return ToolResult.Fail(result.ErrorMessage ?? $"Device tool '{Name}' failed ({result.ErrorCode ?? "unknown"}).", visibility);

        var imageBytes = result.BinaryData;
        if (imageBytes is not { Length: > 0 })
            return ToolResult.Ok(result.Content, visibility);

        var artifactSettings = services.GetService<ArtifactSettings>() ?? new ArtifactSettings();
        var chatArtifacts = services.GetService<ChatArtifactStore>();
        var files = services.GetService<IArtifactFileStore>();
        if (files is null)
            return ToolResult.Fail("Artifact storage is not configured on this server.", visibility);

        var (sharedThisTurn, used) = chatArtifacts is not null
            ? await chatArtifacts.UsageAsync(ctx.Thread.Value, ctx.Turn.Value, ct).ConfigureAwait(false)
            : (0, 0L);

        var remainingBytes = artifactSettings.MaxThreadBytes - used;
        if (remainingBytes <= 0)
            return ToolResult.Fail($"This conversation has reached its {FileSizes.Text(artifactSettings.MaxThreadBytes)} shared-file limit.", visibility);

        var attachAsFile = share && sharedThisTurn < artifactSettings.MaxFilesPerTurn;
        var maxAllowed = attachAsFile
            ? Math.Min(DeviceToolRunner.MaxScreenshotBytes, Math.Min(artifactSettings.MaxFileBytes, remainingBytes))
            : Math.Min(
                DeviceToolRunner.MaxScreenshotBytes,
                Math.Min(Math.Min(artifactSettings.MaxPromptAttachmentBytes, ToolOutputChecks.MaxPromptImageBytes), remainingBytes));

        if (imageBytes.Length > maxAllowed)
        {
            return ToolResult.Fail(
                $"The captured CUA screenshot ({FileSizes.Text(imageBytes.Length)}) exceeds the {FileSizes.Text(maxAllowed)} limit.",
                visibility);
        }

        // Strict PNG magic-byte verification via ChatAttachmentPolicy (never trusts declared MIME alone).
        await using (var verifyStream = new MemoryStream(imageBytes, writable: false))
        {
            var (validated, validationError) = await ChatAttachmentPolicy.ValidateAsync(
                verifyStream,
                "image/png",
                "cua-capture.png",
                imageBytes.Length,
                ct).ConfigureAwait(false);
            if (validationError is not null || validated is not { MediaType: "image/png" })
            {
                return ToolResult.Fail(
                    validationError ?? "CUA screenshot bytes failed strict PNG signature validation.",
                    visibility);
            }
        }

        var id = ArtifactIds.New();
        try
        {
            await using var writeStream = new MemoryStream(imageBytes, writable: false);
            var stored = await files.WriteAsync(ctx.Thread.Value, id, writeStream, maxAllowed, ct).ConfigureAwait(false);
            if (stored is null)
                return ToolResult.Fail("The captured CUA screenshot could not be stored within the file size limit.", visibility);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var logger = services.GetService<ILogger<DeviceCuaTool>>();
            logger?.LogWarning("device_cua call {CallId} could not persist PNG for thread {ThreadId}: {Error}",
                call.CallId, ctx.Thread.Value, ex.GetType().Name);
            return ToolResult.Fail("The captured CUA screenshot could not be saved.", visibility);
        }

        var title = BuildTitle(device?.Name, action);
        ToolOutput output = attachAsFile
            ? new FileOutput(id, title, "png")
            : new PromptImageOutput(id, title, "image/png");

        var content = string.IsNullOrWhiteSpace(result.Content)
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Captured CUA window PNG '{title}' ({FileSizes.Text(imageBytes.Length)}, image/png) from {device?.Name ?? "paired device"}.")
            : result.Content;
        if (share && !attachAsFile)
        {
            content += $"\n\n[Note: This reply already reached the {FileRun.Number(artifactSettings.MaxFilesPerTurn)} shared-file limit, so '{title}' was attached for vision inspection only.]";
        }

        return ToolResult.Ok(content, visibility) with
        {
            Outputs = [output],
        };
    }

    private static string BuildTitle(string? deviceName, string action)
    {
        var safeAction = string.IsNullOrWhiteSpace(action) ? "capture" : action.ToLowerInvariant().Replace('_', '-');
        var fallback = $"cua-{safeAction}.png";

        if (DeviceToolRunner.SlugifyDeviceName(deviceName) is { } stem)
            return ArtifactTitles.Clean($"{stem}-cua-{safeAction}.png", fallback);

        return ArtifactTitles.Clean(fallback, "cua-capture.png");
    }

    private static bool TryReadArgs(
        string? argumentsJson,
        out string action,
        out bool share,
        out string error)
    {
        action = "";
        share = false;
        error = "";

        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            error = "Provide \"action\" (list_windows, capture, click, double_click, right_click, type, press_key, hotkey, scroll, wait, revoke_lease).";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "The arguments must be a JSON object.";
                return false;
            }

            if (!doc.RootElement.TryGetProperty("action", out var actionEl)
                || actionEl.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(actionEl.GetString()))
            {
                error = "Provide \"action\" (list_windows, capture, click, double_click, right_click, type, press_key, hotkey, scroll, wait, revoke_lease).";
                return false;
            }

            var rawAction = actionEl.GetString()!.Trim().ToLowerInvariant();
            if (!SupportedActions.Contains(rawAction))
            {
                error = $"Unsupported device_cua action '{rawAction}'.";
                return false;
            }

            if (doc.RootElement.TryGetProperty("text", out var textEl)
                && textEl.ValueKind == JsonValueKind.String
                && DeviceToolRunner.HoldsRedactionMarker(textEl.GetString()))
            {
                error = WriteFileTool.MaskedContent;
                return false;
            }

            if (doc.RootElement.TryGetProperty("delivery_mode", out var dmEl) && dmEl.ValueKind != JsonValueKind.Null)
            {
                if (dmEl.ValueKind != JsonValueKind.String
                    || dmEl.GetString()?.Trim().ToLowerInvariant() is not ("background" or "foreground"))
                {
                    error = "\"delivery_mode\" must be \"background\" or \"foreground\".";
                    return false;
                }
            }

            if (doc.RootElement.TryGetProperty("ms", out var msEl) && msEl.ValueKind != JsonValueKind.Null)
            {
                if (msEl.ValueKind != JsonValueKind.Number || !msEl.TryGetInt32(out var ms) || ms < 0 || ms > 30_000)
                {
                    error = "\"ms\" must be an integer between 0 and 30000.";
                    return false;
                }
            }

            if (doc.RootElement.TryGetProperty("share", out var shareEl) && shareEl.ValueKind != JsonValueKind.Null)
            {
                if (shareEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "\"share\" must be a boolean.";
                    return false;
                }
                share = shareEl.GetBoolean();
            }

            action = rawAction;
            return true;
        }
        catch (JsonException)
        {
            error = "The arguments were not valid JSON.";
            return false;
        }
    }
}
