using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Abstraction for creating and connecting a <see cref="WebSocket"/> so <see cref="SignalRNodeClient"/>
/// works identically against real servers (<see cref="ClientWebSocket"/>) and ASP.NET Core <c>TestServer</c>.
/// </summary>
public delegate Task<WebSocket> NodeWebSocketConnector(Uri hubUri, string bearerToken, CancellationToken ct);

/// <summary>
/// Reflection-free NativeAOT SignalR JSON Hub Protocol client over WebSockets.
/// Authenticates strictly via the <c>Authorization: Bearer msn_...</c> HTTP header (never query strings),
/// maintains a 15-minute bounded <see cref="NodeCallLedger"/> for at-most-once execution, and holds a
/// 15-second reconnect grace window before killing in-flight process groups on disconnect.
/// </summary>
public sealed class SignalRNodeClient
{
    public static readonly string ClientVersion = ResolveClientVersion();

    private static string ResolveClientVersion()
    {
        var raw = typeof(SignalRNodeClient).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(raw))
            return "0.4.0-dev";
        var plus = raw.IndexOf('+', StringComparison.Ordinal);
        return (plus >= 0 ? raw[..plus] : raw).Trim();
    }

    private readonly Uri _hubUri;
    private readonly NodeCredentials _credentials;
    private readonly NodePolicyHolder _policyHolder;
    private NodePolicy _policy => _policyHolder.Current;
    private readonly NodeFileToolExecutor _executor;
    private readonly NodeWorkspaceExecutor? _workspaceExecutor;
    private readonly NodeAcpRunner? _acpRunner;
    private readonly NodeLanBridgeRunner? _lanBridgeRunner;
    private readonly NodeCuaLeaseManager _cuaLeaseManager;
    private readonly NodeMcpLeaseManager? _mcpLeaseManager;
    private readonly NodeMcpManager? _mcpManager;
    private readonly NodeWebSocketConnector _connector;
    private readonly Action<string>? _log;
    private readonly Action? _onStateChanged;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _disconnectGrace;
    private readonly NodeCallLedger _ledger;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Lock _sessionLock = new();
    private readonly ConcurrentDictionary<(string CallKey, string RequestId), TaskCompletionSource<NodeAcpLoopbackToolCallResult>> _pendingLoopbackCalls = new();

    private WebSocket? _activeSocket;
    private CancellationTokenSource? _disconnectGraceCts;
    private volatile bool _connected;
    private volatile string _state = "disconnected";
    private DateTimeOffset? _connectedSince;
    private string? _lastError;

    public SignalRNodeClient(
        NodeCredentials credentials,
        NodePolicy policy,
        NodeFileToolExecutor executor,
        NodeWebSocketConnector? connector = null,
        Action<string>? log = null,
        TimeSpan? disconnectGrace = null,
        TimeProvider? clock = null,
        NodeCallLedger? ledger = null,
        NodeCuaLeaseManager? cuaLeaseManager = null,
        Action? onStateChanged = null,
        NodeMcpLeaseManager? mcpLeaseManager = null,
        NodeMcpManager? mcpManager = null,
        NodeLanBridgeRunner? lanBridgeRunner = null,
        NodeWorkspaceExecutor? workspaceExecutor = null,
        NodeAcpRunner? acpRunner = null)
        : this(
            credentials,
            new NodePolicyHolder(policy),
            executor,
            connector,
            log,
            disconnectGrace,
            clock,
            ledger,
            cuaLeaseManager,
            onStateChanged,
            mcpLeaseManager,
            mcpManager,
            lanBridgeRunner,
            workspaceExecutor,
            acpRunner) { }

    public SignalRNodeClient(
        NodeCredentials credentials,
        NodePolicyHolder policyHolder,
        NodeFileToolExecutor executor,
        NodeWebSocketConnector? connector = null,
        Action<string>? log = null,
        TimeSpan? disconnectGrace = null,
        TimeProvider? clock = null,
        NodeCallLedger? ledger = null,
        NodeCuaLeaseManager? cuaLeaseManager = null,
        Action? onStateChanged = null,
        NodeMcpLeaseManager? mcpLeaseManager = null,
        NodeMcpManager? mcpManager = null,
        NodeLanBridgeRunner? lanBridgeRunner = null,
        NodeWorkspaceExecutor? workspaceExecutor = null,
        NodeAcpRunner? acpRunner = null)
    {
        _credentials = credentials;
        _policyHolder = policyHolder ?? throw new ArgumentNullException(nameof(policyHolder));
        _executor = executor;
        _workspaceExecutor = workspaceExecutor;
        _acpRunner = acpRunner;
        _lanBridgeRunner = lanBridgeRunner;
        _cuaLeaseManager = cuaLeaseManager ?? executor.CuaLeaseManager;
        _mcpLeaseManager = mcpLeaseManager ?? executor.McpLeaseManager;
        _mcpManager = mcpManager ?? executor.McpManager;
        _hubUri = BuildHubWebSocketUri(credentials.ServerUrl, credentials.HubPath);
        _connector = connector ?? DefaultConnectAsync;
        _log = log;
        _onStateChanged = onStateChanged;
        _clock = clock ?? TimeProvider.System;
        _disconnectGrace = disconnectGrace ?? TimeSpan.FromSeconds(NodeLimits.ExecReconnectGraceSeconds);
        _ledger = ledger ?? new NodeCallLedger(clock: _clock);
    }

    public bool IsConnected => _connected;
    public string State => _state;
    public DateTimeOffset? ConnectedSince => _connectedSince;
    public string? LastError => _lastError;
    public NodeCallLedger Ledger => _ledger;

    /// <summary>Re-sends <c>NodeHello</c> over the live WebSocket so hot-reloaded <c>policy.json</c> postures take effect immediately without disconnecting.</summary>
    public async Task<bool> SendHelloUpdateAsync(CancellationToken ct)
    {
        WebSocket? ws;
        lock (_sessionLock)
            ws = _activeSocket;
        if (ws is null || ws.State != WebSocketState.Open)
            return false;

        var hello = BuildHello();
        await SendRawAsync(ws, SignalRFraming.EncodeHello(hello), ct).ConfigureAwait(false);
        _onStateChanged?.Invoke();
        return true;
    }

    private NodeHello BuildHello()
    {
        if (_policy.Profile == NodeDeviceProfile.LanBridge && _lanBridgeRunner is not null)
        {
            return NodeMcpPayloadCapper.CapHello(new NodeHello(
                NodeLimits.ProtocolVersion,
                ClientVersion,
                RuntimeInformation.OSDescription,
                RuntimeInformation.OSArchitecture.ToString(),
                Environment.MachineName,
                _policy.ToPosture(),
                _lanBridgeRunner.GetCapabilities(),
                McpServers: _lanBridgeRunner.AdvertisedMcpServers,
                BridgeServices: _lanBridgeRunner.AdvertisedServices,
                Profile: NodeDeviceProfile.LanBridge,
                WorkspacePosture: NodeWorkspacePosture.Scrubbed,
                AllowGitWorktrees: false,
                WorkspaceRoots: [],
                Agents: [],
                AllowGitClones: false,
                CloneOnly: false));
        }

        if (_policy.Profile == NodeDeviceProfile.WorkspaceHost)
        {
            return NodeMcpPayloadCapper.CapHello(new NodeHello(
                NodeLimits.ProtocolVersion,
                ClientVersion,
                RuntimeInformation.OSDescription,
                RuntimeInformation.OSArchitecture.ToString(),
                Environment.MachineName,
                _policy.ToPosture(),
                [.. NodeWorkspaceToolNames.All, NodeToolNames.AcpTurn],
                McpServers: null,
                BridgeServices: null,
                Profile: NodeDeviceProfile.WorkspaceHost,
                WorkspacePosture: _policy.WorkspacePosture,
                AllowGitWorktrees: _policy.AllowGitWorktrees,
                WorkspaceRoots: _policy.GetAdvertisedWorkspaceRoots(),
                Agents: _policy.GetAdvertisedAgents(),
                AllowGitClones: _policy.AllowGitClones,
                CloneOnly: _policy.CloneOnly));
        }

        return NodeMcpPayloadCapper.CapHello(new NodeHello(
            NodeLimits.ProtocolVersion,
            ClientVersion,
            RuntimeInformation.OSDescription,
            RuntimeInformation.OSArchitecture.ToString(),
            Environment.MachineName,
            _policy.ToPosture(),
            NodeToolNames.Phase4All,
            McpServers: _mcpManager?.GetAdvertisedServers(),
            Profile: _policy.Profile,
            WorkspacePosture: _policy.WorkspacePosture,
            AllowGitWorktrees: _policy.AllowGitWorktrees,
            WorkspaceRoots: _policy.GetAdvertisedWorkspaceRoots(),
            Agents: _policy.GetAdvertisedAgents(),
            AllowGitClones: _policy.AllowGitClones,
            CloneOnly: _policy.CloneOnly));
    }

    public NodeDaemonStatus GetStatus(int pendingApprovals) => new(
        _connected,
        _credentials.ServerUrl,
        _credentials.DeviceId,
        _credentials.DeviceName,
        _state,
        _policy.ToPosture(),
        pendingApprovals,
        _connectedSince,
        _lastError,
        _cuaLeaseManager.TryGetActive(out var leaseExpiresAt) ? leaseExpiresAt : null,
        _mcpLeaseManager?.GetActiveExpiries(),
        _policy.Profile);

    public static Uri BuildHubWebSocketUri(string serverUrl, string hubPath)
    {
        var baseUri = new Uri(serverUrl.TrimEnd('/') + "/");
        var wsScheme = baseUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        var path = hubPath.StartsWith('/') ? hubPath : "/" + hubPath;
        var builder = new UriBuilder(baseUri)
        {
            Scheme = wsScheme,
            Path = baseUri.AbsolutePath.TrimEnd('/') + path,
            Query = "",
            Fragment = "",
        };
        return builder.Uri;
    }

    private static async Task<WebSocket> DefaultConnectAsync(Uri hubUri, string bearerToken, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + bearerToken);
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(NodeLimits.KeepAliveSeconds);
        await ws.ConnectAsync(hubUri, ct).ConfigureAwait(false);
        return ws;
    }

    /// <summary>Runs a single connected session until disconnected or cancelled.</summary>
    public async Task RunOnceAsync(CancellationToken ct, TaskCompletionSource? onConnected = null)
    {
        _state = "connecting";
        _lastError = null;
        using var ws = await _connector(_hubUri, _credentials.Token, ct).ConfigureAwait(false);

        // 1. SignalR JSON Hub Protocol v1 handshake.
        await SendRawAsync(ws, SignalRFraming.HandshakeFrame, ct).ConfigureAwait(false);
        var handshakeDone = false;
        byte[] remainder = [];

        var recvChunk = new byte[16 * 1024];
        while (!handshakeDone)
        {
            var (frames, closed) = await ReceiveFramesAsync(ws, recvChunk, remainder, ct).ConfigureAwait(false);
            remainder = frames.Remainder;
            if (closed && frames.Frames.Count == 0)
                throw new WebSocketException("Server closed connection before SignalR handshake completed.");

            foreach (var frame in frames.Frames)
            {
                if (!handshakeDone)
                {
                    if (!SignalRFraming.TryParseHandshakeResponse(frame, out var error))
                        throw new InvalidOperationException(error ?? "SignalR handshake failed.");
                    handshakeDone = true;
                }
                else
                {
                    await HandleHubFrameAsync(ws, frame, ct).ConfigureAwait(false);
                }
            }
        }

        // 2. Send NodeHello with coarse posture.
        var hello = BuildHello();
        await SendRawAsync(ws, SignalRFraming.EncodeHello(hello), ct).ConfigureAwait(false);

        CancelDisconnectGraceTimer();
        lock (_sessionLock)
            _activeSocket = ws;

        _connected = true;
        _state = "connected";
        _connectedSince = _clock.GetUtcNow();
        _onStateChanged?.Invoke();

        // 2b. Deliver any buffered tool results completed during a <15s disconnect grace window,
        // and re-sync any in-flight status banners (e.g. awaiting_approval).
        await FlushPendingLedgerUpdatesAsync(ws, ct).ConfigureAwait(false);

        onConnected?.TrySetResult();
        _log?.Invoke($"Connected to {_hubUri} as '{_credentials.DeviceName}' (files: {_policy.FilesPosture}, shell: {_policy.ShellPosture}, screen: {_policy.ScreenPosture}, cua: {_policy.CuaPosture}, roots: {_policy.AllowedRoots.Count}).");

        // 3. Receive loop + periodic keepalive ping.
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pingTask = KeepAliveLoopAsync(ws, sessionCts.Token);
        try
        {
            while (!sessionCts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var (frames, closed) = await ReceiveFramesAsync(ws, recvChunk, remainder, sessionCts.Token).ConfigureAwait(false);
                remainder = frames.Remainder;
                foreach (var frame in frames.Frames)
                {
                    var keepGoing = await HandleHubFrameAsync(ws, frame, sessionCts.Token).ConfigureAwait(false);
                    if (!keepGoing)
                        return;
                }
                if (closed) break;
            }
        }
        finally
        {
            _connected = false;
            _state = "disconnected";
            _onStateChanged?.Invoke();
            lock (_sessionLock)
            {
                if (ReferenceEquals(_activeSocket, ws))
                    _activeSocket = null;
            }

            if (_cuaLeaseManager.Revoke("Disconnected from server"))
                _log?.Invoke("Revoked active CUA desktop control lease on disconnect.");
            if (_mcpLeaseManager is not null && _mcpLeaseManager.RevokeAll("Disconnected from server") > 0)
                _log?.Invoke("Revoked active local MCP leases on disconnect.");

            FailPendingLoopbackCalls("Disconnected from server.");

            await sessionCts.CancelAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                // Daemon shutting down: kill all in-flight process groups immediately.
                CancelDisconnectGraceTimer();
                _ledger.CancelAllInFlight();
                _acpRunner?.CancelAll();
                _workspaceExecutor?.StopAllProcesses();
            }
            else if (_ledger.InFlightCount > 0)
            {
                // Socket dropped mid-command: hold in-flight commands for the 15s reconnect grace window
                // before killing their process groups.
                StartDisconnectGraceTimer();
            }

            try { await pingTask.ConfigureAwait(false); } catch { }
            if (ws.State == WebSocketState.Open)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "client closing", CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }
    }

    /// <summary>Runs continuously with exponential backoff reconnect until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunForeverAsync(CancellationToken ct)
    {
        int[] delays = [1, 2, 5, 15, 30];
        var attempt = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(ct).ConfigureAwait(false);
                    attempt = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (WebSocketException ex) when (ex.Message.Contains("401", StringComparison.Ordinal) || ex.Message.Contains("403", StringComparison.Ordinal))
                {
                    _lastError = "Authentication rejected by server (401/403). Token may be revoked or personal devices disabled by your org.";
                    _state = "unauthorized";
                    _log?.Invoke(_lastError);
                    _ledger.CancelAllInFlight();
                    return;
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _state = "reconnecting";
                    _log?.Invoke($"Disconnected: {ex.Message}");
                }

                var waitSeconds = delays[Math.Min(attempt, delays.Length - 1)];
                attempt++;
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(waitSeconds), _clock, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            CancelDisconnectGraceTimer();
            _ledger.CancelAllInFlight();
            _acpRunner?.CancelAll();
            _workspaceExecutor?.StopAllProcesses();
        }
    }

    private async Task FlushPendingLedgerUpdatesAsync(WebSocket ws, CancellationToken ct)
    {
        foreach (var response in _ledger.GetUndeliveredCompleted())
        {
            if (await TrySendResultAsync(ws, response, ct).ConfigureAwait(false))
                _ledger.MarkDelivered(response.CallKey);
        }

        foreach (var status in _ledger.GetInFlightStatuses())
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                    await SendRawAsync(ws, SignalRFraming.EncodeToolStatus(status), ct).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private void StartDisconnectGraceTimer()
    {
        CancellationTokenSource cts;
        lock (_sessionLock)
        {
            _disconnectGraceCts?.Cancel();
            _disconnectGraceCts?.Dispose();
            cts = new CancellationTokenSource();
            _disconnectGraceCts = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_disconnectGrace, _clock, cts.Token).ConfigureAwait(false);
                if (!cts.IsCancellationRequested && !_connected)
                {
                    var killed = _ledger.CancelAllInFlight();
                    if (killed > 0)
                        _log?.Invoke($"Reconnect grace ({_disconnectGrace.TotalSeconds:0}s) expired; terminated {killed} in-flight call(s).");
                }
            }
            catch (OperationCanceledException)
            {
                // Reconnected within grace window or shutting down.
            }
        }, CancellationToken.None);
    }

    private void CancelDisconnectGraceTimer()
    {
        CancellationTokenSource? old;
        lock (_sessionLock)
        {
            old = _disconnectGraceCts;
            _disconnectGraceCts = null;
        }
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    private WebSocket? GetCurrentSocket()
    {
        lock (_sessionLock)
            return _activeSocket;
    }

    private async Task<bool> HandleHubFrameAsync(WebSocket ws, byte[] frame, CancellationToken ct)
    {
        var envelope = SignalRFraming.ParseEnvelope(frame);
        if (envelope is null) return true;

        switch (envelope.Type)
        {
            case SignalRFraming.TypePing:
                await SendRawAsync(ws, SignalRFraming.PingFrame, ct).ConfigureAwait(false);
                return true;

            case SignalRFraming.TypeClose:
                _lastError = envelope.Error ?? "Server closed connection.";
                _log?.Invoke($"Server closed hub connection: {_lastError}");
                return false;

            case SignalRFraming.TypeInvocation:
                if (string.Equals(envelope.Target, NodeHubMethods.ExecuteTool, StringComparison.Ordinal)
                    && SignalRFraming.TryReadFirstArg(envelope, NodeProtocolJsonContext.Default.NodeToolRequest, out var toolReq)
                    && toolReq is not null)
                {
                    _ = Task.Run(() => RunToolInvocationAsync(toolReq), CancellationToken.None);
                }
                else if (string.Equals(envelope.Target, NodeHubMethods.CancelTool, StringComparison.Ordinal)
                    && SignalRFraming.TryReadFirstArg(envelope, NodeProtocolJsonContext.Default.NodeCancelRequest, out var cancelReq)
                    && cancelReq is not null)
                {
                    _ledger.CancelCall(cancelReq.CallKey);
                    _acpRunner?.CancelTurn(cancelReq.CallKey);
                    if (_cuaLeaseManager.Revoke($"Cancelled tool call {cancelReq.CallKey}: {cancelReq.Reason}"))
                        _log?.Invoke($"Revoked active CUA desktop control lease on CancelTool ({cancelReq.CallKey}).");
                    if (_mcpLeaseManager is not null && _mcpLeaseManager.RevokeAll($"Cancelled tool call {cancelReq.CallKey}: {cancelReq.Reason}") > 0)
                        _log?.Invoke($"Revoked active local MCP leases on CancelTool ({cancelReq.CallKey}).");
                }
                else if (string.Equals(envelope.Target, NodeHubMethods.DeliverAcpPermissionDecision, StringComparison.Ordinal)
                    && SignalRFraming.TryReadAcpPermissionDecision(envelope, out var permDecision)
                    && permDecision is not null)
                {
                    _acpRunner?.DeliverServerPermissionDecision(permDecision);
                }
                else if (string.Equals(envelope.Target, NodeHubMethods.DeliverAcpLoopbackToolResult, StringComparison.Ordinal)
                    && SignalRFraming.TryReadAcpLoopbackToolResult(envelope, out var loopbackResult)
                    && loopbackResult is not null)
                {
                    DeliverAcpLoopbackToolResult(loopbackResult);
                }
                return true;

            default:
                return true;
        }
    }

    private async Task RunToolInvocationAsync(NodeToolRequest req)
    {
        var action = _ledger.TryBegin(req.CallKey, out var callCts, out var cachedResponse, out var lastStatus);
        if (action == CallLedgerAction.ReplayCompleted && cachedResponse is not null)
        {
            var ws = GetCurrentSocket();
            if (ws is not null && await TrySendResultAsync(ws, cachedResponse, CancellationToken.None).ConfigureAwait(false))
                _ledger.MarkDelivered(req.CallKey);
            return;
        }

        if (action == CallLedgerAction.AlreadyInFlight)
        {
            // Never start a duplicate execution for an in-flight CallKey; re-emit its latest status if any.
            if (lastStatus is not null)
                await TrySendStatusToCurrentSocketAsync(lastStatus).ConfigureAwait(false);
            return;
        }

        NodeToolResponse response;
        try
        {
            if (_policy.Profile == NodeDeviceProfile.LanBridge && _lanBridgeRunner is not null)
            {
                response = await _lanBridgeRunner.ExecuteAsync(req, callCts!.Token).ConfigureAwait(false);
            }
            else if (string.Equals(req.Tool, NodeToolNames.AcpTurn, StringComparison.Ordinal))
            {
                if (_policy.Profile == NodeDeviceProfile.LanBridge || _acpRunner is null)
                {
                    response = new NodeToolResponse(
                        req.CallKey,
                        Ok: false,
                        Content: "",
                        ErrorCode: NodeToolErrorCode.PolicyOff,
                        ErrorMessage: "ACP bridged agents are not enabled on this node.");
                }
                else
                {
                    response = await _acpRunner.ExecuteTurnAsync(
                        req,
                        SendAcpEventAsync,
                        callCts!.Token,
                        InvokeAcpLoopbackToolAsync).ConfigureAwait(false);
                }
            }
            else if (NodeWorkspaceToolNames.IsWorkspaceTool(req.Tool))
            {
                if (_policy.Profile == NodeDeviceProfile.LanBridge || _workspaceExecutor is null)
                {
                    response = new NodeToolResponse(
                        req.CallKey,
                        Ok: false,
                        Content: "",
                        ErrorCode: NodeToolErrorCode.PolicyOff,
                        ErrorMessage: "Workspace tools are not enabled on this node.");
                }
                else
                {
                    response = await _workspaceExecutor.ExecuteAsync(req, callCts!.Token).ConfigureAwait(false);
                }
            }
            else if (_policy.Profile == NodeDeviceProfile.WorkspaceHost)
            {
                response = new NodeToolResponse(
                    req.CallKey,
                    Ok: false,
                    Content: "",
                    ErrorCode: NodeToolErrorCode.PolicyOff,
                    ErrorMessage: $"Desktop tool '{req.Tool}' is disabled in WorkspaceHost profile.");
            }
            else
            {
                response = await _executor.ExecuteAsync(
                    req,
                    async status =>
                    {
                        _ledger.RecordStatus(req.CallKey, status);
                        await TrySendStatusToCurrentSocketAsync(status).ConfigureAwait(false);
                    },
                    callCts!.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            response = new NodeToolResponse(
                req.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.Cancelled,
                ErrorMessage: "Device tool execution was cancelled.");
        }
        catch (Exception ex)
        {
            response = new NodeToolResponse(
                req.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InternalError,
                ErrorMessage: NodeSecretScrubber.Scrub($"Device tool failed: {ex.Message}", _credentials.Token));
        }

        // Record completion in the ledger BEFORE checking the live socket so a concurrent reconnect flush
        // can never miss an undelivered result (NodeConnectionRegistry.CompleteCall is idempotent).
        _ledger.Complete(req.CallKey, response, delivered: false);

        var currentWs = GetCurrentSocket();
        if (currentWs is not null && currentWs.State == WebSocketState.Open)
        {
            if (await TrySendResultAsync(currentWs, response, CancellationToken.None).ConfigureAwait(false))
                _ledger.MarkDelivered(req.CallKey);
        }
    }

    private async Task TrySendStatusToCurrentSocketAsync(NodeToolStatusUpdate status)
    {
        var ws = GetCurrentSocket();
        if (ws is null || ws.State != WebSocketState.Open) return;
        try
        {
            await SendRawAsync(ws, SignalRFraming.EncodeToolStatus(status), CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

    internal bool DeliverAcpLoopbackToolResult(NodeAcpLoopbackToolCallResult result)
    {
        if (result is null || string.IsNullOrWhiteSpace(result.CallKey) || string.IsNullOrWhiteSpace(result.RequestId))
            return false;

        if (!_pendingLoopbackCalls.TryRemove((result.CallKey, result.RequestId), out var tcs))
            return false;

        return tcs.TrySetResult(result);
    }

    internal async Task<NodeAcpLoopbackToolCallResult> InvokeAcpLoopbackToolAsync(
        NodeAcpLoopbackToolCallRequest request,
        CancellationToken ct)
    {
        var ws = GetCurrentSocket();
        if (ws is null || ws.State != WebSocketState.Open)
        {
            return new NodeAcpLoopbackToolCallResult(
                request.CallKey,
                request.RequestId,
                Ok: false,
                Content: "Node is not connected to server.",
                IsError: true);
        }

        var key = (request.CallKey, request.RequestId);
        var tcs = new TaskCompletionSource<NodeAcpLoopbackToolCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingLoopbackCalls[key] = tcs;

        try
        {
            var encoded = SignalRFraming.EncodeAcpLoopbackToolCall(request);
            await SendRawAsync(ws, encoded, ct).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new NodeAcpLoopbackToolCallResult(
                request.CallKey,
                request.RequestId,
                Ok: false,
                Content: "Loopback tool call was cancelled or timed out.",
                IsError: true);
        }
        catch (Exception ex)
        {
            return new NodeAcpLoopbackToolCallResult(
                request.CallKey,
                request.RequestId,
                Ok: false,
                Content: NodeSecretScrubber.Scrub($"Failed to invoke loopback tool: {ex.Message}", _credentials.Token),
                IsError: true);
        }
        finally
        {
            _pendingLoopbackCalls.TryRemove(key, out _);
        }
    }

    private void FailPendingLoopbackCalls(string reason)
    {
        foreach (var kv in _pendingLoopbackCalls)
        {
            if (_pendingLoopbackCalls.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetResult(new NodeAcpLoopbackToolCallResult(
                    kv.Key.CallKey,
                    kv.Key.RequestId,
                    Ok: false,
                    Content: reason,
                    IsError: true));
            }
        }
    }

    internal async Task SendAcpEventAsync(NodeAcpStreamEvent acpEvent)
    {
        var ws = GetCurrentSocket();
        if (ws is null || ws.State != WebSocketState.Open) return;
        try
        {
            var encoded = SignalRFraming.EncodeAcpEvent(acpEvent);
            await SendRawAsync(ws, encoded, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Failed to send ACP stream event #{acpEvent.Seq} ({acpEvent.Kind}) for {acpEvent.CallKey}: {ex.Message}");
        }
    }

    internal async Task<bool> TrySendResultAsync(WebSocket ws, NodeToolResponse response, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return false;

        // If this response carries a binary payload (e.g. device_screenshot PNG), stream bounded Base64 chunks
        // first so every single WebSocket frame stays strictly under NodeLimits.MaxHubFrameBytes (512 KB).
        if (response.Ok && response.HasBinary && response.BinaryData is { Length: > 0 } binary)
        {
            var chunkSize = NodeLimits.MaxBinaryChunkRawBytes;
            var totalChunks = (binary.Length + chunkSize - 1) / chunkSize;
            var mediaType = string.IsNullOrWhiteSpace(response.BinaryMediaType) ? "image/png" : response.BinaryMediaType;

            for (var i = 0; i < totalChunks; i++)
            {
                var offset = i * chunkSize;
                var len = Math.Min(chunkSize, binary.Length - offset);
                var chunk = new NodeToolChunk(
                    response.CallKey,
                    i,
                    totalChunks,
                    Convert.ToBase64String(binary, offset, len),
                    mediaType);
                var chunkFrame = SignalRFraming.EncodeToolChunk(chunk);
                try
                {
                    await SendRawAsync(ws, chunkFrame, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"Failed to send binary chunk {i + 1}/{totalChunks} for {response.CallKey}: {ex.Message}");
                    return false;
                }
            }
        }

        byte[] encoded;
        try
        {
            encoded = SignalRFraming.EncodeToolResult(response);
        }
        catch (InvalidOperationException)
        {
            var fallback = new NodeToolResponse(
                response.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.TooLarge,
                ErrorMessage: $"Tool result exceeded the {NodeLimits.MaxHubFrameBytes} byte hub frame limit; read a smaller page with max_lines.");
            encoded = SignalRFraming.EncodeToolResult(fallback);
        }

        try
        {
            await SendRawAsync(ws, encoded, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Failed to send tool result for {response.CallKey}: {ex.Message}");
            return false;
        }
    }

    private async Task KeepAliveLoopAsync(WebSocket ws, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(NodeLimits.KeepAliveSeconds));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (ws.State != WebSocketState.Open) break;
            try
            {
                await SendRawAsync(ws, SignalRFraming.PingFrame, ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
        }
    }

    private async Task SendRawAsync(WebSocket ws, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static async Task<((List<byte[]> Frames, byte[] Remainder) Parsed, bool Closed)> ReceiveFramesAsync(
        WebSocket ws,
        byte[] chunk,
        byte[] priorRemainder,
        CancellationToken ct)
    {
        var buffer = new MemoryStream();
        if (priorRemainder.Length > 0)
            buffer.Write(priorRemainder);

        while (true)
        {
            var result = await ws.ReceiveAsync(chunk, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                var split = SignalRFraming.SplitFrames(buffer.ToArray(), out var rem);
                return ((split, rem), true);
            }

            if (buffer.Length + result.Count > NodeLimits.MaxHubFrameBytes)
                throw new InvalidOperationException($"Incoming WebSocket message exceeds {NodeLimits.MaxHubFrameBytes} bytes.");

            buffer.Write(chunk, 0, result.Count);
            if (result.EndOfMessage)
            {
                var split = SignalRFraming.SplitFrames(buffer.ToArray(), out var rem);
                return ((split, rem), false);
            }
        }
    }
}
