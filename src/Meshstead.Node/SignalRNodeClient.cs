using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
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
/// Authenticates strictly via the <c>Authorization: Bearer msn_...</c> HTTP header (never query strings).
/// </summary>
public sealed class SignalRNodeClient
{
    public const string ClientVersion = "0.1.0-phase1";

    private readonly Uri _hubUri;
    private readonly NodeCredentials _credentials;
    private readonly NodePolicy _policy;
    private readonly NodeFileToolExecutor _executor;
    private readonly NodeWebSocketConnector _connector;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);

    private volatile bool _connected;
    private volatile string _state = "disconnected";
    private DateTimeOffset? _connectedSince;
    private string? _lastError;

    public SignalRNodeClient(
        NodeCredentials credentials,
        NodePolicy policy,
        NodeFileToolExecutor executor,
        NodeWebSocketConnector? connector = null,
        Action<string>? log = null)
    {
        _credentials = credentials;
        _policy = policy;
        _executor = executor;
        _hubUri = BuildHubWebSocketUri(credentials.ServerUrl, credentials.HubPath);
        _connector = connector ?? DefaultConnectAsync;
        _log = log;
    }

    public bool IsConnected => _connected;
    public string State => _state;
    public DateTimeOffset? ConnectedSince => _connectedSince;
    public string? LastError => _lastError;

    public NodeDaemonStatus GetStatus(int pendingApprovals) => new(
        _connected,
        _credentials.ServerUrl,
        _credentials.DeviceId,
        _credentials.DeviceName,
        _state,
        _policy.ToPosture(),
        pendingApprovals,
        _connectedSince,
        _lastError);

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
        var handshakeBuffer = new ArrayBufferWriter<byte>();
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
        var hello = new NodeHello(
            NodeLimits.ProtocolVersion,
            ClientVersion,
            RuntimeInformation.OSDescription,
            RuntimeInformation.OSArchitecture.ToString(),
            Environment.MachineName,
            _policy.ToPosture(),
            NodeToolNames.Phase1All);
        await SendRawAsync(ws, SignalRFraming.EncodeHello(hello), ct).ConfigureAwait(false);

        _connected = true;
        _state = "connected";
        _connectedSince = DateTimeOffset.UtcNow;
        onConnected?.TrySetResult();
        _log?.Invoke($"Connected to {_hubUri} as '{_credentials.DeviceName}' (files: {_policy.FilesPosture}, roots: {_policy.AllowedRoots.Count}).");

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
            await sessionCts.CancelAsync().ConfigureAwait(false);
            CancelAllInFlight();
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
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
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
                    _ = Task.Run(() => RunToolInvocationAsync(ws, toolReq, ct), CancellationToken.None);
                }
                else if (string.Equals(envelope.Target, NodeHubMethods.CancelTool, StringComparison.Ordinal)
                    && SignalRFraming.TryReadFirstArg(envelope, NodeProtocolJsonContext.Default.NodeCancelRequest, out var cancelReq)
                    && cancelReq is not null)
                {
                    if (_inFlight.TryGetValue(cancelReq.CallKey, out var cts))
                        try { await cts.CancelAsync().ConfigureAwait(false); } catch { }
                }
                return true;

            default:
                return true;
        }
    }

    private async Task RunToolInvocationAsync(WebSocket ws, NodeToolRequest req, CancellationToken sessionCt)
    {
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        if (!_inFlight.TryAdd(req.CallKey, callCts))
        {
            await TrySendResultAsync(ws, new NodeToolResponse(
                req.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: "Duplicate in-flight call key."), sessionCt).ConfigureAwait(false);
            return;
        }

        try
        {
            var response = await _executor.ExecuteAsync(
                req,
                async status =>
                {
                    if (ws.State == WebSocketState.Open)
                        await SendRawAsync(ws, SignalRFraming.EncodeToolStatus(status), sessionCt).ConfigureAwait(false);
                },
                callCts.Token).ConfigureAwait(false);

            await TrySendResultAsync(ws, response, sessionCt).ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(req.CallKey, out _);
        }
    }

    internal async Task TrySendResultAsync(WebSocket ws, NodeToolResponse response, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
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
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Failed to send tool result for {response.CallKey}: {ex.Message}");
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

    private void CancelAllInFlight()
    {
        foreach (var (_, cts) in _inFlight)
        {
            try { cts.Cancel(); } catch { }
        }
        _inFlight.Clear();
    }
}
