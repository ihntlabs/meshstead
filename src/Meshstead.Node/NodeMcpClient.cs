using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>Outcome of a single MCP <c>tools/call</c> invocation against a local or bridge MCP server.</summary>
public sealed record NodeMcpCallResult(
    bool Ok,
    string Text,
    byte[]? ImageBytes = null,
    string? ImageMediaType = null,
    NodeToolErrorCode ErrorCode = NodeToolErrorCode.None,
    string? ErrorMessage = null);

/// <summary>
/// Transport abstraction for <see cref="NodeMcpClient"/> supporting both stdio child processes
/// (<see cref="ProcessNodeMcpTransport"/>) and Streamable HTTP/SSE (<see cref="HttpNodeMcpTransport"/>).
/// </summary>
public interface INodeMcpTransport : IAsyncDisposable
{
    bool IsConnected { get; }
    Task EnsureConnectedAsync(CancellationToken ct);
    Task<McpJsonRpcResponse> SendRequestAsync(string requestJson, int expectedId, CancellationToken ct);
    Task SendNotificationAsync(string notificationJson, CancellationToken ct);
    string GetRecentStderrSummary() => "";
    void Reset();
}

/// <summary>Shared NativeAOT JSON-RPC 2.0 MCP framing and image-validation helpers.</summary>
public static class McpJsonRpcHelpers
{
    public const string McpProtocolVersion = "2024-11-05";

    public static string SerializeInitializeRequest(int id, string clientVersion)
    {
        var req = new McpInitializeRequest(
            "2.0",
            id,
            "initialize",
            new McpInitializeParams(
                McpProtocolVersion,
                new McpClientCapabilities(),
                new McpClientInfo("meshstead-node", clientVersion)));
        return JsonSerializer.Serialize(req, NodeProtocolJsonContext.Default.McpInitializeRequest);
    }

    public static string SerializeInitializedNotification()
    {
        var notif = new McpNotification("2.0", "notifications/initialized");
        return JsonSerializer.Serialize(notif, NodeProtocolJsonContext.Default.McpNotification);
    }

    public static string SerializeToolsListRequest(int id, string? cursor)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            var simple = new McpSimpleRequest("2.0", id, "tools/list");
            return JsonSerializer.Serialize(simple, NodeProtocolJsonContext.Default.McpSimpleRequest);
        }

        var req = new McpToolsListRequest("2.0", id, "tools/list", new McpToolsListParams(cursor));
        return JsonSerializer.Serialize(req, NodeProtocolJsonContext.Default.McpToolsListRequest);
    }

    public static async Task<McpJsonRpcResponse> ReadLineResponseAsync(
        Func<CancellationToken, Task<string?>> readLineAsync,
        int expectedId,
        string serverLabel,
        CancellationToken ct)
    {
        for (var i = 0; i < 256; i++)
        {
            var line = await readLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                throw new EndOfStreamException($"{serverLabel} MCP stdout closed unexpectedly (broken pipe).");

            if (string.IsNullOrWhiteSpace(line))
                continue;

            McpJsonRpcResponse? msg;
            try
            {
                msg = JsonSerializer.Deserialize(line, NodeProtocolJsonContext.Default.McpJsonRpcResponse);
            }
            catch (JsonException)
            {
                // Ignore non-JSON log noise emitted on stdout.
                continue;
            }

            if (msg is null || msg.Id is null || msg.Id != expectedId)
                continue;

            return msg;
        }

        throw new InvalidOperationException($"{serverLabel} emitted too many frames without responding to JSON-RPC request {expectedId}.");
    }

    public static NodeMcpCallResult ParseToolCallResult(
        McpToolCallResult result,
        bool requirePng = false,
        string serverLabel = "MCP server")
    {
        var textParts = new List<string>();
        byte[]? imageBytes = null;
        string? imageMediaType = null;

        if (result.Content is { Count: > 0 })
        {
            foreach (var item in result.Content)
            {
                if (item is null) continue;
                var type = item.Type?.Trim().ToLowerInvariant();
                if (type == "text" && item.Text is not null)
                {
                    textParts.Add(item.Text);
                }
                else if (type == "image" && !string.IsNullOrWhiteSpace(item.Data) && imageBytes is null)
                {
                    var b64 = item.Data.Trim();
                    var maxB64Len = ((NodeLimits.MaxScreenshotBytes + 2) / 3) * 4 + 64;
                    if (b64.Length > maxB64Len)
                    {
                        return new NodeMcpCallResult(
                            Ok: false,
                            Text: "",
                            ErrorCode: NodeToolErrorCode.TooLarge,
                            ErrorMessage: string.Create(
                                CultureInfo.InvariantCulture,
                                $"{serverLabel} image exceeds the {NodeLimits.MaxScreenshotBytes} byte limit."));
                    }

                    byte[] decoded;
                    try
                    {
                        decoded = Convert.FromBase64String(b64);
                    }
                    catch (FormatException)
                    {
                        return new NodeMcpCallResult(
                            Ok: false,
                            Text: "",
                            ErrorCode: NodeToolErrorCode.BinaryFile,
                            ErrorMessage: $"{serverLabel} returned invalid Base64 image data.");
                    }

                    if (decoded.Length > NodeLimits.MaxScreenshotBytes)
                    {
                        return new NodeMcpCallResult(
                            Ok: false,
                            Text: "",
                            ErrorCode: NodeToolErrorCode.TooLarge,
                            ErrorMessage: string.Create(
                                CultureInfo.InvariantCulture,
                                $"{serverLabel} image ({decoded.Length} bytes) exceeds the {NodeLimits.MaxScreenshotBytes} byte limit."));
                    }

                    if (requirePng)
                    {
                        if (!ImageMagicBytes.IsPng(decoded))
                        {
                            return new NodeMcpCallResult(
                                Ok: false,
                                Text: "",
                                ErrorCode: NodeToolErrorCode.BinaryFile,
                                ErrorMessage: $"{serverLabel} image payload did not contain a valid PNG signature.");
                        }
                        imageBytes = decoded;
                        imageMediaType = "image/png";
                    }
                    else
                    {
                        if (!ImageMagicBytes.TryDetectMimeType(decoded, out var detectedMime) || detectedMime is null)
                        {
                            return new NodeMcpCallResult(
                                Ok: false,
                                Text: "",
                                ErrorCode: NodeToolErrorCode.BinaryFile,
                                ErrorMessage: $"{serverLabel} image payload did not contain a valid PNG, JPEG, or WebP signature.");
                        }

                        if (!ImageMagicBytes.IsValidImage(decoded, item.MimeType))
                        {
                            return new NodeMcpCallResult(
                                Ok: false,
                                Text: "",
                                ErrorCode: NodeToolErrorCode.BinaryFile,
                                ErrorMessage: $"{serverLabel} image payload magic bytes did not match declared MIME type '{item.MimeType}'.");
                        }

                        imageBytes = decoded;
                        imageMediaType = detectedMime;
                    }
                }
            }
        }

        var combinedText = string.Join("\n", textParts);
        if (result.IsError == true)
        {
            return new NodeMcpCallResult(
                Ok: false,
                Text: "",
                ErrorCode: NodeToolErrorCode.ProcessFailed,
                ErrorMessage: string.IsNullOrWhiteSpace(combinedText) ? $"{serverLabel} reported tool failure." : combinedText);
        }

        return new NodeMcpCallResult(
            Ok: true,
            Text: combinedText,
            ImageBytes: imageBytes,
            ImageMediaType: imageMediaType);
    }
}

/// <summary>
/// Stdio child-process <see cref="INodeMcpTransport"/> using <see cref="NodeEnvironmentFilter"/>,
/// per-server env overrides (hard-blocking <c>MESHSTEAD_NODE_*</c>), stderr ring buffer with secret scrubbing,
/// and entire-process-tree termination on reset/timeout/dispose.
/// </summary>
public sealed class ProcessNodeMcpTransport : INodeMcpTransport
{
    private readonly string _command;
    private readonly IReadOnlyList<string> _args;
    private readonly IReadOnlyDictionary<string, string> _env;
    private readonly string? _workingDirectory;
    private readonly IReadOnlySet<string>? _extraAllowedEnv;
    private readonly Action<string>? _log;
    private readonly string?[] _knownSecrets;
    private readonly Lock _procLock = new();
    private readonly Queue<string> _recentStderr = new();
    private Process? _process;

    public ProcessNodeMcpTransport(
        string command,
        IReadOnlyList<string>? args = null,
        IReadOnlyDictionary<string, string>? env = null,
        string? workingDirectory = null,
        IReadOnlySet<string>? extraAllowedEnv = null,
        Action<string>? log = null,
        params string?[] knownSecrets)
    {
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("MCP command is required.", nameof(command));

        _command = command.Trim();
        _args = args ?? [];
        _env = env ?? new Dictionary<string, string>();
        _workingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory.Trim();
        _extraAllowedEnv = extraAllowedEnv;
        _log = log;
        _knownSecrets = knownSecrets;
    }

    public bool IsConnected
    {
        get
        {
            lock (_procLock)
                return _process is { HasExited: false };
        }
    }

    public Task EnsureConnectedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_procLock)
        {
            if (_process is { HasExited: false })
                return Task.CompletedTask;

            CleanupProcessLocked();

            var psi = new ProcessStartInfo
            {
                FileName = _command,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            if (_workingDirectory is not null)
                psi.WorkingDirectory = _workingDirectory;

            foreach (var arg in _args)
                psi.ArgumentList.Add(arg);

            // Rebuild environment from strict allowlist + explicit per-server env overrides.
            var filtered = NodeEnvironmentFilter.BuildFromCurrentProcess(_extraAllowedEnv);
            psi.Environment.Clear();
            foreach (var (k, v) in filtered)
                psi.Environment[k] = v;

            foreach (var (k, v) in _env)
            {
                if (!string.IsNullOrWhiteSpace(k) && !NodeEnvironmentFilter.IsHardBlocked(k))
                    psi.Environment[k] = v;
            }

            NodeEnvironmentFilter.StripHardBlocked(psi.Environment);

            var proc = new Process { StartInfo = psi };
            try
            {
                if (!proc.Start())
                {
                    proc.Dispose();
                    throw new IOException($"Failed to start MCP server '{_command}'.");
                }
            }
            catch (Exception ex) when (ex is not IOException)
            {
                proc.Dispose();
                throw new IOException($"Could not start MCP server '{_command}': {ex.Message}", ex);
            }

            _process = proc;
            _recentStderr.Clear();

            var stderrReader = proc.StandardError;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await stderrReader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var scrubbed = NodeSecretScrubber.Scrub(line, _knownSecrets);
                        lock (_procLock)
                        {
                            if (_recentStderr.Count >= 10)
                                _recentStderr.Dequeue();
                            _recentStderr.Enqueue(scrubbed);
                        }
                    }
                }
                catch
                {
                    // Process exited or stream closed.
                }
            }, CancellationToken.None);

            _log?.Invoke($"Started local MCP server process: {_command} (pid {proc.Id})");
            return Task.CompletedTask;
        }
    }

    public async Task<McpJsonRpcResponse> SendRequestAsync(string requestJson, int expectedId, CancellationToken ct)
    {
        await WriteLineAsync(requestJson, ct).ConfigureAwait(false);
        return await McpJsonRpcHelpers.ReadLineResponseAsync(ReadLineAsync, expectedId, _command, ct).ConfigureAwait(false);
    }

    public Task SendNotificationAsync(string notificationJson, CancellationToken ct) =>
        WriteLineAsync(notificationJson, ct);

    public string GetRecentStderrSummary()
    {
        lock (_procLock)
            return _recentStderr.Count == 0 ? "" : string.Join(" | ", _recentStderr);
    }

    public void Reset()
    {
        lock (_procLock)
            CleanupProcessLocked();
    }

    public ValueTask DisposeAsync()
    {
        Reset();
        return ValueTask.CompletedTask;
    }

    private async Task WriteLineAsync(string jsonLine, CancellationToken ct)
    {
        StreamWriter? stdin;
        lock (_procLock)
            stdin = _process is { HasExited: false } ? _process.StandardInput : null;

        if (stdin is null)
            throw new IOException($"MCP server '{_command}' is not running.");

        await stdin.WriteLineAsync(jsonLine.AsMemory(), ct).ConfigureAwait(false);
        await stdin.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        StreamReader? stdout;
        lock (_procLock)
            stdout = _process?.StandardOutput;

        if (stdout is null)
            return null;

        return await stdout.ReadLineAsync(ct).ConfigureAwait(false);
    }

    private void CleanupProcessLocked()
    {
        var proc = _process;
        _process = null;
        if (proc is null) return;

        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }

        try { proc.Dispose(); } catch { }
    }
}

/// <summary>
/// Streamable HTTP <see cref="INodeMcpTransport"/> (<c>POST</c> with <c>Accept: application/json, text/event-stream</c>,
/// <c>Mcp-Session-Id</c>, <c>MCP-Protocol-Version</c>, SSE <c>data:</c> frame parsing, and loopback/LAN URL guard).
/// </summary>
public sealed class HttpNodeMcpTransport : INodeMcpTransport
{
    public const string StreamableHttpProtocolVersion = "2025-03-26";

    private readonly Uri _endpoint;
    private readonly string? _authHeaderName;
    private readonly string? _authToken;
    private readonly HttpMessageInvoker _http;
    private readonly bool _ownsHttp;
    private string? _sessionId;
    private bool _connected;

    public HttpNodeMcpTransport(
        string url,
        bool allowLan = false,
        string? authHeaderName = null,
        string? authToken = null,
        HttpMessageInvoker? httpClient = null)
    {
        if (!NodePolicy.TryValidateLocalMcpHttpUrl(url, allowLan, out var validated, out var error) || validated is null)
            throw new InvalidOperationException(error);

        _endpoint = validated;
        _authHeaderName = string.IsNullOrWhiteSpace(authHeaderName) ? null : authHeaderName.Trim();
        _authToken = string.IsNullOrEmpty(authToken) ? null : authToken;

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient();
            _ownsHttp = true;
        }
    }

    public bool IsConnected => _connected;

    public Task EnsureConnectedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _connected = true;
        return Task.CompletedTask;
    }

    public async Task<McpJsonRpcResponse> SendRequestAsync(string requestJson, int expectedId, CancellationToken ct)
    {
        using var req = CreatePostRequest(requestJson);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);

        if (resp.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
        {
            var sid = sessionValues.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(sid))
                _sessionId = sid.Trim();
        }

        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new IOException($"MCP HTTP endpoint returned {(int)resp.StatusCode} ({resp.ReasonPhrase}): {errBody}");
        }

        var mediaType = resp.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var parsed = await ReadSseResponseAsync(reader, expectedId, ct).ConfigureAwait(false);
            if (parsed is null)
                throw new EndOfStreamException($"MCP SSE stream ended without a JSON-RPC response for request {expectedId}.");
            return parsed;
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var msg = JsonSerializer.Deserialize(json, NodeProtocolJsonContext.Default.McpJsonRpcResponse);
        if (msg is null)
            throw new JsonException("MCP HTTP endpoint returned an empty JSON-RPC response.");
        return msg;
    }

    public async Task SendNotificationAsync(string notificationJson, CancellationToken ct)
    {
        using var req = CreatePostRequest(notificationJson);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);

        if (resp.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
        {
            var sid = sessionValues.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(sid))
                _sessionId = sid.Trim();
        }

        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new IOException($"MCP HTTP notification failed with {(int)resp.StatusCode}: {errBody}");
        }
    }

    public void Reset()
    {
        _connected = false;
        _sessionId = null;
    }

    public ValueTask DisposeAsync()
    {
        Reset();
        if (_ownsHttp)
            _http.Dispose();
        return ValueTask.CompletedTask;
    }

    private HttpRequestMessage CreatePostRequest(string jsonBody)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", StreamableHttpProtocolVersion);

        if (!string.IsNullOrEmpty(_sessionId))
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);

        if (!string.IsNullOrEmpty(_authToken))
        {
            var headerName = _authHeaderName ?? "Authorization";
            var headerValue = string.Equals(headerName, "Authorization", StringComparison.OrdinalIgnoreCase)
                && !_authToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? $"Bearer {_authToken}"
                : _authToken;
            req.Headers.TryAddWithoutValidation(headerName, headerValue);
        }

        return req;
    }

    private static async Task<McpJsonRpcResponse?> ReadSseResponseAsync(
        StreamReader reader,
        int expectedId,
        CancellationToken ct)
    {
        var dataBuffer = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                if (dataBuffer.Length > 0)
                {
                    var candidate = TryParseSseData(dataBuffer.ToString(), expectedId);
                    if (candidate is not null)
                        return candidate;
                }
                return null;
            }

            if (line.Length == 0)
            {
                if (dataBuffer.Length > 0)
                {
                    var candidate = TryParseSseData(dataBuffer.ToString(), expectedId);
                    dataBuffer.Clear();
                    if (candidate is not null)
                        return candidate;
                }
                continue;
            }

            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var payload = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
                if (dataBuffer.Length > 0)
                    dataBuffer.Append('\n');
                dataBuffer.Append(payload);
            }
        }
    }

    private static McpJsonRpcResponse? TryParseSseData(string rawData, int expectedId)
    {
        var trimmed = rawData.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "[DONE]")
            return null;

        try
        {
            var msg = JsonSerializer.Deserialize(trimmed, NodeProtocolJsonContext.Default.McpJsonRpcResponse);
            if (msg is not null && msg.Id == expectedId)
                return msg;
        }
        catch (JsonException)
        {
            // Ignore non-JSON or unrelated SSE events.
        }
        return null;
    }
}

/// <summary>
/// Reusable NativeAOT MCP JSON-RPC 2.0 client supporting stdio and Streamable HTTP transports,
/// lazy <c>initialize</c> + <c>notifications/initialized</c> + paginated <c>tools/list</c>,
/// serialized per-server locking, strict timeouts, PNG/JPEG/WebP image validation, and secret scrubbing.
/// </summary>
public sealed class NodeMcpClient : IAsyncDisposable
{
    private readonly string _slug;
    private readonly INodeMcpTransport _transport;
    private readonly TimeSpan _callTimeout;
    private readonly TimeProvider _clock;
    private readonly string?[] _knownSecrets;
    private readonly SemaphoreSlim _callLock = new(1, 1);

    private bool _initialized;
    private int _nextId;
    private List<NodeAdvertisedMcpTool> _tools = [];

    public NodeMcpClient(
        string slug,
        INodeMcpTransport transport,
        TimeSpan? callTimeout = null,
        TimeProvider? clock = null,
        params string?[] knownSecrets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        ArgumentNullException.ThrowIfNull(transport);
        _slug = slug.Trim();
        _transport = transport;
        _callTimeout = callTimeout ?? TimeSpan.FromSeconds(NodeLimits.McpCallTimeoutSeconds);
        _clock = clock ?? TimeProvider.System;
        _knownSecrets = knownSecrets;
    }

    public string Slug => _slug;

    /// <summary>Ensures the MCP session is initialized and returns the discovered tool descriptors (up to protocol caps).</summary>
    public async Task<IReadOnlyList<NodeAdvertisedMcpTool>> InitializeAndListToolsAsync(CancellationToken ct)
    {
        await _callLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeoutCts = new CancellationTokenSource(_callTimeout, _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            try
            {
                await EnsureInitializedLockedAsync(linked.Token).ConfigureAwait(false);
                return _tools.ToList();
            }
            catch
            {
                ResetLocked();
                throw;
            }
        }
        finally
        {
            _callLock.Release();
        }
    }

    /// <summary>Executes an MCP <c>tools/call</c> request against this server with strict timeout, image validation, and secret scrubbing.</summary>
    public async Task<NodeMcpCallResult> CallToolAsync(string remoteToolName, JsonElement arguments, CancellationToken ct)
    {
        await _callLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeoutCts = new CancellationTokenSource(_callTimeout, _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            try
            {
                await EnsureInitializedLockedAsync(linked.Token).ConfigureAwait(false);

                var reqId = ++_nextId;
                var req = new McpToolCallRequest(
                    "2.0",
                    reqId,
                    "tools/call",
                    new McpToolCallParams(remoteToolName, arguments));
                var reqJson = JsonSerializer.Serialize(req, NodeProtocolJsonContext.Default.McpToolCallRequest);
                var resp = await _transport.SendRequestAsync(reqJson, reqId, linked.Token).ConfigureAwait(false);

                if (resp.Error is { } err)
                {
                    return new NodeMcpCallResult(
                        Ok: false,
                        Text: "",
                        ErrorCode: NodeToolErrorCode.ProcessFailed,
                        ErrorMessage: Scrub($"{_slug} MCP error ({err.Code}): {err.Message}"));
                }

                if (resp.Result is not { } resultElem)
                    return new NodeMcpCallResult(Ok: true, Text: "");

                var parsed = JsonSerializer.Deserialize(resultElem, NodeProtocolJsonContext.Default.McpToolCallResult);
                if (parsed is null)
                    return new NodeMcpCallResult(Ok: true, Text: Scrub(resultElem.GetRawText()));

                var callResult = McpJsonRpcHelpers.ParseToolCallResult(parsed, requirePng: false, serverLabel: _slug);
                return callResult with
                {
                    Text = Scrub(callResult.Text),
                    ErrorMessage = callResult.ErrorMessage is null ? null : Scrub(callResult.ErrorMessage),
                };
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                ResetLocked();
                return new NodeMcpCallResult(
                    Ok: false,
                    Text: "",
                    ErrorCode: NodeToolErrorCode.TimedOut,
                    ErrorMessage: string.Create(
                        CultureInfo.InvariantCulture,
                        $"{_slug} MCP call '{remoteToolName}' timed out after {(int)Math.Ceiling(_callTimeout.TotalSeconds)} seconds; transport was reset."));
            }
            catch (OperationCanceledException)
            {
                ResetLocked();
                throw;
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or JsonException or InvalidOperationException or HttpRequestException)
            {
                var stderr = _transport.GetRecentStderrSummary();
                ResetLocked();
                var suffix = string.IsNullOrWhiteSpace(stderr) ? "" : $" ({stderr})";
                return new NodeMcpCallResult(
                    Ok: false,
                    Text: "",
                    ErrorCode: NodeToolErrorCode.ProcessFailed,
                    ErrorMessage: Scrub($"{_slug} MCP communication failed: {ex.Message}{suffix}"));
            }
        }
        finally
        {
            _callLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _callLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ResetLocked();
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _callLock.Release();
            _callLock.Dispose();
        }
    }

    private async Task EnsureInitializedLockedAsync(CancellationToken ct)
    {
        if (_initialized && _transport.IsConnected)
            return;

        if (!_transport.IsConnected)
        {
            _initialized = false;
            _tools = [];
        }

        await _transport.EnsureConnectedAsync(ct).ConfigureAwait(false);

        // 1. initialize
        var initId = ++_nextId;
        var initJson = McpJsonRpcHelpers.SerializeInitializeRequest(initId, SignalRNodeClient.ClientVersion);
        var initResp = await _transport.SendRequestAsync(initJson, initId, ct).ConfigureAwait(false);
        if (initResp.Error is { } initErr)
            throw new InvalidOperationException($"MCP initialize failed ({initErr.Code}): {initErr.Message}");

        // 2. notifications/initialized
        var notifJson = McpJsonRpcHelpers.SerializeInitializedNotification();
        await _transport.SendNotificationAsync(notifJson, ct).ConfigureAwait(false);

        // 3. paginated tools/list
        var discovered = new List<NodeAdvertisedMcpTool>();
        string? cursor = null;
        for (var page = 0; page < NodeLimits.MaxMcpPaginationPages; page++)
        {
            var listId = ++_nextId;
            var listJson = McpJsonRpcHelpers.SerializeToolsListRequest(listId, cursor);
            var listResp = await _transport.SendRequestAsync(listJson, listId, ct).ConfigureAwait(false);
            if (listResp.Error is { } listErr)
                throw new InvalidOperationException($"MCP tools/list failed ({listErr.Code}): {listErr.Message}");

            if (listResp.Result is not { } resultElem)
                break;

            var parsed = JsonSerializer.Deserialize(resultElem, NodeProtocolJsonContext.Default.McpToolsListResult);
            if (parsed?.Tools is { Count: > 0 })
            {
                foreach (var tool in parsed.Tools)
                {
                    if (discovered.Count >= NodeLimits.MaxMcpToolsPerServer)
                        break;
                    if (string.IsNullOrWhiteSpace(tool.Name))
                        continue;

                    var desc = tool.Description;
                    if (desc is not null && desc.Length > NodeLimits.MaxMcpDescriptionLength)
                        desc = desc[..NodeLimits.MaxMcpDescriptionLength];

                    var schemaJson = tool.InputSchema is { ValueKind: JsonValueKind.Object } schema
                        ? schema.GetRawText()
                        : null;
                    if (schemaJson is not null && Encoding.UTF8.GetByteCount(schemaJson) > NodeLimits.MaxMcpToolSchemaBytes)
                        schemaJson = null;

                    discovered.Add(new NodeAdvertisedMcpTool(
                        RemoteName: tool.Name.Trim(),
                        Description: desc is null ? null : Scrub(desc),
                        InputSchemaJson: schemaJson,
                        ReadOnlyHint: tool.Annotations?.ReadOnlyHint,
                        DestructiveHint: tool.Annotations?.DestructiveHint));
                }
            }

            if (discovered.Count >= NodeLimits.MaxMcpToolsPerServer || string.IsNullOrWhiteSpace(parsed?.NextCursor))
                break;

            cursor = parsed.NextCursor;
        }

        _tools = discovered;
        _initialized = true;
    }

    private string Scrub(string text) =>
        _knownSecrets.Length == 0
            ? NodeSecretScrubber.Scrub(text)
            : NodeSecretScrubber.Scrub(text, _knownSecrets);

    private void ResetLocked()
    {
        _initialized = false;
        _tools = [];
        _transport.Reset();
    }
}
