using System.Globalization;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Devices;

internal enum DeviceCapabilityRequirement
{
    None = 0,
    Files = 1,
    Shell = 2,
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
    public const int MaxExecCommandBytes = 32 * 1024;
    public const int MaxExecTimeoutSeconds = 600;
    private static readonly TimeSpan LocalApprovalWindow = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan LeaseMargin = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxTotalExecution = TimeSpan.FromSeconds(630);

    public sealed record ResolvedDeviceCall(NodeBridgeDevice Device, string ArgumentsJson);

    public static async Task<(ResolvedDeviceCall? Resolved, string? Error)> PrepareAsync(
        ToolCall call,
        TurnContext ctx,
        IServiceProvider services,
        DeviceCapabilityRequirement requirement,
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

        return (new ResolvedDeviceCall(chosen, call.ArgumentsJson), null);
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
        var (resolved, error) = await PrepareAsync(call, ctx, services, requirement, ct).ConfigureAwait(false);
        if (error is not null || resolved is null)
            return ToolResult.Fail(error ?? NodeAccess.PrivateRoomOnlyRefusal, visibility);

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
            if (!result.Ok)
                return ToolResult.Fail(result.ErrorMessage ?? $"Device tool '{call.Tool}' failed ({result.ErrorCode ?? "unknown"}).", visibility);

            return ToolResult.Ok(result.Content, visibility);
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
