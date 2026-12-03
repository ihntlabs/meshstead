using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshstead.Connections;
using Meshstead.Mcp;

namespace Meshstead.Tools.Mcp;

public sealed record McpSyncResult(IReadOnlyList<McpToolSpec> Tools);

public sealed record McpCallResult(bool IsError, string Content);

public sealed class McpClientException(string message) : Exception(message);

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
        CancellationToken ct);
}

public sealed class McpHttpClient(IConnectionTransport transport) : IMcpClient
{
    private const string ProtocolVersion = "2025-03-26";
    private const int MaxPages = 5;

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
        using var http = CreateClient(destinations);
        var nextId = 1;
        var sessionId = await InitializeAsync(http, endpoint, authKind, authHeaderName, secret, nextId++, ct);

        var specs = new List<McpToolSpec>();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;

        for (var page = 0; page < MaxPages && specs.Count < McpRules.MaxToolsPerServer; page++)
        {
            var reqId = nextId++;
            var p = cursor is null ? "{}" : JsonSerializer.Serialize(new { cursor });
            var rpc = await PostJsonRpcAsync(http, endpoint, authKind, authHeaderName, secret, sessionId,
                BuildRpcJson(reqId, "tools/list", p), expectResult: true, reqId, ct);

            if (!rpc.Result.TryGetProperty("tools", out var toolsEl) || toolsEl.ValueKind != JsonValueKind.Array)
                throw new McpClientException("The MCP server returned an invalid tools/list response.");

            foreach (var item in toolsEl.EnumerateArray())
            {
                if (specs.Count >= McpRules.MaxToolsPerServer) break;
                if (TryParseToolSpec(slug, item, usedNames) is { } spec)
                    specs.Add(spec);
            }

            cursor = rpc.Result.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(next.GetString())
                ? next.GetString()
                : null;
            if (cursor is null) break;
        }

        return new McpSyncResult(specs);
    }

    public async Task<McpCallResult> CallToolAsync(
        McpServer server,
        string? secret,
        IReadOnlyList<ApprovedDestination> destinations,
        string remoteToolName,
        string argumentsJson,
        CancellationToken ct)
    {
        if (!McpRules.TryNormalizeUrl(server.Url, out var endpoint, out var urlError))
            throw new McpClientException(urlError!);

        using var http = CreateClient(destinations);
        var sessionId = await InitializeAsync(http, endpoint, server.AuthKind, server.AuthHeaderName, secret, 1, ct);

        using var argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        if (argsDoc.RootElement.ValueKind != JsonValueKind.Object)
            throw new McpClientException("Tool arguments must be a JSON object.");

        var paramsJson = JsonSerializer.Serialize(new
        {
            name = remoteToolName,
            arguments = argsDoc.RootElement,
        });

        var rpc = await PostJsonRpcAsync(http, endpoint, server.AuthKind, server.AuthHeaderName, secret, sessionId,
            BuildRpcJson(2, "tools/call", paramsJson), expectResult: true, expectedId: 2, ct);

        var isError = rpc.Result.TryGetProperty("isError", out var errProp)
            && errProp.ValueKind == JsonValueKind.True;

        var contentText = ExtractContentText(rpc.Result);
        return new McpCallResult(isError, contentText);
    }

    private HttpClient CreateClient(IReadOnlyList<ApprovedDestination> destinations) =>
        new(transport.Create(destinations), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(50),
        };

    private static async Task<string?> InitializeAsync(
        HttpClient http,
        Uri endpoint,
        McpAuthKind authKind,
        string? authHeaderName,
        string? secret,
        int id,
        CancellationToken ct)
    {
        var initParams = JsonSerializer.Serialize(new
        {
            protocolVersion = ProtocolVersion,
            capabilities = new { },
            clientInfo = new { name = "meshstead", version = "1.0" },
        });

        var init = await PostJsonRpcAsync(http, endpoint, authKind, authHeaderName, secret, null,
            BuildRpcJson(id, "initialize", initParams), expectResult: true, expectedId: id, ct);

        await PostJsonRpcAsync(http, endpoint, authKind, authHeaderName, secret, init.SessionId,
            BuildNotificationJson("notifications/initialized"), expectResult: false, expectedId: null, ct);

        return init.SessionId;
    }

    private sealed record RpcResponse(JsonElement Result, string? SessionId);

    private static async Task<RpcResponse> PostJsonRpcAsync(
        HttpClient http,
        Uri endpoint,
        McpAuthKind authKind,
        string? authHeaderName,
        string? secret,
        string? sessionId,
        string jsonBody,
        bool expectResult,
        int? expectedId,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", ProtocolVersion);
        if (!string.IsNullOrEmpty(sessionId))
            req.Headers.TryAddWithoutValidation("MCP-Session-Id", sessionId);

        if (authKind == McpAuthKind.Bearer && !string.IsNullOrEmpty(secret))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        else if (authKind == McpAuthKind.Header && !string.IsNullOrEmpty(authHeaderName) && !string.IsNullOrEmpty(secret))
            req.Headers.TryAddWithoutValidation(authHeaderName, secret);

        HttpResponseMessage res;
        try
        {
            res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpClientException("The MCP server timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or FetchRefusedException or IOException)
        {
            throw new McpClientException(ex is FetchRefusedException
                ? $"The MCP endpoint could not be reached securely: {ex.Message}"
                : "The MCP server could not be reached.");
        }

        using (res)
        {
            var nextSessionId = res.Headers.TryGetValues("MCP-Session-Id", out var vals)
                ? vals.FirstOrDefault() ?? sessionId
                : sessionId;

            if (!res.IsSuccessStatusCode)
                throw new McpClientException($"The MCP server returned HTTP {(int)res.StatusCode}.");

            if (!expectResult)
                return new RpcResponse(default, nextSessionId);

            var payload = await ReadCappedStringAsync(res.Content, McpRules.MaxResponseBytes, ct);
            var mediaType = res.Content.Headers.ContentType?.MediaType ?? "";
            var rpcDoc = string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
                ? ParseSseJsonRpc(payload, expectedId)
                : ParseDirectJsonRpc(payload);

            using (rpcDoc)
            {
                var root = rpcDoc.RootElement;
                if (root.TryGetProperty("error", out var errorObj))
                {
                    var errMsg = errorObj.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String
                        ? msg.GetString()
                        : "MCP tool call returned a JSON-RPC error.";
                    throw new McpClientException(Truncate(errMsg ?? "MCP error.", 300));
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

    private static JsonDocument ParseSseJsonRpc(string sseText, int? expectedId)
    {
        JsonDocument? fallback = null;
        var dataLines = new List<string>();

        void FlushEvent(ref JsonDocument? matched)
        {
            if (matched is not null || dataLines.Count == 0)
            {
                dataLines.Clear();
                return;
            }
            var raw = string.Join("\n", dataLines).Trim();
            dataLines.Clear();
            if (string.IsNullOrEmpty(raw) || raw == "[DONE]") return;
            try
            {
                var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (expectedId is { } id && root.TryGetProperty("id", out var idProp)
                    && idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt32(out var got) && got == id)
                {
                    matched = doc;
                    return;
                }
                if (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _))
                {
                    fallback?.Dispose();
                    fallback = doc;
                    return;
                }
                doc.Dispose();
            }
            catch (JsonException) { }
        }

        JsonDocument? matched = null;
        foreach (var line in sseText.Split('\n'))
        {
            var clean = line.TrimEnd('\r');
            if (clean.Length == 0)
            {
                FlushEvent(ref matched);
                if (matched is not null)
                {
                    fallback?.Dispose();
                    return matched;
                }
                continue;
            }
            if (clean.StartsWith("data:", StringComparison.Ordinal))
                dataLines.Add(clean[5..].TrimStart());
        }
        FlushEvent(ref matched);
        if (matched is not null)
        {
            fallback?.Dispose();
            return matched;
        }
        if (fallback is not null) return fallback;
        throw new McpClientException("The MCP server SSE stream contained no JSON-RPC response.");
    }

    private static McpToolSpec? TryParseToolSpec(string slug, JsonElement item, ISet<string> usedNames)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        if (!item.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String) return null;
        var remoteName = nameProp.GetString()?.Trim();
        if (string.IsNullOrEmpty(remoteName)) return null;

        var toolName = McpRules.BuildToolName(slug, remoteName, usedNames);
        var desc = item.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String
            ? descProp.GetString()?.Trim() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(desc)) desc = $"Calls remote MCP tool '{remoteName}'.";
        desc = Truncate(desc, McpRules.MaxToolDescriptionLength);

        var schemaJson = """{"type":"object","properties":{}}""";
        if (item.TryGetProperty("inputSchema", out var schemaProp) && schemaProp.ValueKind == JsonValueKind.Object)
        {
            var node = JsonNode.Parse(schemaProp.GetRawText()) as JsonObject;
            if (node is not null)
            {
                node["type"] ??= "object";
                schemaJson = node.ToJsonString();
            }
        }

        var readOnlyHint = false;
        var destructiveHint = false;
        if (item.TryGetProperty("annotations", out var ann) && ann.ValueKind == JsonValueKind.Object)
        {
            readOnlyHint = ann.TryGetProperty("readOnlyHint", out var ro) && ro.ValueKind == JsonValueKind.True;
            destructiveHint = ann.TryGetProperty("destructiveHint", out var de) && de.ValueKind == JsonValueKind.True;
        }

        var effect = destructiveHint ? ToolEffect.Destructive
            : readOnlyHint ? ToolEffect.Read
            : ToolEffect.Write;

        return new McpToolSpec(remoteName, toolName, desc, schemaJson, effect, readOnlyHint, destructiveHint);
    }

    private static string ExtractContentText(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return result.GetRawText();

        var parts = new List<string>();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (type == "text" && item.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                parts.Add(txt.GetString() ?? "");
            else if (type == "image")
                parts.Add($"[image: {(item.TryGetProperty("mimeType", out var mime) && mime.ValueKind == JsonValueKind.String ? mime.GetString() : "binary")}]");
            else if (type == "resource" && item.TryGetProperty("resource", out var res) && res.ValueKind == JsonValueKind.Object)
            {
                if (res.TryGetProperty("text", out var rtxt) && rtxt.ValueKind == JsonValueKind.String)
                    parts.Add(rtxt.GetString() ?? "");
                else if (res.TryGetProperty("uri", out var ruri) && ruri.ValueKind == JsonValueKind.String)
                    parts.Add($"[resource: {ruri.GetString()}]");
            }
            else
                parts.Add(item.GetRawText());
        }
        return parts.Count > 0 ? string.Join("\n", parts) : "(empty MCP result)";
    }

    private static string BuildRpcJson(int id, string method, string paramsRawJson) =>
        $$"""{"jsonrpc":"2.0","id":{{id}},"method":{{JsonSerializer.Serialize(method)}},"params":{{paramsRawJson}}}""";

    private static string BuildNotificationJson(string method) =>
        $$"""{"jsonrpc":"2.0","method":{{JsonSerializer.Serialize(method)}},"params":{} }""";

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
