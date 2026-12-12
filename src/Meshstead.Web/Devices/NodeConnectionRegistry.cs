using System.Collections.Concurrent;
using Meshstead.Devices;
using Meshstead.NodeProtocol;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Devices;

/// <summary>
/// Tracks live <c>/hubs/node</c> companion connections, holds a 60-second reconnect grace window
/// so brief Wi-Fi/SignalR blips do not bust Anthropic prompt caches, tracks in-flight tool call
/// completions, and supports immediate socket teardown on revoke, deactivation, or org kill-switch.
/// </summary>
public sealed class NodeConnectionRegistry(TimeProvider clock)
{
    public static readonly TimeSpan ReconnectGrace = TimeSpan.FromSeconds(NodeLimits.ReconnectGraceSeconds);

    private sealed class DeviceState
    {
        public Guid DeviceId { get; init; }
        public Guid OrgId { get; init; }
        public Guid PersonId { get; init; }
        public string Name { get; set; } = "";
        public string Slug { get; set; } = "";
        public string? ConnectionId { get; set; }
        public HubCallerContext? HubContext { get; set; }
        public NodeFilesPosture FilesPosture { get; set; } = NodeFilesPosture.Off;
        public NodeShellPosture ShellPosture { get; set; } = NodeShellPosture.Off;
        public int AllowedRootCount { get; set; }
        public string? Os { get; set; }
        public string? Arch { get; set; }
        public string? ClientVersion { get; set; }
        public DateTimeOffset? ConnectedAt { get; set; }
        public DateTimeOffset? DisconnectedAt { get; set; }
        public TaskCompletionSource<string>? ReconnectWaiter { get; set; }
    }

    public sealed class PendingCall
    {
        public required Guid DeviceId { get; init; }
        public required string CallKey { get; init; }
        public required TaskCompletionSource<NodeBridgeCallResult> Tcs { get; init; }
        public Func<NodeBridgeStatusUpdate, Task>? OnStatus { get; init; }
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, DeviceState> _devices = new();
    private readonly Dictionary<string, Guid> _byConnection = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingCall> _pendingCalls = new(StringComparer.Ordinal);

    public void RegisterConnection(HubCallerContext context, UserDevice device)
    {
        HubCallerContext? superseded = null;
        TaskCompletionSource<string>? waiter = null;
        var now = clock.GetUtcNow();

        lock (_lock)
        {
            if (_devices.TryGetValue(device.Id, out var existing))
            {
                if (existing.ConnectionId is { } oldConn && oldConn != context.ConnectionId)
                {
                    _byConnection.Remove(oldConn);
                    superseded = existing.HubContext;
                }
                existing.Name = device.Name;
                existing.Slug = NodeCrypto.ToSlug(device.Name, device.Id);
                existing.ConnectionId = context.ConnectionId;
                existing.HubContext = context;
                existing.ConnectedAt = now;
                existing.DisconnectedAt = null;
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
                    Name = device.Name,
                    Slug = NodeCrypto.ToSlug(device.Name, device.Id),
                    ConnectionId = context.ConnectionId,
                    HubContext = context,
                    Os = device.Os,
                    Arch = device.Arch,
                    ClientVersion = device.ClientVersion,
                    ConnectedAt = now,
                };
            }

            _byConnection[context.ConnectionId] = device.Id;
        }

        waiter?.TrySetResult(context.ConnectionId);
        superseded?.Abort();
    }

    public void RecordHello(string connectionId, NodeHello hello)
    {
        lock (_lock)
        {
            if (!_byConnection.TryGetValue(connectionId, out var deviceId)) return;
            if (!_devices.TryGetValue(deviceId, out var state)) return;
            state.FilesPosture = hello.Posture.Files;
            state.ShellPosture = hello.Posture.Shell;
            state.AllowedRootCount = hello.Posture.AllowedRootCount;
            state.Os = hello.Os;
            state.Arch = hello.Arch;
            state.ClientVersion = hello.ClientVersion;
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

    public void OnDisconnected(string connectionId)
    {
        Guid? disconnectedDevice = null;
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            if (!_byConnection.Remove(connectionId, out var deviceId)) return;
            if (!_devices.TryGetValue(deviceId, out var state)) return;
            if (state.ConnectionId != connectionId) return;

            state.ConnectionId = null;
            state.HubContext = null;
            state.DisconnectedAt = now;
            disconnectedDevice = deviceId;
        }

        if (disconnectedDevice is { } id)
            FailCallsForDevice(id, "DeviceDisconnected", "The paired device disconnected before returning a result.");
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
            if (state.DisconnectedAt is not { } disc || clock.GetUtcNow() - disc > ReconnectGrace)
                return null;
            waiter = state.ReconnectWaiter ??= new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            return await waiter.Task.WaitAsync(wait, clock, ct).ConfigureAwait(false);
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
        var now = clock.GetUtcNow();
        var list = new List<NodeBridgeDevice>();
        lock (_lock)
        {
            PruneExpiredGraceLocked(now);
            foreach (var s in _devices.Values)
            {
                if (s.OrgId != orgId || s.PersonId != personId) continue;
                var online = s.ConnectionId is not null;
                var inGrace = !online && s.DisconnectedAt is { } disc && now - disc <= ReconnectGrace;
                if (!online && !inGrace) continue;
                list.Add(ToSnapshot(s, online, inGrace));
            }
        }
        return list;
    }

    public NodeBridgeDevice? GetLiveOverlay(Guid deviceId)
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var s)) return null;
            var online = s.ConnectionId is not null;
            var inGrace = !online && s.DisconnectedAt is { } disc && now - disc <= ReconnectGrace;
            if (!online && !inGrace) return null;
            return ToSnapshot(s, online, inGrace);
        }
    }

    public PendingCall RegisterPendingCall(Guid deviceId, string callKey, Func<NodeBridgeStatusUpdate, Task>? onStatus)
    {
        var pending = new PendingCall
        {
            DeviceId = deviceId,
            CallKey = callKey,
            Tcs = new TaskCompletionSource<NodeBridgeCallResult>(TaskCreationOptions.RunContinuationsAsynchronously),
            OnStatus = onStatus,
        };
        if (!_pendingCalls.TryAdd(callKey, pending))
            throw new InvalidOperationException($"Call key '{callKey}' is already pending.");
        return pending;
    }

    public void RemovePendingCall(string callKey) => _pendingCalls.TryRemove(callKey, out _);

    public async Task ReportStatusAsync(string connectionId, NodeToolStatusUpdate update)
    {
        if (!TryGetDeviceForConnection(connectionId, out var deviceId)) return;
        if (_pendingCalls.TryGetValue(update.CallKey, out var pending)
            && pending.DeviceId == deviceId
            && pending.OnStatus is { } callback)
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

    public void CompleteCall(string connectionId, NodeToolResponse response)
    {
        if (!TryGetDeviceForConnection(connectionId, out var deviceId)) return;
        if (_pendingCalls.TryGetValue(response.CallKey, out var pending) && pending.DeviceId == deviceId)
        {
            _pendingCalls.TryRemove(response.CallKey, out _);
            pending.Tcs.TrySetResult(new NodeBridgeCallResult(
                response.Ok,
                response.Content,
                response.ErrorCode == NodeToolErrorCode.None ? null : response.ErrorCode.ToString(),
                response.ErrorMessage,
                response.Truncated));
        }
    }

    /// <summary>Immediately aborts and removes a revoked device (clearing any reconnect grace window).</summary>
    public void AbortDevice(Guid deviceId)
    {
        HubCallerContext? ctx = null;
        TaskCompletionSource<string>? waiter = null;
        lock (_lock)
        {
            if (_devices.Remove(deviceId, out var state))
            {
                if (state.ConnectionId is { } conn) _byConnection.Remove(conn);
                ctx = state.HubContext;
                waiter = state.ReconnectWaiter;
            }
        }
        waiter?.TrySetCanceled();
        FailCallsForDevice(deviceId, "DeviceRevoked", "The paired device was revoked.");
        ctx?.Abort();
    }

    /// <summary>Immediately aborts all devices belonging to a deactivated person.</summary>
    public void AbortPerson(Guid personId)
    {
        List<(Guid DeviceId, HubCallerContext? Ctx, TaskCompletionSource<string>? Waiter)> removed = [];
        lock (_lock)
        {
            foreach (var state in _devices.Values.Where(s => s.PersonId == personId).ToList())
            {
                _devices.Remove(state.DeviceId);
                if (state.ConnectionId is { } conn) _byConnection.Remove(conn);
                removed.Add((state.DeviceId, state.HubContext, state.ReconnectWaiter));
            }
        }
        foreach (var (id, ctx, waiter) in removed)
        {
            waiter?.TrySetCanceled();
            FailCallsForDevice(id, "AccountDeactivated", "Your account was deactivated.");
            ctx?.Abort();
        }
    }

    /// <summary>Immediately aborts all devices in an org when <c>Organization.AllowPersonalDevices</c> is turned off.</summary>
    public void AbortOrg(Guid orgId)
    {
        List<(Guid DeviceId, HubCallerContext? Ctx, TaskCompletionSource<string>? Waiter)> removed = [];
        lock (_lock)
        {
            foreach (var state in _devices.Values.Where(s => s.OrgId == orgId).ToList())
            {
                _devices.Remove(state.DeviceId);
                if (state.ConnectionId is { } conn) _byConnection.Remove(conn);
                removed.Add((state.DeviceId, state.HubContext, state.ReconnectWaiter));
            }
        }
        foreach (var (id, ctx, waiter) in removed)
        {
            waiter?.TrySetCanceled();
            FailCallsForDevice(id, "OrgDisabled", NodeAccess.OrgDisabledRefusal);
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
                pending.Tcs.TrySetResult(new NodeBridgeCallResult(false, "", code, message));
        }
    }

    private void PruneExpiredGraceLocked(DateTimeOffset now)
    {
        foreach (var state in _devices.Values.Where(s => s.ConnectionId is null && s.DisconnectedAt is { } d && now - d > ReconnectGrace).ToList())
            _devices.Remove(state.DeviceId);
    }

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
        s.DisconnectedAt);
}
