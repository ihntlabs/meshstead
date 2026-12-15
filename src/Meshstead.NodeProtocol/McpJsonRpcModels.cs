using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.NodeProtocol;

/// <summary>AOT-safe JSON-RPC 2.0 MCP client capabilities payload (empty object).</summary>
public sealed record McpClientCapabilities;

/// <summary>AOT-safe JSON-RPC 2.0 MCP client identity payload.</summary>
public sealed record McpClientInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

/// <summary>AOT-safe JSON-RPC 2.0 MCP <c>initialize</c> params.</summary>
public sealed record McpInitializeParams(
    [property: JsonPropertyName("protocolVersion")] string ProtocolVersion,
    [property: JsonPropertyName("capabilities")] McpClientCapabilities Capabilities,
    [property: JsonPropertyName("clientInfo")] McpClientInfo ClientInfo);

/// <summary>AOT-safe JSON-RPC 2.0 MCP <c>initialize</c> request.</summary>
public sealed record McpInitializeRequest(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] McpInitializeParams Params);

/// <summary>AOT-safe JSON-RPC 2.0 MCP notification (no <c>id</c>).</summary>
public sealed record McpNotification(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("method")] string Method);

/// <summary>AOT-safe JSON-RPC 2.0 MCP parameterless request (e.g. <c>tools/list</c>).</summary>
public sealed record McpSimpleRequest(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("method")] string Method);

/// <summary>AOT-safe JSON-RPC 2.0 MCP <c>tools/call</c> params.</summary>
public sealed record McpToolCallParams(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] JsonElement Arguments);

/// <summary>AOT-safe JSON-RPC 2.0 MCP <c>tools/call</c> request.</summary>
public sealed record McpToolCallRequest(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] McpToolCallParams Params);

/// <summary>AOT-safe JSON-RPC 2.0 error object.</summary>
public sealed record McpJsonRpcError(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message);

/// <summary>AOT-safe JSON-RPC 2.0 response envelope.</summary>
public sealed record McpJsonRpcResponse(
    [property: JsonPropertyName("jsonrpc")] string? JsonRpc = null,
    [property: JsonPropertyName("id")] int? Id = null,
    [property: JsonPropertyName("result")] JsonElement? Result = null,
    [property: JsonPropertyName("error")] McpJsonRpcError? Error = null);

/// <summary>AOT-safe JSON-RPC 2.0 MCP <c>tools/list</c> params with optional pagination cursor.</summary>
public sealed record McpToolsListParams(
    [property: JsonPropertyName("cursor")] string? Cursor = null);

/// <summary>AOT-safe JSON-RPC 2.0 MCP <c>tools/list</c> request with cursor support.</summary>
public sealed record McpToolsListRequest(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] McpToolsListParams Params);

/// <summary>AOT-safe JSON-RPC 2.0 MCP tool behavioral annotations.</summary>
public sealed record McpToolAnnotations(
    [property: JsonPropertyName("readOnlyHint")] bool? ReadOnlyHint = null,
    [property: JsonPropertyName("destructiveHint")] bool? DestructiveHint = null);

/// <summary>Single tool entry returned by MCP <c>tools/list</c>.</summary>
public sealed record McpToolDescriptor(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("inputSchema")] JsonElement? InputSchema = null,
    [property: JsonPropertyName("annotations")] McpToolAnnotations? Annotations = null);

/// <summary>Result payload returned by MCP <c>tools/list</c>.</summary>
public sealed record McpToolsListResult(
    [property: JsonPropertyName("tools")] List<McpToolDescriptor>? Tools = null,
    [property: JsonPropertyName("nextCursor")] string? NextCursor = null);

/// <summary>Single content item returned by MCP <c>tools/call</c>.</summary>
public sealed record McpContentItem(
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("data")] string? Data = null,
    [property: JsonPropertyName("mimeType")] string? MimeType = null);

/// <summary>Result payload returned by MCP <c>tools/call</c>.</summary>
public sealed record McpToolCallResult(
    [property: JsonPropertyName("content")] List<McpContentItem>? Content = null,
    [property: JsonPropertyName("isError")] bool? IsError = null);
