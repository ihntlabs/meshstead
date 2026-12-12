using System.Text.Json;
using Marten;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Devices;

/// <summary>
/// Shared Wall-1 eligibility gate, device resolution, and <see cref="PauseableBudget"/> /
/// <see cref="ITurnLeaseExtender"/> coordination during local <c>Ask</c> approval waits for all <c>device_*</c> tools.
/// </summary>
internal static class DeviceToolRunner
{
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan WriteTimeout = ToolLimits.Ordinary;
    private static readonly TimeSpan LocalApprovalWindow = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan LeaseMargin = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxTotalExecution = TimeSpan.FromSeconds(630);

    public sealed record ResolvedDeviceCall(NodeBridgeDevice Device, string ArgumentsJson);

    public static async Task<(ResolvedDeviceCall? Resolved, string? Error)> PrepareAsync(
        ToolCall call,
        TurnContext ctx,
        IServiceProvider services,
        bool requiresFilesEnabled,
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

        if (requiresFilesEnabled && chosen.FilesPosture == NodeBridgeFilesPosture.Off)
            return (null, $"Local file access is disabled on '{chosen.Name}' (policy files: Off).");

        return (new ResolvedDeviceCall(chosen, call.ArgumentsJson), null);
    }

    public static async Task<ToolResult> InvokeAsync(
        ToolCall call,
        TurnContext ctx,
        IServiceProvider services,
        bool requiresFilesEnabled,
        CancellationToken ct)
    {
        var visibility = Visibility.Of(Scope.Person(ctx.Speaker));
        var (resolved, error) = await PrepareAsync(call, ctx, services, requiresFilesEnabled, ct).ConfigureAwait(false);
        if (error is not null || resolved is null)
            return ToolResult.Fail(error ?? NodeAccess.PrivateRoomOnlyRefusal, visibility);

        var bridge = services.GetService<INodeBridge>() ?? NullNodeBridge.Instance;
        var callScope = services.GetService<ToolCallScope>();
        var leaseExtender = services.GetService<ITurnLeaseExtender>();
        var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;

        var turnId = callScope?.TurnId ?? ctx.Turn.Value;
        var callId = string.IsNullOrEmpty(callScope?.CallId) ? call.CallId : callScope.CallId;
        var callKey = $"{turnId:N}:{callId}";
        var budget = callScope?.Budget > TimeSpan.Zero ? callScope.Budget : ReadTimeout;

        IDisposable? suspendedBudget = null;
        var budgetLock = new object();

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
            }
            else if (string.Equals(status.State, "running", StringComparison.OrdinalIgnoreCase))
            {
                ResumeIfSuspended();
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
                callScope?.DelegationDepth ?? 0);

            var result = await bridge.InvokeAsync(req, OnStatusAsync, ct).ConfigureAwait(false);
            if (!result.Ok)
                return ToolResult.Fail(result.ErrorMessage ?? $"Device tool '{call.Tool}' failed ({result.ErrorCode ?? "unknown"}).", visibility);

            return ToolResult.Ok(result.Content, visibility);
        }
        finally
        {
            ResumeIfSuspended();
        }
    }

    private static bool HoldsRedactionMarker(string? text) =>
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
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, requiresFilesEnabled: false, ct).ConfigureAwait(false);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        DeviceToolRunner.InvokeAsync(call, ctx, services, requiresFilesEnabled: false, ct);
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
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, requiresFilesEnabled: true, ct).ConfigureAwait(false);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        DeviceToolRunner.InvokeAsync(call, ctx, services, requiresFilesEnabled: true, ct);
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
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, requiresFilesEnabled: true, ct).ConfigureAwait(false);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        DeviceToolRunner.InvokeAsync(call, ctx, services, requiresFilesEnabled: true, ct);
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
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, requiresFilesEnabled: true, ct).ConfigureAwait(false);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        DeviceToolRunner.InvokeAsync(call, ctx, services, requiresFilesEnabled: true, ct);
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
        var (_, error) = await DeviceToolRunner.PrepareAsync(call, ctx, services, requiresFilesEnabled: true, ct).ConfigureAwait(false);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        DeviceToolRunner.InvokeAsync(call, ctx, services, requiresFilesEnabled: true, ct);
}
