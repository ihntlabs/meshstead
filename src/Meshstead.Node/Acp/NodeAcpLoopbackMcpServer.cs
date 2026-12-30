using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Ephemeral loopback-only Streamable HTTP MCP (JSON-RPC 2.0) server bound to <c>127.0.0.1:0</c>
/// strictly for the lifetime of a single bridged ACP agent turn.
/// Enforces a per-turn 256-bit CSPRNG bearer token via <see cref="CryptographicOperations.FixedTimeEquals"/>,
/// a 128 KiB request body limit (rejecting chunked transfer encoding), and a 4-connection concurrency cap
/// (excess connections wait briefly for slot teardown before returning <c>429</c>).
/// Pure <see cref="TcpListener"/> + <see cref="System.Text.Json"/> (zero NuGet packages, NativeAOT-clean).
/// </summary>
public sealed class NodeAcpLoopbackMcpServer : IAsyncDisposable
{
    public const int MaxRequestBodyBytes = 128 * 1024;
    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxConcurrentConnections = 4;
    public const string McpPath = "/mcp";
    public static readonly TimeSpan DefaultToolCallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);
    // Absorbs brief post-response handler teardown so sequential-to-burst clients do not spuriously hit 429.
    private static readonly TimeSpan ConcurrencySlotGrace = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan GracefulDrainTimeout = TimeSpan.FromMilliseconds(50);
    private const int MaxGracefulDrainBytes = 16 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly TcpListener _listener;
    private readonly string _callKey;
    private readonly Dictionary<string, NodeAcpLoopbackToolSpec> _toolsByName;
    private readonly byte[] _expectedBearerBytes;
    private readonly Func<NodeAcpLoopbackToolCallRequest, CancellationToken, Task<NodeAcpLoopbackToolCallResult>> _invokeTool;
    private readonly CancellationToken _turnCt;
    private readonly TimeSpan _toolCallTimeout;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _connGate = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly Lock _stateLock = new();
    private readonly Task _acceptTask;
    private int _activeHandlers;
    private TaskCompletionSource _drainedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    private NodeAcpLoopbackMcpServer(
        TcpListener listener,
        string callKey,
        string bearerToken,
        Dictionary<string, NodeAcpLoopbackToolSpec> toolsByName,
        Func<NodeAcpLoopbackToolCallRequest, CancellationToken, Task<NodeAcpLoopbackToolCallResult>> invokeTool,
        CancellationToken turnCt,
        TimeSpan toolCallTimeout)
    {
        _listener = listener;
        _callKey = callKey;
        BearerToken = bearerToken;
        _expectedBearerBytes = Utf8NoBom.GetBytes(bearerToken);
        _toolsByName = toolsByName;
        _invokeTool = invokeTool;
        _turnCt = turnCt;
        _toolCallTimeout = toolCallTimeout;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _drainedTcs.TrySetResult();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_disposeCts.Token), CancellationToken.None);
    }

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}{McpPath}";
    public string BearerToken { get; }

    public static NodeAcpLoopbackMcpServer Start(
        string callKey,
        IReadOnlyList<NodeAcpLoopbackToolSpec> tools,
        Func<NodeAcpLoopbackToolCallRequest, CancellationToken, Task<NodeAcpLoopbackToolCallResult>> invokeTool,
        CancellationToken turnCt,
        TimeSpan? toolCallTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callKey);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(invokeTool);

        var toolsByName = new Dictionary<string, NodeAcpLoopbackToolSpec>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (tool is null || string.IsNullOrWhiteSpace(tool.Name))
                continue;
            toolsByName[tool.Name] = tool;
        }

        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var bearerToken = Convert.ToHexStringLower(tokenBytes);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(backlog: 8);

        return new NodeAcpLoopbackMcpServer(
            listener,
            callKey,
            bearerToken,
            toolsByName,
            invokeTool,
            turnCt,
            toolCallTimeout ?? DefaultToolCallTimeout);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            if (!_connGate.Wait(0))
            {
                var acquired = false;
                try
                {
                    acquired = await _connGate.WaitAsync(ConcurrencySlotGrace, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    client.Dispose();
                    break;
                }

                if (!acquired)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (client)
                            {
                                await using var stream = client.GetStream();
                                await WriteHttpResponseAsync(stream, 429, "Too Many Requests", null, [], CancellationToken.None).ConfigureAwait(false);
                                await GracefulCloseAfterResponseAsync(client, stream).ConfigureAwait(false);
                            }
                        }
                        catch { }
                    }, CancellationToken.None);
                    continue;
                }
            }

            lock (_stateLock)
            {
                if (++_activeHandlers == 1)
                    _drainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    using (client)
                    {
                        client.NoDelay = true;
                        await HandleConnectionAsync(client, ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Never allow a single client error to tear down the accept loop.
                }
                finally
                {
                    _connGate.Release();
                    lock (_stateLock)
                    {
                        if (--_activeHandlers == 0)
                            _drainedTcs.TrySetResult();
                    }
                }
            }, CancellationToken.None);
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        await using var stream = client.GetStream();
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(ReadTimeout);

        var (status, request) = await ReadHttpRequestHeadersAsync(stream, headerCts.Token).ConfigureAwait(false);
        if (status != 0 || request is null)
        {
            if (status == 413)
            {
                await WriteHttpResponseAsync(stream, 413, "Payload Too Large", null, [], CancellationToken.None).ConfigureAwait(false);
                await GracefulCloseAfterResponseAsync(client, stream).ConfigureAwait(false);
            }
            else if (status == 400)
            {
                await WriteHttpResponseAsync(stream, 400, "Bad Request", null, [], CancellationToken.None).ConfigureAwait(false);
                await GracefulCloseAfterResponseAsync(client, stream).ConfigureAwait(false);
            }
            return;
        }

        if (!string.Equals(request.Path, McpPath, StringComparison.Ordinal))
        {
            await WriteHttpResponseAsync(stream, 404, "Not Found", null, [], CancellationToken.None).ConfigureAwait(false);
            await GracefulCloseAfterResponseAsync(client, stream).ConfigureAwait(false);
            return;
        }

        if (!string.Equals(request.Method, "POST", StringComparison.Ordinal))
        {
            await WriteHttpResponseAsync(
                stream,
                405,
                "Method Not Allowed",
                null,
                [],
                CancellationToken.None,
                extraHeader: "Allow: POST\r\n").ConfigureAwait(false);
            await GracefulCloseAfterResponseAsync(client, stream).ConfigureAwait(false);
            return;
        }

        if (!IsAuthorized(request.Headers))
        {
            await WriteHttpResponseAsync(
                stream,
                401,
                "Unauthorized",
                null,
                [],
                CancellationToken.None,
                extraHeader: "WWW-Authenticate: Bearer\r\n").ConfigureAwait(false);
            await GracefulCloseAfterResponseAsync(client, stream).ConfigureAwait(false);
            return;
        }

        if (request.Headers.ContainsKey("transfer-encoding"))
        {
            await WriteHttpResponseAsync(stream, 413, "Payload Too Large", null, [], CancellationToken.None).ConfigureAwait(false);
            await GracefulCloseAfterResponseAsync(client, stream).ConfigureAwait(false);
            return;
        }

        if (!request.Headers.TryGetValue("content-length", out var lenHeader)
            || !long.TryParse(lenHeader, NumberStyles.None, CultureInfo.InvariantCulture, out var contentLength)
            || contentLength < 0)
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request", null, [], CancellationToken.None).ConfigureAwait(false);
            await GracefulCloseAfterResponseAsync(client, stream).ConfigureAwait(false);
            return;
        }

        if (contentLength > MaxRequestBodyBytes)
        {
            await WriteHttpResponseAsync(stream, 413, "Payload Too Large", null, [], CancellationToken.None).ConfigureAwait(false);
            await GracefulCloseAfterResponseAsync(client, stream).ConfigureAwait(false);
            return;
        }

        byte[] body;
        try
        {
            using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bodyCts.CancelAfter(ReadTimeout);
            body = await ReadExactBodyAsync(stream, request.InitialBodyBytes, (int)contentLength, bodyCts.Token).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        await HandleJsonRpcAsync(stream, body, ct).ConfigureAwait(false);
    }

    private bool IsAuthorized(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("authorization", out var authHeader) || string.IsNullOrEmpty(authHeader))
            return false;

        const string scheme = "Bearer ";
        if (!authHeader.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return false;

        var suppliedToken = authHeader[scheme.Length..];
        if (suppliedToken.Length != _expectedBearerBytes.Length)
        {
            // Still perform constant-time check against expected length to avoid timing leak on short tokens.
            _ = CryptographicOperations.FixedTimeEquals(_expectedBearerBytes, _expectedBearerBytes);
            return false;
        }

        var suppliedBytes = Utf8NoBom.GetBytes(suppliedToken);
        return CryptographicOperations.FixedTimeEquals(_expectedBearerBytes, suppliedBytes);
    }

    private async Task HandleJsonRpcAsync(NetworkStream stream, byte[] body, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            var parseErr = BuildJsonRpcError(null, -32700, "Parse error");
            await WriteHttpResponseAsync(stream, 200, "OK", "application/json", parseErr, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                var invalidReq = BuildJsonRpcError(null, -32600, "Invalid Request");
                await WriteHttpResponseAsync(stream, 200, "OK", "application/json", invalidReq, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (!root.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String)
            {
                var rawId = root.TryGetProperty("id", out var idFallback) ? idFallback.GetRawText() : null;
                var invalidReq = BuildJsonRpcError(rawId, -32600, "Invalid Request");
                await WriteHttpResponseAsync(stream, 200, "OK", "application/json", invalidReq, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var method = methodEl.GetString()!;
            var hasId = root.TryGetProperty("id", out var idEl);
            if (!hasId)
            {
                // JSON-RPC notification (e.g. notifications/initialized).
                // GracefulCloseAfterResponseAsync is skipped here because ReadExactBodyAsync already drained Content-Length bytes.
                await WriteHttpResponseAsync(stream, 202, "Accepted", null, [], CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var rawIdJson = idEl.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null
                ? idEl.GetRawText()
                : "null";

            byte[] responsePayload;
            switch (method)
            {
                case "initialize":
                    responsePayload = BuildJsonRpcResult(rawIdJson, w =>
                    {
                        w.WriteString("protocolVersion", "2025-03-26");
                        w.WritePropertyName("capabilities");
                        w.WriteStartObject();
                        w.WritePropertyName("tools");
                        w.WriteStartObject();
                        w.WriteBoolean("listChanged", false);
                        w.WriteEndObject();
                        w.WriteEndObject();
                        w.WritePropertyName("serverInfo");
                        w.WriteStartObject();
                        w.WriteString("name", "meshstead");
                        w.WriteString("version", "1.0.0");
                        w.WriteEndObject();
                    });
                    break;

                case "ping":
                    responsePayload = BuildJsonRpcResult(rawIdJson, static _ => { });
                    break;

                case "tools/list":
                    responsePayload = BuildJsonRpcResult(rawIdJson, WriteToolsListResult);
                    break;

                case "tools/call":
                    responsePayload = await HandleToolsCallAsync(rawIdJson, root, ct).ConfigureAwait(false);
                    break;

                default:
                    responsePayload = BuildJsonRpcError(rawIdJson, -32601, $"Method not found: '{method}'.");
                    break;
            }

            // GracefulCloseAfterResponseAsync is skipped here because ReadExactBodyAsync already drained Content-Length bytes.
            await WriteHttpResponseAsync(stream, 200, "OK", "application/json", responsePayload, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void WriteToolsListResult(Utf8JsonWriter w)
    {
        w.WritePropertyName("tools");
        w.WriteStartArray();
        foreach (var tool in _toolsByName.Values)
        {
            w.WriteStartObject();
            w.WriteString("name", tool.Name);
            w.WriteString("description", tool.Description ?? "");
            w.WritePropertyName("inputSchema");
            WriteInputSchemaObject(w, tool.InputSchemaJson);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WriteInputSchemaObject(Utf8JsonWriter w, string? schemaJson)
    {
        if (!string.IsNullOrWhiteSpace(schemaJson))
        {
            try
            {
                using var schemaDoc = JsonDocument.Parse(schemaJson);
                if (schemaDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    schemaDoc.RootElement.WriteTo(w);
                    return;
                }
            }
            catch (JsonException)
            {
                // Fall back to empty object schema.
            }
        }

        w.WriteStartObject();
        w.WriteString("type", "object");
        w.WritePropertyName("properties");
        w.WriteStartObject();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private async Task<byte[]> HandleToolsCallAsync(string rawIdJson, JsonElement root, CancellationToken ct)
    {
        if (!root.TryGetProperty("params", out var paramsEl) || paramsEl.ValueKind != JsonValueKind.Object)
            return BuildJsonRpcError(rawIdJson, -32602, "Invalid params: object expected.");

        if (!paramsEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
            return BuildJsonRpcError(rawIdJson, -32602, "Invalid params: tool 'name' is required.");

        var toolName = nameEl.GetString()!;
        if (!_toolsByName.ContainsKey(toolName))
            return BuildJsonRpcError(rawIdJson, -32602, $"Unknown or disallowed tool '{toolName}'.");

        var argumentsJson = "{}";
        if (paramsEl.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind != JsonValueKind.Null)
            argumentsJson = argsEl.GetRawText();

        var requestId = Guid.NewGuid().ToString("N");
        var callRequest = new NodeAcpLoopbackToolCallRequest(_callKey, requestId, toolName, argumentsJson);

        using var timeoutCts = new CancellationTokenSource(_toolCallTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _turnCt, timeoutCts.Token);

        string content;
        bool isError;
        try
        {
            var result = await _invokeTool(callRequest, linkedCts.Token).ConfigureAwait(false);
            content = NodeSecretScrubber.Scrub(result.Content ?? "", BearerToken);
            isError = result.IsError || !result.Ok;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested && !_turnCt.IsCancellationRequested)
        {
            content = "Tool call timed out.";
            isError = true;
        }
        catch (OperationCanceledException)
        {
            content = "Tool call cancelled.";
            isError = true;
        }
        catch (Exception ex)
        {
            content = NodeSecretScrubber.Scrub($"Tool call failed: {ex.Message}", BearerToken);
            isError = true;
        }

        return BuildJsonRpcResult(rawIdJson, w =>
        {
            w.WritePropertyName("content");
            w.WriteStartArray();
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", content);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteBoolean("isError", isError);
        });
    }

    private sealed record ParsedHttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Headers,
        byte[] InitialBodyBytes);

    private static async Task<(int ErrorStatus, ParsedHttpRequest? Request)> ReadHttpRequestHeadersAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes + 1];
        var total = 0;
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            if (total >= MaxHeaderBytes)
                return (413, null);

            int read;
            try
            {
                read = await stream.ReadAsync(buffer.AsMemory(total, MaxHeaderBytes - total), ct).ConfigureAwait(false);
            }
            catch
            {
                return (0, null);
            }

            if (read == 0)
                return (0, null);

            total += read;
            headerEnd = IndexOfHeaderTerminator(buffer.AsSpan(0, total));
        }

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
            return (400, null);

        var requestLineParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLineParts.Length < 2)
            return (400, null);

        var method = requestLineParts[0];
        var path = requestLineParts[1];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0)
                return (400, null);

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            headers[name] = value;
        }

        var bodyStart = headerEnd + 4;
        var leftoverLen = total - bodyStart;
        var leftover = leftoverLen > 0 ? buffer.AsSpan(bodyStart, leftoverLen).ToArray() : [];
        return (0, new ParsedHttpRequest(method, path, headers, leftover));
    }

    private static int IndexOfHeaderTerminator(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task<byte[]> ReadExactBodyAsync(
        NetworkStream stream,
        byte[] initial,
        int contentLength,
        CancellationToken ct)
    {
        if (contentLength == 0)
            return [];

        if (initial.Length >= contentLength)
            return initial.AsSpan(0, contentLength).ToArray();

        var body = new byte[contentLength];
        if (initial.Length > 0)
            Buffer.BlockCopy(initial, 0, body, 0, initial.Length);

        var offset = initial.Length;
        while (offset < contentLength)
        {
            var read = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Client closed connection before full HTTP body was sent.");
            offset += read;
        }

        return body;
    }

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        string? contentType,
        byte[] body,
        CancellationToken ct,
        string? extraHeader = null)
    {
        var sb = new StringBuilder(160);
        sb.Append("HTTP/1.1 ").Append(statusCode.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(reasonPhrase).Append("\r\n");
        if (!string.IsNullOrEmpty(contentType))
            sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        if (!string.IsNullOrEmpty(extraHeader))
            sb.Append(extraHeader);
        sb.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static byte[] BuildJsonRpcResult(string rawIdJson, Action<Utf8JsonWriter> writeResult)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            w.WriteRawValue(rawIdJson, skipInputValidation: true);
            w.WritePropertyName("result");
            w.WriteStartObject();
            writeResult(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildJsonRpcError(string? rawIdJson, int code, string message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            if (rawIdJson is null)
                w.WriteNullValue();
            else
                w.WriteRawValue(rawIdJson, skipInputValidation: true);
            w.WritePropertyName("error");
            w.WriteStartObject();
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static async Task GracefulCloseAfterResponseAsync(TcpClient client, NetworkStream stream)
    {
        try { client.Client.Shutdown(SocketShutdown.Send); }
        catch { }

        using var drainCts = new CancellationTokenSource(GracefulDrainTimeout);
        var buffer = new byte[4096];
        var drained = 0;
        while (drained < MaxGracefulDrainBytes)
        {
            try
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(0, Math.Min(buffer.Length, MaxGracefulDrainBytes - drained)),
                    drainCts.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                drained += read;
            }
            catch
            {
                break;
            }
        }
    }

    internal Task WaitForDrainedAsync(CancellationToken ct = default)
    {
        Task task;
        lock (_stateLock)
            task = _drainedTcs.Task;
        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { await _disposeCts.CancelAsync().ConfigureAwait(false); } catch { }
        try { _listener.Stop(); } catch { }

        try { await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        Task drainedTask;
        lock (_stateLock)
            drainedTask = _drainedTcs.Task;
        try { await drainedTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }

        _disposeCts.Dispose();
    }
}
