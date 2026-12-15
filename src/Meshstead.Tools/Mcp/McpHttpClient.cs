using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meshstead.Connections;
using Meshstead.Mcp;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools.Mcp;

public sealed record McpSyncResult(IReadOnlyList<McpToolSpec> Tools);

public sealed record McpImageContent(string MimeType, string Base64Data);

public sealed record McpCallResult(
    bool IsError,
    string Content,
    IReadOnlyList<McpImageContent>? Images = null,
    string? StructuredContentJson = null,
    IReadOnlyList<string>? CardJsons = null);

public sealed record McpResourceResult(
    string Uri,
    string MimeType,
    string Html,
    string? CspJson = null,
    bool ClipboardWrite = false,
    bool PrefersBorder = true);

public sealed class McpClientException(string message, int? statusCode = null, string? wwwAuthenticate = null) : Exception(message)
{
    public int? StatusCode { get; } = statusCode;
    public string? WwwAuthenticate { get; } = wwwAuthenticate;
}

/// <summary>Client for Streamable HTTP MCP servers (JSON-RPC over HTTPS/HTTP through Meshstead's guarded transport).</summary>
public interface IMcpClient
{
    Task<McpSyncResult> DiscoverToolsAsync(
        string slug,
        string serverName,
        Uri endpoint,
        McpAuthKind authKind,
        string? authHeaderName,
        string? secret,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct);

    Task<McpCallResult> CallToolAsync(
        McpServer server,
        string? secret,
        IReadOnlyList<ApprovedDestination> destinations,
        string remoteToolName,
        string argumentsJson,
        CancellationToken ct,
        IMcpElicitationHandler? elicitationHandler = null);

    Task<McpResourceResult?> ReadResourceAsync(
        McpServer server,
        string? secret,
        IReadOnlyList<ApprovedDestination> destinations,
        string resourceUri,
        CancellationToken ct) => Task.FromResult<McpResourceResult?>(null);
}

public sealed class McpHttpClient(
    IConnectionTransport transport,
    IMcpHealthTracker? health = null,
    IOptions<McpStdioOptions>? options = null,
    TimeProvider? time = null) : IMcpClient
{
    private const string ProtocolVersion = "2025-06-18";
    private static readonly TimeSpan HttpPhaseTimeout = TimeSpan.FromSeconds(50);
    private const int MaxPages = 5;

    private readonly McpStdioOptions _options = options?.Value ?? new McpStdioOptions();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly IMcpHealthTracker _health = health ?? new McpHealthTracker(options?.Value ?? new McpStdioOptions(), time ?? TimeProvider.System);

    private sealed class McpTransientHttpException(string message, TimeSpan? retryAfter = null) : Exception(message)
    {
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }

    public async Task<McpSyncResult> DiscoverToolsAsync(
        string slug,
        string serverName,
        Uri endpoint,
        McpAuthKind authKind,
        string? authHeaderName,
        string? secret,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct)
    {
        try
        {
            return await RunWithTransientRetryAsync(async innerCt =>
            {
                using var http = CreateClient(destinations);
                var nextId = 1;
                var (sessionId, protocolVersion) = await InitializeAsync(
                    http, endpoint, authKind, authHeaderName, secret, nextId++, advertiseElicitation: false, innerCt);

                var specs = new List<McpToolSpec>();
                var usedNames = new HashSet<string>(StringComparer.Ordinal);
                string? cursor = null;

                for (var page = 0; page < MaxPages && specs.Count < McpRules.MaxToolsPerServer; page++)
                {
                    var reqId = nextId++;
                    var p = cursor is null ? "{}" : JsonSerializer.Serialize(new { cursor });
                    var rpc = await PostJsonRpcAsync(http, endpoint, authKind, authHeaderName, secret, sessionId, protocolVersion,
                        BuildRpcJson(reqId, "tools/list", p), expectResult: true, reqId, elicitationHandler: null, innerCt);

                    if (!rpc.Result.TryGetProperty("tools", out var toolsEl) || toolsEl.ValueKind != JsonValueKind.Array)
                        throw new McpClientException("The MCP server returned an invalid tools/list response.");

                    foreach (var item in toolsEl.EnumerateArray())
                    {
                        if (specs.Count >= McpRules.MaxToolsPerServer) break;
                        if (McpJsonRpc.TryParseToolSpec(slug, item, usedNames) is { } spec)
                            specs.Add(spec);
                    }

                    cursor = rpc.Result.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(next.GetString())
                        ? next.GetString()
                        : null;
                    if (cursor is null) break;
                }

                return new McpSyncResult(specs);
            }, ct);
        }
        catch (McpTransientHttpException ex)
        {
            throw new McpClientException(ex.Message);
        }
    }

    public async Task<McpCallResult> CallToolAsync(
        McpServer server,
        string? secret,
        IReadOnlyList<ApprovedDestination> destinations,
        string remoteToolName,
        string argumentsJson,
        CancellationToken ct,
        IMcpElicitationHandler? elicitationHandler = null)
    {
        if (!McpRules.TryNormalizeUrl(server.Url, out var endpoint, out var urlError))
            throw new McpClientException(urlError!);

        using var argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        if (argsDoc.RootElement.ValueKind != JsonValueKind.Object)
            throw new McpClientException("Tool arguments must be a JSON object.");

        var paramsJson = JsonSerializer.Serialize(new
        {
            name = remoteToolName,
            arguments = argsDoc.RootElement,
        });

        var org = new OrgId(server.OrgId);
        var breakerKey = $"http:{server.OrgId:N}:{server.Slug}";
        if (!_health.TryEnter(breakerKey, org, server.Slug, out var breakerError))
            throw new McpClientException(breakerError!);

        var enteredBreaker = true;
        try
        {
            using var http = CreateClient(destinations);
            var (sessionId, protocolVersion) = await RunWithTransientRetryAsync(
                innerCt => InitializeAsync(
                    http, endpoint, server.AuthKind, server.AuthHeaderName, secret, 1,
                    advertiseElicitation: elicitationHandler is not null, innerCt),
                ct);

            var rpc = await PostJsonRpcAsync(http, endpoint, server.AuthKind, server.AuthHeaderName, secret, sessionId, protocolVersion,
                BuildRpcJson(2, "tools/call", paramsJson), expectResult: true, expectedId: 2, elicitationHandler, ct);

            _health.RecordSuccess(breakerKey, org, server.Slug);
            enteredBreaker = false;

            var isError = rpc.Result.TryGetProperty("isError", out var errProp)
                && errProp.ValueKind == JsonValueKind.True;

            var payload = McpJsonRpc.ExtractCallPayload(rpc.Result);
            return new McpCallResult(
                isError,
                payload.Text,
                payload.Images.Count > 0 ? payload.Images : null,
                payload.StructuredContentJson,
                payload.CardJsons.Count > 0 ? payload.CardJsons : null);
        }
        catch (McpTransientHttpException ex)
        {
            _health.RecordFailure(breakerKey, org, server.Slug, McpTextSanitizer.Sanitize(ex.Message));
            enteredBreaker = false;
            throw new McpClientException(ex.Message);
        }
        catch (McpClientException)
        {
            // Alive server returned a JSON-RPC / protocol error: server itself is reachable.
            _health.RecordSuccess(breakerKey, org, server.Slug);
            enteredBreaker = false;
            throw;
        }
        finally
        {
            if (enteredBreaker)
                _health.ReleaseProbe(breakerKey);
        }
    }

    public async Task<McpResourceResult?> ReadResourceAsync(
        McpServer server,
        string? secret,
        IReadOnlyList<ApprovedDestination> destinations,
        string resourceUri,
        CancellationToken ct)
    {
        if (!McpRules.TryNormalizeUiResourceUri(resourceUri, out var normalizedUri))
            return null;

        if (!McpRules.TryNormalizeUrl(server.Url, out var endpoint, out var urlError))
            throw new McpClientException(urlError!);

        var paramsJson = JsonSerializer.Serialize(new { uri = normalizedUri });

        var org = new OrgId(server.OrgId);
        var breakerKey = $"http:{server.OrgId:N}:{server.Slug}";
        if (!_health.TryEnter(breakerKey, org, server.Slug, out var breakerError))
            throw new McpClientException(breakerError!);

        var enteredBreaker = true;
        try
        {
            using var http = CreateClient(destinations);
            var (sessionId, protocolVersion) = await RunWithTransientRetryAsync(
                innerCt => InitializeAsync(
                    http, endpoint, server.AuthKind, server.AuthHeaderName, secret, 1,
                    advertiseElicitation: false, innerCt),
                ct);

            var rpc = await PostJsonRpcAsync(http, endpoint, server.AuthKind, server.AuthHeaderName, secret, sessionId, protocolVersion,
                BuildRpcJson(2, "resources/read", paramsJson), expectResult: true, expectedId: 2, elicitationHandler: null, ct);

            _health.RecordSuccess(breakerKey, org, server.Slug);
            enteredBreaker = false;

            return McpJsonRpc.TryParseResourceResult(rpc.Result, normalizedUri);
        }
        catch (McpTransientHttpException ex)
        {
            _health.RecordFailure(breakerKey, org, server.Slug, McpTextSanitizer.Sanitize(ex.Message));
            enteredBreaker = false;
            throw new McpClientException(ex.Message);
        }
        catch (McpClientException)
        {
            _health.RecordSuccess(breakerKey, org, server.Slug);
            enteredBreaker = false;
            throw;
        }
        finally
        {
            if (enteredBreaker)
                _health.ReleaseProbe(breakerKey);
        }
    }

    private async Task<T> RunWithTransientRetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        var maxRetries = Math.Clamp(_options.HttpTransientRetries, 0, 3);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await action(ct);
            }
            catch (McpTransientHttpException ex) when (attempt < maxRetries && !ct.IsCancellationRequested)
            {
                var delay = ex.RetryAfter is { } ra && ra > TimeSpan.Zero
                    ? (ra <= TimeSpan.FromSeconds(5) ? ra : TimeSpan.FromSeconds(5))
                    : TimeSpan.FromMilliseconds(200 * (1 << attempt));
                await Task.Delay(delay, _time, ct);
            }
        }
    }

    private HttpClient CreateClient(IReadOnlyList<ApprovedDestination> destinations) =>
        new(transport.Create(destinations), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

    private async Task<(string? SessionId, string ProtocolVersion)> InitializeAsync(
        HttpClient http,
        Uri endpoint,
        McpAuthKind authKind,
        string? authHeaderName,
        string? secret,
        int id,
        bool advertiseElicitation,
        CancellationToken ct)
    {
        var extensions = new Dictionary<string, object>
        {
            ["io.modelcontextprotocol/ui"] = new { mimeTypes = new[] { McpAppPartData.DefaultMimeType } },
        };
        object capabilities = advertiseElicitation
            ? new { elicitation = new { }, extensions }
            : new { extensions };
        var initParams = JsonSerializer.Serialize(new
        {
            protocolVersion = ProtocolVersion,
            capabilities,
            clientInfo = new { name = "meshstead", version = "1.0" },
        });

        var init = await PostJsonRpcAsync(http, endpoint, authKind, authHeaderName, secret, null, ProtocolVersion,
            BuildRpcJson(id, "initialize", initParams), expectResult: true, expectedId: id, elicitationHandler: null, ct);

        var negotiatedProtocol = init.Result.ValueKind == JsonValueKind.Object
            && init.Result.TryGetProperty("protocolVersion", out var pvEl)
            && pvEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(pvEl.GetString())
            ? pvEl.GetString()!
            : ProtocolVersion;

        await PostJsonRpcAsync(http, endpoint, authKind, authHeaderName, secret, init.SessionId, negotiatedProtocol,
            BuildNotificationJson("notifications/initialized"), expectResult: false, expectedId: null, elicitationHandler: null, ct);

        return (init.SessionId, negotiatedProtocol);
    }

    private sealed record RpcResponse(JsonElement Result, string? SessionId);

    private async Task<RpcResponse> PostJsonRpcAsync(
        HttpClient http,
        Uri endpoint,
        McpAuthKind authKind,
        string? authHeaderName,
        string? secret,
        string? sessionId,
        string protocolVersion,
        string jsonBody,
        bool expectResult,
        int? expectedId,
        IMcpElicitationHandler? elicitationHandler,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocolVersion);
        if (!string.IsNullOrEmpty(sessionId))
            req.Headers.TryAddWithoutValidation("MCP-Session-Id", sessionId);

        if (authKind is McpAuthKind.Bearer or McpAuthKind.OAuth && !string.IsNullOrEmpty(secret))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        else if (authKind == McpAuthKind.Header && !string.IsNullOrEmpty(authHeaderName) && !string.IsNullOrEmpty(secret))
            req.Headers.TryAddWithoutValidation(authHeaderName, secret);

        HttpResponseMessage res;
        try
        {
            using var phaseCts = new CancellationTokenSource(HttpPhaseTimeout, _time);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, phaseCts.Token);
            res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpTransientHttpException("The MCP server timed out.");
        }
        catch (FetchRefusedException ex)
        {
            throw new McpClientException($"The MCP endpoint could not be reached securely: {ex.Message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new McpTransientHttpException("The MCP server could not be reached.");
        }

        using (res)
        {
            var nextSessionId = res.Headers.TryGetValues("MCP-Session-Id", out var vals)
                ? vals.FirstOrDefault() ?? sessionId
                : sessionId;

            if (!res.IsSuccessStatusCode)
            {
                var status = (int)res.StatusCode;
                if (res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                {
                    var retryAfter = res.Headers.RetryAfter?.Delta;
                    if (retryAfter is null && res.Headers.RetryAfter?.Date is { } date)
                        retryAfter = date - DateTimeOffset.UtcNow;
                    throw new McpTransientHttpException($"The MCP server returned HTTP {status}.", retryAfter);
                }
                var wwwAuth = res.Headers.WwwAuthenticate.Count > 0
                    ? string.Join(", ", res.Headers.WwwAuthenticate.Select(h => h.ToString()))
                    : null;
                throw new McpClientException($"The MCP server returned HTTP {status}.", status, wwwAuth);
            }

            if (!expectResult)
                return new RpcResponse(default, nextSessionId);

            var mediaType = res.Content.Headers.ContentType?.MediaType ?? "";
            JsonDocument rpcDoc;
            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                rpcDoc = await ReadSseJsonRpcAsync(
                    res.Content,
                    expectedId,
                    async serverRequest => await HandleServerRequestAsync(
                        http, endpoint, authKind, authHeaderName, secret, nextSessionId, protocolVersion,
                        serverRequest, elicitationHandler, ct),
                    ct);
            }
            else
            {
                using var readCts = new CancellationTokenSource(HttpPhaseTimeout, _time);
                using var linkedRead = CancellationTokenSource.CreateLinkedTokenSource(ct, readCts.Token);
                string payload;
                try
                {
                    payload = await ReadCappedStringAsync(res.Content, McpRules.MaxResponseBytes, linkedRead.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new McpTransientHttpException("The MCP server timed out.");
                }
                rpcDoc = ParseDirectJsonRpc(payload);
            }

            using (rpcDoc)
            {
                var root = rpcDoc.RootElement;
                if (root.TryGetProperty("error", out var errorObj))
                {
                    var errMsg = errorObj.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String
                        ? McpTextSanitizer.Sanitize(msg.GetString())
                        : "MCP tool call returned a JSON-RPC error.";
                    throw new McpClientException(McpJsonRpc.Truncate(string.IsNullOrWhiteSpace(errMsg) ? "MCP error." : errMsg, 300));
                }
                if (!root.TryGetProperty("result", out var result))
                    throw new McpClientException("The MCP server returned a response without a result.");

                return new RpcResponse(result.Clone(), nextSessionId);
            }
        }
    }

    private static async Task<string> ReadCappedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new McpClientException($"The MCP server response exceeded {maxBytes:N0} bytes.");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static JsonDocument ParseDirectJsonRpc(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            throw new McpClientException("The MCP server returned an empty response.");
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new McpClientException("The MCP server returned invalid JSON.");
        }
    }

    private async Task HandleServerRequestAsync(
        HttpClient http,
        Uri endpoint,
        McpAuthKind authKind,
        string? authHeaderName,
        string? secret,
        string? sessionId,
        string protocolVersion,
        JsonElement requestRoot,
        IMcpElicitationHandler? elicitationHandler,
        CancellationToken ct)
    {
        if (!requestRoot.TryGetProperty("id", out var idEl) || idEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            return;
        var rawId = idEl.GetRawText();
        var method = requestRoot.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String
            ? mEl.GetString()
            : null;

        string replyJson;
        if (string.Equals(method, "elicitation/create", StringComparison.Ordinal) && elicitationHandler is not null)
        {
            var hasParams = requestRoot.TryGetProperty("params", out var paramsEl);
            string? err = null;
            if (!hasParams || !McpElicitationSchemaValidator.TryParseRequest(paramsEl, out var message, out var schema, out err))
            {
                replyJson = BuildRpcErrorJson(rawId, -32602, err ?? "Invalid elicitation params.");
            }
            else
            {
                var resolution = await elicitationHandler.RequestAsync(message, schema!, ct);
                replyJson = BuildElicitationResultJson(rawId, resolution);
            }
        }
        else
        {
            replyJson = BuildRpcErrorJson(rawId, -32601, "Method not found");
        }

        await PostJsonRpcAsync(http, endpoint, authKind, authHeaderName, secret, sessionId, protocolVersion,
            replyJson, expectResult: false, expectedId: null, elicitationHandler: null, ct);
    }

    private async Task<JsonDocument> ReadSseJsonRpcAsync(
        HttpContent content,
        int? expectedId,
        Func<JsonElement, Task> onServerRequest,
        CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[8192];
        var decoder = Encoding.UTF8.GetDecoder();
        var charBuf = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        var lineSb = new StringBuilder();
        var dataLines = new List<string>();
        JsonDocument? fallback = null;
        var totalBytes = 0;

        async Task<JsonDocument?> ProcessEventBlockAsync()
        {
            if (dataLines.Count == 0) return null;
            var raw = string.Join("\n", dataLines).Trim();
            dataLines.Clear();
            if (string.IsNullOrEmpty(raw) || raw == "[DONE]") return null;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(raw);
            }
            catch (JsonException)
            {
                return null;
            }

            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("method", out _) && root.TryGetProperty("id", out _))
            {
                using (doc)
                {
                    await onServerRequest(root);
                }
                return null;
            }

            if (expectedId is { } id && root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("id", out var idProp)
                && idProp.ValueKind == JsonValueKind.Number
                && idProp.TryGetInt32(out var got) && got == id)
            {
                return doc;
            }

            if (root.ValueKind == JsonValueKind.Object
                && (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _)))
            {
                fallback?.Dispose();
                fallback = doc;
                return null;
            }

            doc.Dispose();
            return null;
        }

        while (true)
        {
            int read;
            try
            {
                using var readCts = new CancellationTokenSource(HttpPhaseTimeout, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, readCts.Token);
                read = await stream.ReadAsync(buffer, linked.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                fallback?.Dispose();
                throw new McpTransientHttpException("The MCP server SSE stream timed out.");
            }

            if (read == 0)
                break;

            totalBytes += read;
            if (totalBytes > McpRules.MaxResponseBytes)
            {
                fallback?.Dispose();
                throw new McpClientException($"The MCP server response exceeded {McpRules.MaxResponseBytes:N0} bytes.");
            }

            var chars = decoder.GetChars(buffer, 0, read, charBuf, 0, flush: false);
            for (var i = 0; i < chars; i++)
            {
                var ch = charBuf[i];
                if (ch == '\n')
                {
                    var line = lineSb.ToString().TrimEnd('\r');
                    lineSb.Clear();
                    if (line.Length == 0)
                    {
                        if (await ProcessEventBlockAsync() is { } matched)
                        {
                            fallback?.Dispose();
                            return matched;
                        }
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        dataLines.Add(line[5..].TrimStart());
                    }
                }
                else
                {
                    lineSb.Append(ch);
                }
            }
        }

        if (lineSb.Length > 0)
        {
            var tail = lineSb.ToString().TrimEnd('\r');
            if (tail.StartsWith("data:", StringComparison.Ordinal))
                dataLines.Add(tail[5..].TrimStart());
        }
        if (await ProcessEventBlockAsync() is { } finalMatch)
        {
            fallback?.Dispose();
            return finalMatch;
        }
        if (fallback is not null) return fallback;
        throw new McpClientException("The MCP server SSE stream contained no JSON-RPC response.");
    }

    private static string BuildRpcErrorJson(string rawId, int code, string message) =>
        $$"""{"jsonrpc":"2.0","id":{{rawId}},"error":{"code":{{code}},"message":{{JsonSerializer.Serialize(message)}} } }""";

    private static string BuildElicitationResultJson(string rawId, McpElicitationResolution resolution)
    {
        var actionStr = resolution.Action switch
        {
            McpElicitationAction.Accept => "accept",
            McpElicitationAction.Decline => "decline",
            _ => "cancel",
        };
        if (resolution.Action == McpElicitationAction.Accept && resolution.Content is not null)
        {
            return $$"""{"jsonrpc":"2.0","id":{{rawId}},"result":{"action":"accept","content":{{JsonSerializer.Serialize(resolution.Content)}} } }""";
        }
        return $$"""{"jsonrpc":"2.0","id":{{rawId}},"result":{"action":{{JsonSerializer.Serialize(actionStr)}} } }""";
    }

    private static string BuildRpcJson(int id, string method, string paramsRawJson) =>
        $$"""{"jsonrpc":"2.0","id":{{id}},"method":{{JsonSerializer.Serialize(method)}},"params":{{paramsRawJson}}}""";

    private static string BuildNotificationJson(string method) =>
        $$"""{"jsonrpc":"2.0","method":{{JsonSerializer.Serialize(method)}},"params":{} }""";
}
