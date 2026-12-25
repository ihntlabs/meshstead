using System.Collections.Concurrent;
using Meshstead.Devices;
using Meshstead.NodeProtocol;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Devices;

/// <summary>Live or grace-window companion workspace metadata advertised over <c>/hubs/node</c>.</summary>
public sealed record NodeConnectionSnapshot(
    Guid DeviceId,
    Guid OrgId,
    Guid PersonId,
    string Name,
    bool Online,
    bool InGraceWindow,
    bool Paused,
    NodeWorkspacePosture WorkspacePosture,
    bool AllowGitWorktrees,
    IReadOnlyList<NodeAdvertisedWorkspaceRoot> WorkspaceRoots,
    IReadOnlyList<NodeAdvertisedAgent>? AcpAgents = null,
    bool AllowGitClones = true,
    bool CloneOnly = false);

/// <summary>Live or recently-disconnected org-scoped headless <see cref="NodeDeviceKind.WorkspaceHost"/> node summary.</summary>
public sealed record WorkspaceHostOverlay(
    Guid DeviceId,
    Guid OrgId,
    string Name,
    string Slug,
    bool Online,
    bool InGraceWindow,
    bool Paused,
    NodeWorkspacePosture WorkspacePosture,
    bool AllowGitWorktrees,
    IReadOnlyList<NodeAdvertisedWorkspaceRoot> WorkspaceRoots,
    IReadOnlyList<NodeAdvertisedAgent> AcpAgents,
    string? Os = null,
    string? Arch = null,
    string? ClientVersion = null,
    DateTimeOffset? ConnectedAt = null,
    DateTimeOffset? DisconnectedAt = null,
    bool AllowGitClones = true,
    bool CloneOnly = false);

/// <summary>
/// Tracks live <c>/hubs/node</c> companion connections, holds a 60-second reconnect grace window
/// so brief Wi-Fi/SignalR blips do not bust Anthropic prompt caches, holds a 15-second mid-call
/// reconnect grace window for in-flight tool calls so buffered results deliver cleanly on reconnect,
/// tracks per-device pause state and active local-approval banners, and supports immediate socket
/// teardown on revoke, deactivation, or org kill-switch.
/// </summary>
public sealed class NodeConnectionRegistry
{
    public static readonly TimeSpan ReconnectGrace = TimeSpan.FromSeconds(NodeLimits.ReconnectGraceSeconds);
    public static readonly TimeSpan DefaultCallReconnectGrace = TimeSpan.FromSeconds(NodeLimits.ExecReconnectGraceSeconds);

    private readonly TimeProvider _clock;
    private readonly TimeSpan _callReconnectGrace;

    public NodeConnectionRegistry(TimeProvider clock) : this(clock, DefaultCallReconnectGrace)
    {
    }

    internal NodeConnectionRegistry(TimeProvider clock, TimeSpan callReconnectGrace)
    {
        _clock = clock;
        _callReconnectGrace = callReconnectGrace;
    }

    private sealed class DeviceState
    {
        public Guid DeviceId { get; init; }
        public Guid OrgId { get; init; }
        public Guid PersonId { get; init; }
        public NodeDeviceKind Kind { get; set; } = NodeDeviceKind.Personal;
        public string Name { get; set; } = "";
        public string Slug { get; set; } = "";
        public string? ConnectionId { get; set; }
        public HubCallerContext? HubContext { get; set; }
        public NodeFilesPosture FilesPosture { get; set; } = NodeFilesPosture.Off;
        public NodeShellPosture ShellPosture { get; set; } = NodeShellPosture.Off;
        public NodeScreenPosture ScreenPosture { get; set; } = NodeScreenPosture.Off;
        public NodeCuaPosture CuaPosture { get; set; } = NodeCuaPosture.Off;
        public IReadOnlyList<NodeBridgeMcpServerInfo>? McpServers { get; set; }
        public int AllowedRootCount { get; set; }
        public NodeWorkspacePosture WorkspacePosture { get; set; } = NodeWorkspacePosture.Scrubbed;
        public bool AllowGitWorktrees { get; set; } = true;
        public bool AllowGitClones { get; set; } = true;
        public bool CloneOnly { get; set; }
        public IReadOnlyList<NodeAdvertisedWorkspaceRoot> WorkspaceRoots { get; set; } = [];
        public IReadOnlyList<NodeAdvertisedAgent> AcpAgents { get; set; } = [];
        public IReadOnlyList<Meshstead.Devices.NodeBridgeServiceInfo>? BridgeServices { get; set; }
        public IReadOnlyList<NodeBridgeMcpServerInfo>? BridgeMcpServers { get; set; }
        public bool Paused { get; set; }
        public string? Os { get; set; }
        public string? Arch { get; set; }
        public string? ClientVersion { get; set; }
        public DateTimeOffset? ConnectedAt { get; set; }
        public DateTimeOffset? DisconnectedAt { get; set; }
        public TaskCompletionSource<string>? ReconnectWaiter { get; set; }
        public long DisconnectEpoch { get; set; }
        public ITimer? CallDisconnectTimer { get; set; }
    }

    public sealed class PendingCall
    {
        public required Guid DeviceId { get; init; }
        public required Guid OrgId { get; init; }
        public required Guid PersonId { get; init; }
        public required Guid ThreadId { get; init; }
        public required Guid TurnId { get; init; }
        public required Guid RoomId { get; init; }
        public required string DeviceName { get; init; }
        public required string Tool { get; init; }
        public required string CallKey { get; init; }
        public required TaskCompletionSource<NodeBridgeCallResult> Tcs { get; init; }
        public Func<NodeBridgeStatusUpdate, Task>? OnStatus { get; init; }
        public Func<NodeAcpTurnUpdate, CancellationToken, ValueTask>? OnAcpEvent { get; init; }
        public Func<NodeAcpLoopbackToolCall, CancellationToken, Task<NodeAcpLoopbackToolOutcome>>? OnLoopbackToolCall { get; init; }
        internal readonly Lock AcpSeqLock = new();
        internal readonly HashSet<int> SeenAcpSeqs = [];
        internal const int MaxTrackedAcpEvents = 20_000;
        public volatile string? CurrentState;
        public volatile string? CurrentSummary;
        public volatile string? CurrentApprovalId;
        internal readonly Lock BinaryLock = new();
        internal MemoryStream? BinaryBuffer;
        internal string? BinaryConnectionId;
        internal int NextChunkIndex;
        internal int ExpectedChunks;
        internal string? BinaryMediaType;
        internal string? BinaryFailure;

        internal void DisposeBinary()
        {
            lock (BinaryLock)
            {
                BinaryBuffer?.Dispose();
                BinaryBuffer = null;
            }
        }
    }

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, DeviceState> _devices = new();
    private readonly Dictionary<string, Guid> _byConnection = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _pausedDevices = new();
    private readonly ConcurrentDictionary<string, PendingCall> _pendingCalls = new(StringComparer.Ordinal);

    public void RegisterConnection(HubCallerContext context, UserDevice device)
    {
        HubCallerContext? superseded = null;
        TaskCompletionSource<string>? waiter = null;
        ITimer? oldTimer = null;
        var now = _clock.GetUtcNow();

        lock (_lock)
        {
            if (_devices.TryGetValue(device.Id, out var existing))
            {
                if (existing.ConnectionId is { } oldConn && oldConn != context.ConnectionId)
                {
                    _byConnection.Remove(oldConn);
                    superseded = existing.HubContext;
                }
                existing.Kind = device.Kind;
                existing.Name = device.Name;
                existing.Slug = NodeCrypto.ToSlug(device.Name, device.Id);
                existing.ConnectionId = context.ConnectionId;
                existing.HubContext = context;
                existing.ConnectedAt = now;
                existing.DisconnectedAt = null;
                existing.Paused = _pausedDevices.Contains(device.Id);
                existing.DisconnectEpoch++;
                oldTimer = existing.CallDisconnectTimer;
                existing.CallDisconnectTimer = null;
                waiter = existing.ReconnectWaiter;
                existing.ReconnectWaiter = null;
            }
            else
            {
                _devices[device.Id] = new DeviceState
                {
                    DeviceId = device.Id,
                    OrgId = device.OrgId,
                    PersonId = device.PersonId,
                    Kind = device.Kind,
                    Name = device.Name,
                    Slug = NodeCrypto.ToSlug(device.Name, device.Id),
                    ConnectionId = context.ConnectionId,
                    HubContext = context,
                    Os = device.Os,
                    Arch = device.Arch,
                    ClientVersion = device.ClientVersion,
                    ConnectedAt = now,
                    Paused = _pausedDevices.Contains(device.Id),
                };
            }

            _byConnection[context.ConnectionId] = device.Id;
        }

        oldTimer?.Dispose();
        waiter?.TrySetResult(context.ConnectionId);
        superseded?.Abort();
    }

    public Guid? RecordHello(string connectionId, NodeHello hello)
    {
        lock (_lock)
        {
            if (!_byConnection.TryGetValue(connectionId, out var deviceId)) return null;
            if (!_devices.TryGetValue(deviceId, out var state)) return null;
            state.FilesPosture = hello.Posture.Files;
            state.ShellPosture = hello.Posture.Shell;
            state.ScreenPosture = hello.Posture.Screen;
            state.CuaPosture = hello.Posture.Cua;
            state.AllowedRootCount = hello.Posture.AllowedRootCount;
            state.BridgeServices = hello.Profile == NodeDeviceProfile.LanBridge
                ? hello.BridgeServices?.Select(s => new Meshstead.Devices.NodeBridgeServiceInfo(
                    s.Type,
                    s.Slug,
                    s.Name,
                    s.Healthy,
                    s.ReadOnly,
                    s.Error)).ToList()
                : null;
            state.BridgeMcpServers = hello.Profile == NodeDeviceProfile.LanBridge
                ? MapAdvertisedMcpServers(NodeMcpPayloadCapper.CapServers(hello.McpServers))
                : null;
            state.McpServers = hello.Profile == NodeDeviceProfile.Personal
                ? MapAdvertisedMcpServers(NodeMcpPayloadCapper.CapServers(hello.McpServers))
                : null;
            if (hello.Profile is NodeDeviceProfile.Personal or NodeDeviceProfile.WorkspaceHost)
            {
                state.WorkspacePosture = Enum.IsDefined(hello.WorkspacePosture)
                    ? hello.WorkspacePosture
                    : NodeWorkspacePosture.Scrubbed;
                state.AllowGitWorktrees = hello.AllowGitWorktrees;
                state.AllowGitClones = hello.AllowGitClones;
                state.CloneOnly = hello.CloneOnly;
                state.WorkspaceRoots = SanitizeAdvertisedWorkspaceRoots(hello.WorkspaceRoots);
                state.AcpAgents = SanitizeAdvertisedAcpAgents(hello.Agents);
            }
            else
            {
                state.WorkspacePosture = NodeWorkspacePosture.Scrubbed;
                state.AllowGitWorktrees = false;
                state.AllowGitClones = false;
                state.CloneOnly = false;
                state.WorkspaceRoots = [];
                state.AcpAgents = [];
            }
            state.Os = hello.Os;
            state.Arch = hello.Arch;
            state.ClientVersion = hello.ClientVersion;
            return state.PersonId;
        }
    }

    public void UpdateDeviceName(Guid deviceId, string name)
    {
        lock (_lock)
        {
            if (_devices.TryGetValue(deviceId, out var state))
            {
                state.Name = name;
                state.Slug = NodeCrypto.ToSlug(name, deviceId);
            }
        }
    }

    public void SetPaused(Guid deviceId, bool paused)
    {
        lock (_lock)
        {
            if (paused)
                _pausedDevices.Add(deviceId);
            else
                _pausedDevices.Remove(deviceId);

            if (_devices.TryGetValue(deviceId, out var state))
                state.Paused = paused;
        }
    }

    public bool IsPaused(Guid deviceId)
    {
        lock (_lock)
            return _pausedDevices.Contains(deviceId);
    }

    /// <summary>
    /// Handles a WebSocket disconnect on <c>/hubs/node</c>. Holds in-flight tool calls alive for
    /// <see cref="DefaultCallReconnectGrace"/> (15s) so a quick reconnect can deliver buffered results
    /// without auto-retrying mutating tools; after 15s, fails any still-pending calls.
    /// Returns the disconnected device's <c>PersonId</c> if a live connection transitioned offline.
    /// </summary>
    public Guid? OnDisconnected(string connectionId)
    {
        Guid? personId = null;
        Guid disconnectedDevice = Guid.Empty;
        long epoch = 0;
        ITimer? oldTimer = null;
        var now = _clock.GetUtcNow();
        var hasPendingCalls = false;

        lock (_lock)
        {
            if (!_byConnection.Remove(connectionId, out var deviceId)) return null;
            if (!_devices.TryGetValue(deviceId, out var state)) return null;
            if (state.ConnectionId != connectionId) return null;

            state.ConnectionId = null;
            state.HubContext = null;
            state.DisconnectedAt = now;
            state.DisconnectEpoch++;
            epoch = state.DisconnectEpoch;
            oldTimer = state.CallDisconnectTimer;
            state.CallDisconnectTimer = null;
            disconnectedDevice = deviceId;
            personId = state.PersonId;

            foreach (var p in _pendingCalls.Values)
            {
                if (p.DeviceId == deviceId)
                {
                    hasPendingCalls = true;
                    break;
                }
            }

            if (hasPendingCalls)
            {
                state.CallDisconnectTimer = _clock.CreateTimer(
                    _ => OnCallReconnectGraceExpired(disconnectedDevice, epoch),
                    state: null,
                    dueTime: _callReconnectGrace,
                    period: Timeout.InfiniteTimeSpan);
            }
        }

        oldTimer?.Dispose();
        return personId;
    }

    private void OnCallReconnectGraceExpired(Guid deviceId, long expectedEpoch)
    {
        ITimer? timerToDispose = null;
        var stillDisconnected = false;

        lock (_lock)
        {
            if (_devices.TryGetValue(deviceId, out var state)
                && state.ConnectionId is null
                && state.DisconnectEpoch == expectedEpoch)
            {
                stillDisconnected = true;
                timerToDispose = state.CallDisconnectTimer;
                state.CallDisconnectTimer = null;
            }
        }

        timerToDispose?.Dispose();
        if (stillDisconnected)
        {
            FailCallsForDevice(
                deviceId,
                "DeviceDisconnected",
                $"The paired device stayed disconnected for more than {(int)_callReconnectGrace.TotalSeconds}s; the command was cancelled and its outcome is uncertain.");
        }
    }

    public bool TryGetLiveConnectionId(Guid deviceId, out string connectionId)
    {
        lock (_lock)
        {
            if (_devices.TryGetValue(deviceId, out var state) && state.ConnectionId is { } conn)
            {
                connectionId = conn;
                return true;
            }
        }
        connectionId = "";
        return false;
    }

    public async Task<string?> WaitForLiveConnectionAsync(Guid deviceId, TimeSpan wait, CancellationToken ct)
    {
        TaskCompletionSource<string>? waiter;
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var state))
                return null;
            if (state.ConnectionId is { } conn)
                return conn;
            if (state.DisconnectedAt is not { } disc || _clock.GetUtcNow() - disc > ReconnectGrace)
                return null;
            waiter = state.ReconnectWaiter ??= new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            return await waiter.Task.WaitAsync(wait, _clock, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public IReadOnlyList<NodeBridgeDevice> GetAvailableDevices(Guid orgId, Guid personId)
    {
        var now = _clock.GetUtcNow();
        var list = new List<NodeBridgeDevice>();
        lock (_lock)
        {
            PruneExpiredGraceLocked(now);
            foreach (var s in _devices.Values)
            {
                if (s.Kind != NodeDeviceKind.Personal || s.OrgId != orgId || s.PersonId != personId) continue;
                var online = s.ConnectionId is not null;
                var inGrace = !online && s.DisconnectedAt is { } disc && now - disc <= ReconnectGrace;
                if (!online && !inGrace) continue;
                list.Add(ToSnapshot(s, online, inGrace));
            }
        }
        return list;
    }

    public IReadOnlyList<LanBridgeDevice> GetAvailableLanBridges(Guid orgId)
    {
        var now = _clock.GetUtcNow();
        var list = new List<LanBridgeDevice>();
        lock (_lock)
        {
            PruneExpiredGraceLocked(now);
            foreach (var s in _devices.Values)
            {
                if (s.Kind != NodeDeviceKind.LanBridge || s.OrgId != orgId) continue;
                var online = s.ConnectionId is not null;
                var inGrace = !online && s.DisconnectedAt is { } disc && now - disc <= ReconnectGrace;
                if (!online && !inGrace) continue;
                list.Add(ToLanBridgeSnapshot(s, online, inGrace));
            }
        }
        return list;
    }

    public LanBridgeDevice? GetLanBridgeOverlay(Guid deviceId)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var s) || s.Kind != NodeDeviceKind.LanBridge) return null;
            var online = s.ConnectionId is not null;
            var inGrace = !online && s.DisconnectedAt is { } disc && now - disc <= ReconnectGrace;
            if (!online && !inGrace) return null;
            return ToLanBridgeSnapshot(s, online, inGrace);
        }
    }

    public NodeBridgeDevice? GetLiveOverlay(Guid deviceId)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var s)) return null;
            var online = s.ConnectionId is not null;
            var inGrace = !online && s.DisconnectedAt is { } disc && now - disc <= ReconnectGrace;
            if (!online && !inGrace) return null;
            return ToSnapshot(s, online, inGrace);
        }
    }

    public NodeConnectionSnapshot? GetWorkspaceSnapshot(Guid deviceId)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var s) || s.Kind != NodeDeviceKind.Personal) return null;
            var online = s.ConnectionId is not null;
            var inGrace = !online && s.DisconnectedAt is { } disc && now - disc <= ReconnectGrace;
            if (!online && !inGrace) return null;
            return new NodeConnectionSnapshot(
                s.DeviceId,
                s.OrgId,
                s.PersonId,
                s.Name,
                online,
                inGrace,
                s.Paused,
                s.WorkspacePosture,
                s.AllowGitWorktrees,
                s.WorkspaceRoots,
                s.AcpAgents,
                s.AllowGitClones,
                s.CloneOnly);
        }
    }

    public NodeConnectionSnapshot? GetWorkspaceHostSnapshot(Guid deviceId)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var s) || s.Kind != NodeDeviceKind.WorkspaceHost) return null;
            var online = s.ConnectionId is not null;
            var inGrace = !online && s.DisconnectedAt is { } disc && now - disc <= ReconnectGrace;
            if (!online && !inGrace) return null;
            return new NodeConnectionSnapshot(
                s.DeviceId,
                s.OrgId,
                s.PersonId,
                s.Name,
                online,
                inGrace,
                s.Paused,
                s.WorkspacePosture,
                s.AllowGitWorktrees,
                s.WorkspaceRoots,
                s.AcpAgents,
                s.AllowGitClones,
                s.CloneOnly);
        }
    }

    public WorkspaceHostOverlay? GetWorkspaceHostOverlay(Guid deviceId)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var s) || s.Kind != NodeDeviceKind.WorkspaceHost) return null;
            var online = s.ConnectionId is not null;
            var inGrace = !online && s.DisconnectedAt is { } disc && now - disc <= ReconnectGrace;
            if (!online && !inGrace) return null;
            return new WorkspaceHostOverlay(
                s.DeviceId,
                s.OrgId,
                s.Name,
                s.Slug,
                online,
                inGrace,
                s.Paused,
                s.WorkspacePosture,
                s.AllowGitWorktrees,
                s.WorkspaceRoots,
                s.AcpAgents,
                s.Os,
                s.Arch,
                s.ClientVersion,
                s.ConnectedAt,
                s.DisconnectedAt,
                s.AllowGitClones,
                s.CloneOnly);
        }
    }

    public PendingCall RegisterPendingCall(
        Guid deviceId,
        Guid orgId,
        Guid personId,
        Guid threadId,
        Guid turnId,
        Guid roomId,
        string deviceName,
        string tool,
        string callKey,
        Func<NodeBridgeStatusUpdate, Task>? onStatus,
        Func<NodeAcpTurnUpdate, CancellationToken, ValueTask>? onAcpEvent = null,
        Func<NodeAcpLoopbackToolCall, CancellationToken, Task<NodeAcpLoopbackToolOutcome>>? onLoopbackToolCall = null)
    {
        var pending = new PendingCall
        {
            DeviceId = deviceId,
            OrgId = orgId,
            PersonId = personId,
            ThreadId = threadId,
            TurnId = turnId,
            RoomId = roomId,
            DeviceName = deviceName,
            Tool = tool,
            CallKey = callKey,
            Tcs = new TaskCompletionSource<NodeBridgeCallResult>(TaskCreationOptions.RunContinuationsAsynchronously),
            OnStatus = onStatus,
            OnAcpEvent = onAcpEvent,
            OnLoopbackToolCall = onLoopbackToolCall,
        };
        if (!_pendingCalls.TryAdd(callKey, pending))
            throw new InvalidOperationException($"Call key '{callKey}' is already pending.");
        return pending;
    }

    public void RemovePendingCall(string callKey)
    {
        if (_pendingCalls.TryRemove(callKey, out var removed))
            removed.DisposeBinary();
    }

    public IReadOnlyList<NodeApprovalBanner> ListAwaitingApprovals(Guid orgId, Guid personId, Guid? threadId = null)
    {
        var list = new List<NodeApprovalBanner>();
        foreach (var p in _pendingCalls.Values)
        {
            if (p.OrgId != orgId || p.PersonId != personId) continue;
            if (threadId is { } tid && p.ThreadId != tid) continue;
            if (!string.Equals(p.CurrentState, "awaiting_approval", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new NodeApprovalBanner(
                p.ThreadId,
                p.TurnId,
                p.RoomId,
                p.OrgId,
                p.PersonId,
                p.DeviceId,
                p.DeviceName,
                p.CallKey,
                p.Tool,
                p.CurrentSummary ?? $"Run {p.Tool}",
                "awaiting_approval",
                p.CurrentApprovalId));
        }
        return list;
    }

    public bool TryGetActiveAcpCallForTurn(Guid turnId, out Guid deviceId, out string callKey)
    {
        foreach (var p in _pendingCalls.Values)
        {
            if (p.TurnId == turnId && string.Equals(p.Tool, NodeToolNames.AcpTurn, StringComparison.Ordinal))
            {
                deviceId = p.DeviceId;
                callKey = p.CallKey;
                return true;
            }
        }
        deviceId = Guid.Empty;
        callKey = "";
        return false;
    }

    public async Task ReportAcpEventAsync(string connectionId, NodeAcpStreamEvent ev)
    {
        if (!TryGetDeviceForConnection(connectionId, out var deviceId)) return;
        if (!_pendingCalls.TryGetValue(ev.CallKey, out var pending)
            || pending.DeviceId != deviceId
            || !string.Equals(pending.Tool, NodeToolNames.AcpTurn, StringComparison.Ordinal))
        {
            return;
        }

        if (pending.OnAcpEvent is not { } callback)
            return;

        lock (pending.AcpSeqLock)
        {
            if (pending.SeenAcpSeqs.Count >= PendingCall.MaxTrackedAcpEvents)
                return;
            if (!pending.SeenAcpSeqs.Add(ev.Seq))
                return;
        }

        var boundedText = CapUtf8(ev.Text, NodeLimits.MaxAcpEventTextBytes);
        var plan = ev.Plan?.Select(p => new NodeAcpPlanItemUpdate(p.Content, p.Status)).ToList();
        var perm = ev.Permission is { } pr
            ? new NodeAcpPermissionPromptUpdate(
                pr.PermissionId,
                pr.ToolTitle,
                pr.Kind,
                pr.Options.Select(o => new NodeAcpPermissionOptionUpdate(o.OptionId, o.Name, o.Kind)).ToList())
            : null;

        var update = new NodeAcpTurnUpdate(
            ev.CallKey,
            ev.Seq,
            ev.Kind,
            boundedText,
            ev.ToolCallId,
            ev.ToolTitle,
            ev.ToolStatus,
            plan,
            perm,
            ev.LocallyGranted,
            ev.LocalMode);

        try
        {
            await callback(update, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Stream callback errors must not break hub dispatch.
        }
    }

    /// <summary>
    /// Dispatches an inbound loopback MCP tool call strictly to the active ACP turn matching
    /// <c>(request.CallKey, authenticatedDeviceId)</c>. Fails closed if no matching active turn exists
    /// or if the caller device does not own the turn.
    /// </summary>
    public async Task<NodeAcpLoopbackToolCallResult> InvokeAcpLoopbackToolAsync(
        string connectionId,
        NodeAcpLoopbackToolCallRequest request,
        CancellationToken ct)
    {
        if (!TryGetDeviceForConnection(connectionId, out var deviceId)
            || !_pendingCalls.TryGetValue(request.CallKey, out var pending)
            || pending.DeviceId != deviceId
            || !string.Equals(pending.Tool, NodeToolNames.AcpTurn, StringComparison.Ordinal)
            || pending.OnLoopbackToolCall is not { } callback)
        {
            return new NodeAcpLoopbackToolCallResult(
                request.CallKey,
                request.RequestId,
                Ok: false,
                Content: "No active ACP turn for loopback tool call.",
                IsError: true);
        }

        try
        {
            var call = new NodeAcpLoopbackToolCall(
                request.CallKey,
                request.RequestId,
                request.ToolName,
                request.ArgumentsJson);
            var outcome = await callback(call, ct).ConfigureAwait(false);
            return new NodeAcpLoopbackToolCallResult(
                request.CallKey,
                request.RequestId,
                outcome.Ok,
                outcome.Content,
                outcome.IsError);
        }
        catch (OperationCanceledException)
        {
            return new NodeAcpLoopbackToolCallResult(
                request.CallKey,
                request.RequestId,
                Ok: false,
                Content: "Loopback tool call was cancelled.",
                IsError: true);
        }
        catch
        {
            return new NodeAcpLoopbackToolCallResult(
                request.CallKey,
                request.RequestId,
                Ok: false,
                Content: "Loopback tool execution failed.",
                IsError: true);
        }
    }

    public IReadOnlyList<(Guid DeviceId, string CallKey)> GetPendingCallsForTurn(Guid turnId)
    {
        var list = new List<(Guid, string)>();
        foreach (var p in _pendingCalls.Values)
        {
            if (p.TurnId == turnId)
                list.Add((p.DeviceId, p.CallKey));
        }
        return list;
    }

    public IReadOnlyList<string> GetPendingCallsForDevice(Guid deviceId)
    {
        var list = new List<string>();
        foreach (var p in _pendingCalls.Values)
        {
            if (p.DeviceId == deviceId)
                list.Add(p.CallKey);
        }
        return list;
    }

    public bool TryCancelPendingCall(Guid deviceId, string callKey, string reason)
    {
        if (!_pendingCalls.TryGetValue(callKey, out var pending) || pending.DeviceId != deviceId)
            return false;

        if (_pendingCalls.TryRemove(callKey, out var removed))
        {
            removed.DisposeBinary();
            pending.CurrentState = "cancelled";
            pending.Tcs.TrySetResult(new NodeBridgeCallResult(
                Ok: false,
                Content: "",
                ErrorCode: "Cancelled",
                ErrorMessage: string.IsNullOrWhiteSpace(reason) ? "Cancelled by user." : reason));
            return true;
        }
        return false;
    }

    public async Task ReportStatusAsync(string connectionId, NodeToolStatusUpdate update)
    {
        if (!TryGetDeviceForConnection(connectionId, out var deviceId)) return;
        if (_pendingCalls.TryGetValue(update.CallKey, out var pending)
            && pending.DeviceId == deviceId)
        {
            pending.CurrentState = update.State;
            if (!string.IsNullOrWhiteSpace(update.Summary))
                pending.CurrentSummary = update.Summary;
            if (!string.IsNullOrWhiteSpace(update.ApprovalId))
                pending.CurrentApprovalId = update.ApprovalId;

            if (pending.OnStatus is { } callback)
            {
                try
                {
                    await callback(new NodeBridgeStatusUpdate(update.CallKey, update.State, update.Summary, update.ApprovalId)).ConfigureAwait(false);
                }
                catch
                {
                    // Status callback errors must not break hub dispatch.
                }
            }
        }
    }

    /// <summary>
    /// Appends a single bounded Base64 binary chunk for an active <c>device_screenshot</c> or <c>device_cua</c> pending call.
    /// Enforces sequential ordering, strict 10 MiB total size cap, and PNG magic-byte verification on chunk 0.
    /// </summary>
    public void RecordCallChunk(string connectionId, NodeToolChunk chunk)
    {
        if (!TryGetDeviceForConnection(connectionId, out var deviceId)) return;
        if (!_pendingCalls.TryGetValue(chunk.CallKey, out var pending) || pending.DeviceId != deviceId)
            return;

        lock (pending.BinaryLock)
        {
            // If the node disconnected mid-upload and reconnected within the 15s grace window on a new connection,
            // SignalRNodeClient restarts chunk streaming from ChunkIndex == 0. Reset state cleanly for the new connection,
            // while still rejecting duplicate ChunkIndex == 0 frames on the same connectionId.
            if (chunk.ChunkIndex == 0
                && pending.BinaryConnectionId is not null
                && !string.Equals(pending.BinaryConnectionId, connectionId, StringComparison.Ordinal))
            {
                pending.BinaryBuffer?.Dispose();
                pending.BinaryBuffer = null;
                pending.BinaryConnectionId = null;
                pending.NextChunkIndex = 0;
                pending.ExpectedChunks = 0;
                pending.BinaryMediaType = null;
                pending.BinaryFailure = null;
            }

            if (pending.BinaryFailure is not null)
                return;

            var isExportFile = string.Equals(pending.Tool, NodeWorkspaceToolNames.ExportFile, StringComparison.Ordinal);
            var isMcpCall = DeviceMcpNaming.IsDeviceMcpToolName(pending.Tool)
                || pending.Tool.StartsWith("bridge_mcp_", StringComparison.Ordinal);
            if (!isExportFile
                && !isMcpCall
                && !string.Equals(pending.Tool, NodeToolNames.Screenshot, StringComparison.Ordinal)
                && !string.Equals(pending.Tool, NodeToolNames.Cua, StringComparison.Ordinal))
            {
                FailBinaryLocked(pending, "Binary chunks are only accepted for device_screenshot, device_cua, ws_export_file, device_mcp_*, and bridge_mcp_* calls.");
                return;
            }

            var normalizedMedia = NormalizeImageMediaType(chunk.MediaType);
            if (isExportFile)
            {
                if (!string.Equals(normalizedMedia, "application/octet-stream", StringComparison.Ordinal))
                {
                    FailBinaryLocked(pending, "Only application/octet-stream binary chunks are accepted for ws_export_file.");
                    return;
                }
            }
            else if (!isMcpCall && !string.Equals(normalizedMedia, "image/png", StringComparison.Ordinal))
            {
                FailBinaryLocked(pending, "Only image/png binary chunks are accepted.");
                return;
            }
            else if (isMcpCall && normalizedMedia is not ("image/png" or "image/jpeg" or "image/webp"))
            {
                FailBinaryLocked(pending, "Only image/png, image/jpeg, or image/webp binary chunks are accepted.");
                return;
            }

            if (chunk.ChunkIndex > 0
                && !string.Equals(pending.BinaryConnectionId, connectionId, StringComparison.Ordinal))
            {
                FailBinaryLocked(pending, "Screenshot chunk arrived on a new connection without restarting from chunk 0.");
                return;
            }

            if (chunk.TotalChunks <= 0
                || chunk.ChunkIndex < 0
                || chunk.ChunkIndex >= chunk.TotalChunks
                || chunk.ChunkIndex != pending.NextChunkIndex)
            {
                FailBinaryLocked(pending, "Screenshot chunks arrived out of order or with invalid bounds.");
                return;
            }

            if (pending.ExpectedChunks == 0)
            {
                var maxChunks = (NodeLimits.MaxScreenshotBytes / NodeLimits.MaxBinaryChunkRawBytes) + 2;
                if (chunk.TotalChunks > maxChunks)
                {
                    FailBinaryLocked(pending, "Screenshot chunk count exceeds allowed maximum.");
                    return;
                }
                pending.BinaryConnectionId = connectionId;
                pending.ExpectedChunks = chunk.TotalChunks;
                pending.BinaryMediaType = normalizedMedia;
                pending.BinaryBuffer = new MemoryStream();
            }
            else if (chunk.TotalChunks != pending.ExpectedChunks)
            {
                FailBinaryLocked(pending, "Screenshot total chunk count changed mid-transfer.");
                return;
            }
            else if (!string.Equals(normalizedMedia, pending.BinaryMediaType, StringComparison.Ordinal))
            {
                FailBinaryLocked(pending, "Image chunk media type changed mid-transfer.");
                return;
            }

            if (string.IsNullOrEmpty(chunk.DataBase64))
            {
                FailBinaryLocked(pending, "Screenshot chunk contained empty data.");
                return;
            }

            byte[] decoded;
            try
            {
                decoded = Convert.FromBase64String(chunk.DataBase64);
            }
            catch (FormatException)
            {
                FailBinaryLocked(pending, "Screenshot chunk was not valid Base64.");
                return;
            }

            if (decoded.Length == 0 || decoded.Length > NodeLimits.MaxBinaryChunkRawBytes)
            {
                FailBinaryLocked(pending, $"Screenshot chunk size ({decoded.Length} bytes) exceeded the {NodeLimits.MaxBinaryChunkRawBytes} byte chunk cap.");
                return;
            }

            if (pending.BinaryBuffer!.Length + decoded.Length > NodeLimits.MaxScreenshotBytes)
            {
                FailBinaryLocked(pending, $"Screenshot exceeds the {NodeLimits.MaxScreenshotBytes} byte size limit.");
                return;
            }

            if (chunk.ChunkIndex == 0 && !isExportFile)
            {
                if (isMcpCall)
                {
                    if (!ImageMagicBytes.IsValidImage(decoded, normalizedMedia))
                    {
                        FailBinaryLocked(pending, "MCP image payload failed strict image magic-byte validation.");
                        return;
                    }
                }
                else if (decoded.Length < PngSignature.Length || !decoded.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature))
                {
                    FailBinaryLocked(pending, "Screenshot payload failed PNG magic-byte validation.");
                    return;
                }
            }

            pending.BinaryBuffer.Write(decoded, 0, decoded.Length);
            pending.NextChunkIndex++;
        }
    }

    private static void FailBinaryLocked(PendingCall pending, string reason)
    {
        pending.BinaryFailure = reason;
        pending.BinaryBuffer?.Dispose();
        pending.BinaryBuffer = null;
    }

    public void CompleteCall(string connectionId, NodeToolResponse response)
    {
        if (!TryGetDeviceForConnection(connectionId, out var deviceId)) return;
        if (_pendingCalls.TryGetValue(response.CallKey, out var pending) && pending.DeviceId == deviceId)
        {
            _pendingCalls.TryRemove(response.CallKey, out _);
            pending.CurrentState = "completed";

            byte[]? binaryData = null;
            string? binaryMediaType = null;
            string? binaryError = null;

            lock (pending.BinaryLock)
            {
                if (response.Ok && response.HasBinary)
                {
                    if (pending.BinaryFailure is not null)
                    {
                        binaryError = pending.BinaryFailure;
                    }
                    else if (pending.BinaryBuffer is null
                        || pending.ExpectedChunks <= 0
                        || pending.NextChunkIndex != pending.ExpectedChunks
                        || pending.BinaryBuffer.Length == 0
                        || (response.BinaryLength > 0 && pending.BinaryBuffer.Length != response.BinaryLength))
                    {
                        binaryError = "Screenshot binary upload was incomplete or mismatched the reported byte length.";
                    }
                    else
                    {
                        binaryData = pending.BinaryBuffer.ToArray();
                        binaryMediaType = pending.BinaryMediaType ?? response.BinaryMediaType ?? "image/png";
                    }
                }

                pending.BinaryBuffer?.Dispose();
                pending.BinaryBuffer = null;
            }

            if (binaryError is not null)
            {
                pending.Tcs.TrySetResult(new NodeBridgeCallResult(
                    Ok: false,
                    Content: "",
                    ErrorCode: "InvalidBinary",
                    ErrorMessage: binaryError));
                return;
            }

            pending.Tcs.TrySetResult(new NodeBridgeCallResult(
                response.Ok,
                response.Content,
                response.ErrorCode == NodeToolErrorCode.None ? null : response.ErrorCode.ToString(),
                response.ErrorMessage,
                response.Truncated,
                binaryData,
                binaryMediaType));
        }
    }

    /// <summary>Immediately aborts and removes a revoked device (clearing any reconnect grace window).</summary>
    public void AbortDevice(Guid deviceId)
    {
        HubCallerContext? ctx = null;
        TaskCompletionSource<string>? waiter = null;
        ITimer? timer = null;
        lock (_lock)
        {
            _pausedDevices.Remove(deviceId);
            if (_devices.Remove(deviceId, out var state))
            {
                if (state.ConnectionId is { } conn) _byConnection.Remove(conn);
                ctx = state.HubContext;
                waiter = state.ReconnectWaiter;
                timer = state.CallDisconnectTimer;
                state.CallDisconnectTimer = null;
            }
        }
        timer?.Dispose();
        waiter?.TrySetCanceled();
        FailCallsForDevice(deviceId, "DeviceRevoked", "The paired device was revoked.");
        ctx?.Abort();
    }

    /// <summary>Immediately aborts all personal devices belonging to a deactivated person.</summary>
    public void AbortPerson(Guid personId)
    {
        List<(Guid DeviceId, HubCallerContext? Ctx, TaskCompletionSource<string>? Waiter, ITimer? Timer)> removed = [];
        lock (_lock)
        {
            foreach (var state in _devices.Values.Where(s => s.Kind == NodeDeviceKind.Personal && s.PersonId == personId).ToList())
            {
                _pausedDevices.Remove(state.DeviceId);
                _devices.Remove(state.DeviceId);
                if (state.ConnectionId is { } conn) _byConnection.Remove(conn);
                removed.Add((state.DeviceId, state.HubContext, state.ReconnectWaiter, state.CallDisconnectTimer));
                state.CallDisconnectTimer = null;
            }
        }
        foreach (var (id, ctx, waiter, timer) in removed)
        {
            timer?.Dispose();
            waiter?.TrySetCanceled();
            FailCallsForDevice(id, "AccountDeactivated", "Your account was deactivated.");
            ctx?.Abort();
        }
    }

    /// <summary>Immediately aborts all personal devices in an org when <c>Organization.AllowPersonalDevices</c> is turned off.</summary>
    public void AbortOrg(Guid orgId)
    {
        List<(Guid DeviceId, HubCallerContext? Ctx, TaskCompletionSource<string>? Waiter, ITimer? Timer)> removed = [];
        lock (_lock)
        {
            foreach (var state in _devices.Values.Where(s => s.Kind == NodeDeviceKind.Personal && s.OrgId == orgId).ToList())
            {
                _devices.Remove(state.DeviceId);
                if (state.ConnectionId is { } conn) _byConnection.Remove(conn);
                removed.Add((state.DeviceId, state.HubContext, state.ReconnectWaiter, state.CallDisconnectTimer));
                state.CallDisconnectTimer = null;
            }
        }
        foreach (var (id, ctx, waiter, timer) in removed)
        {
            timer?.Dispose();
            waiter?.TrySetCanceled();
            FailCallsForDevice(id, "OrgDisabled", NodeAccess.OrgDisabledRefusal);
            ctx?.Abort();
        }
    }

    /// <summary>Immediately aborts all LAN bridges in an org when <c>Organization.AllowLanBridges</c> is turned off.</summary>
    public void AbortOrgBridges(Guid orgId)
    {
        List<(Guid DeviceId, HubCallerContext? Ctx, TaskCompletionSource<string>? Waiter, ITimer? Timer)> removed = [];
        lock (_lock)
        {
            foreach (var state in _devices.Values.Where(s => s.Kind == NodeDeviceKind.LanBridge && s.OrgId == orgId).ToList())
            {
                _devices.Remove(state.DeviceId);
                if (state.ConnectionId is { } conn) _byConnection.Remove(conn);
                removed.Add((state.DeviceId, state.HubContext, state.ReconnectWaiter, state.CallDisconnectTimer));
                state.CallDisconnectTimer = null;
            }
        }
        foreach (var (id, ctx, waiter, timer) in removed)
        {
            timer?.Dispose();
            waiter?.TrySetCanceled();
            FailCallsForDevice(id, "OrgLanBridgesDisabled", NodeAccess.LanBridgeDisabledRefusal);
            ctx?.Abort();
        }
    }

    /// <summary>Immediately aborts all headless <see cref="NodeDeviceKind.WorkspaceHost"/> nodes in an org when <c>Organization.AllowWorkspaceHosts</c> is turned off.</summary>
    public void AbortOrgWorkspaceHosts(Guid orgId)
    {
        List<(Guid DeviceId, HubCallerContext? Ctx, TaskCompletionSource<string>? Waiter, ITimer? Timer)> removed = [];
        lock (_lock)
        {
            foreach (var state in _devices.Values.Where(s => s.Kind == NodeDeviceKind.WorkspaceHost && s.OrgId == orgId).ToList())
            {
                _pausedDevices.Remove(state.DeviceId);
                _devices.Remove(state.DeviceId);
                if (state.ConnectionId is { } conn) _byConnection.Remove(conn);
                removed.Add((state.DeviceId, state.HubContext, state.ReconnectWaiter, state.CallDisconnectTimer));
                state.CallDisconnectTimer = null;
            }
        }
        foreach (var (id, ctx, waiter, timer) in removed)
        {
            timer?.Dispose();
            waiter?.TrySetCanceled();
            FailCallsForDevice(id, "OrgWorkspaceHostsDisabled", WorkspaceHostAccess.DisabledRefusal);
            ctx?.Abort();
        }
    }

    private bool TryGetDeviceForConnection(string connectionId, out Guid deviceId)
    {
        lock (_lock)
            return _byConnection.TryGetValue(connectionId, out deviceId);
    }

    private void FailCallsForDevice(Guid deviceId, string code, string message)
    {
        foreach (var (key, pending) in _pendingCalls)
        {
            if (pending.DeviceId != deviceId) continue;
            if (_pendingCalls.TryRemove(key, out _))
            {
                pending.DisposeBinary();
                pending.Tcs.TrySetResult(new NodeBridgeCallResult(false, "", code, message));
            }
        }
    }

    private void PruneExpiredGraceLocked(DateTimeOffset now)
    {
        foreach (var state in _devices.Values.Where(s => s.ConnectionId is null && s.DisconnectedAt is { } d && now - d > ReconnectGrace).ToList())
        {
            state.CallDisconnectTimer?.Dispose();
            state.CallDisconnectTimer = null;
            _devices.Remove(state.DeviceId);
        }
    }

    private static bool MatchesImageSignature(byte[] data, string mediaType) => mediaType switch
    {
        "image/png" => data.Length >= PngSignature.Length && data.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature),
        "image/jpeg" => data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF,
        "image/gif" => data.Length >= 4 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'8',
        "image/webp" => data.Length >= 12
            && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P',
        _ => false,
    };

    private static NodeBridgeDevice ToSnapshot(DeviceState s, bool online, bool inGrace) => new(
        s.DeviceId,
        s.PersonId,
        s.OrgId,
        s.Name,
        s.Slug,
        online,
        inGrace,
        (NodeBridgeFilesPosture)(int)s.FilesPosture,
        (NodeBridgeShellPosture)(int)s.ShellPosture,
        s.AllowedRootCount,
        s.Os,
        s.Arch,
        s.ClientVersion,
        s.ConnectedAt,
        s.DisconnectedAt,
        s.Paused,
        (NodeBridgeScreenPosture)(int)s.ScreenPosture,
        (NodeBridgeCuaPosture)(int)s.CuaPosture,
        s.McpServers);

    private static string? NormalizeImageMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType)) return null;
        var norm = mediaType.Trim().ToLowerInvariant();
        return norm == "image/jpg" ? "image/jpeg" : norm;
    }

    internal static IReadOnlyList<NodeAdvertisedAgent> SanitizeAdvertisedAcpAgents(
        IReadOnlyList<NodeAdvertisedAgent>? agents)
    {
        if (agents is null || agents.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<NodeAdvertisedAgent>(Math.Min(agents.Count, NodeLimits.MaxAcpAgents));
        foreach (var agent in agents)
        {
            if (list.Count >= NodeLimits.MaxAcpAgents)
                break;
            if (agent is null || !NodeAcpSlug.TryNormalize(agent.Slug, out var slug) || !seen.Add(slug))
                continue;

            var preset = NodeAcpPresets.Find(agent.Preset);
            if (preset is null)
                continue;

            var displayName = string.IsNullOrWhiteSpace(agent.DisplayName)
                ? preset.DisplayName
                : agent.DisplayName.Trim();
            if (displayName.Length > 100)
                displayName = displayName[..100];

            string? rootAlias = null;
            if (!string.IsNullOrWhiteSpace(agent.DefaultRootAlias)
                && NodeWorkspaceAlias.TryNormalize(agent.DefaultRootAlias, out var normalizedAlias))
            {
                rootAlias = normalizedAlias;
            }

            list.Add(new NodeAdvertisedAgent(slug, preset.Kind, displayName, rootAlias));
        }

        return list;
    }

    private static string? CapUtf8(string? value, int maxBytes)
    {
        if (value is null || System.Text.Encoding.UTF8.GetByteCount(value) <= maxBytes)
            return value;

        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        var len = Math.Min(bytes.Length, maxBytes);
        while (len > 0 && (bytes[len - 1] & 0xC0) == 0x80)
            len--;
        if (len > 0 && bytes[len - 1] >= 0xC0)
            len--;
        return System.Text.Encoding.UTF8.GetString(bytes, 0, len);
    }

    private static IReadOnlyList<NodeAdvertisedWorkspaceRoot> SanitizeAdvertisedWorkspaceRoots(
        IReadOnlyList<NodeAdvertisedWorkspaceRoot>? roots)
    {
        if (roots is null || roots.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<NodeAdvertisedWorkspaceRoot>(Math.Min(roots.Count, 64));
        foreach (var root in roots)
        {
            if (list.Count >= 64)
                break;
            if (!NodeWorkspaceAlias.TryNormalize(root.Alias, out var alias) || !seen.Add(alias))
                continue;

            var leaf = SanitizeDisplayLeaf(root.DisplayLeaf, alias);
            list.Add(new NodeAdvertisedWorkspaceRoot(alias, root.IsGitRepo, leaf));
        }

        return list;
    }

    private static string SanitizeDisplayLeaf(string? raw, string fallbackAlias)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallbackAlias;

        var trimmed = raw.Trim();
        var sep = trimmed.LastIndexOfAny(['/', '\\']);
        if (sep >= 0 && sep + 1 < trimmed.Length)
            trimmed = trimmed[(sep + 1)..];
        trimmed = trimmed.Replace("/", "", StringComparison.Ordinal).Replace("\\", "", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(trimmed))
            return fallbackAlias;

        return trimmed.Length <= 120 ? trimmed : trimmed[..120];
    }

    private static IReadOnlyList<NodeBridgeMcpServerInfo>? MapAdvertisedMcpServers(IReadOnlyList<NodeAdvertisedMcpServer>? servers)
    {
        if (servers is null) return null;
        if (servers.Count == 0) return [];
        var list = new List<NodeBridgeMcpServerInfo>(servers.Count);
        foreach (var s in servers)
        {
            if (string.IsNullOrWhiteSpace(s.Slug)) continue;
            var tools = s.Tools?
                .Where(t => !string.IsNullOrWhiteSpace(t.RemoteName))
                .Select(t => new NodeBridgeMcpToolInfo(
                    t.RemoteName.Trim(),
                    t.Description,
                    t.InputSchemaJson,
                    t.ReadOnlyHint,
                    t.DestructiveHint))
                .ToList();
            list.Add(new NodeBridgeMcpServerInfo(
                s.Slug.Trim().ToLowerInvariant(),
                string.IsNullOrWhiteSpace(s.Name) ? s.Slug.Trim() : s.Name.Trim(),
                s.Posture.ToString(),
                s.VisionOnly,
                s.Healthy,
                s.Error,
                tools));
        }
        return list;
    }

    private static LanBridgeDevice ToLanBridgeSnapshot(DeviceState s, bool online, bool inGrace) => new(
        s.DeviceId,
        s.OrgId,
        s.Name,
        s.Slug,
        online,
        inGrace,
        s.Paused,
        s.BridgeServices,
        s.BridgeMcpServers,
        s.Os,
        s.Arch,
        s.ClientVersion,
        s.ConnectedAt,
        s.DisconnectedAt);
}
