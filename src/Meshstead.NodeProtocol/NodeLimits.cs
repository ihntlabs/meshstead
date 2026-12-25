namespace Meshstead.NodeProtocol;

/// <summary>Protocol constants and size/time limits shared by <c>meshstead-node</c> and <c>NodeHub</c>.</summary>
public static class NodeLimits
{
    public const int ProtocolVersion = 1;
    public const string TokenPrefix = "msn_";
    public const string PairingCodePrefix = "MSN-";
    public const string HubPath = "/hubs/node";

    /// <summary>Maximum SignalR WebSocket frame size accepted on <c>/hubs/node</c> (512 KB).</summary>
    public const int MaxHubFrameBytes = 512 * 1024;

    /// <summary>Maximum UTF-8 bytes returned from a local file read or output payload (256 KB).</summary>
    public const int MaxFileReadBytes = 256 * 1024;

    /// <summary>Maximum UTF-8 bytes accepted for a local file write or edit payload (256 KB).</summary>
    public const int MaxFileWriteBytes = 256 * 1024;

    /// <summary>Maximum UTF-8 bytes accepted for a <c>device_exec</c> command string (32 KB).</summary>
    public const int MaxCommandBytes = 32 * 1024;

    /// <summary>Maximum UTF-8 bytes captured across stdout+stderr for <c>device_exec</c> (256 KB).</summary>
    public const int MaxExecOutputBytes = 256 * 1024;

    /// <summary>Maximum UTF-8 bytes returned for generic tool text output (256 KB).</summary>
    public const int MaxToolOutputBytes = 256 * 1024;

    /// <summary>Maximum decoded PNG bytes accepted for <c>device_screenshot</c> and <c>device_cua</c> captures (10 MiB).</summary>
    public const int MaxScreenshotBytes = 10 * 1024 * 1024;

    /// <summary>Maximum raw binary bytes carried per SignalR <c>ReportToolChunk</c> frame (256 KiB raw -> ~341 KiB Base64 &lt; 512 KiB frame limit).</summary>
    public const int MaxBinaryChunkRawBytes = 256 * 1024;

    /// <summary>Default timeout for local <c>device_screenshot</c> capture (60 seconds).</summary>
    public const int ScreenshotTimeoutSeconds = 60;

    /// <summary>Default CUA desktop-control lease duration in minutes.</summary>
    public const int DefaultCuaLeaseMinutes = 5;

    /// <summary>Minimum allowed CUA lease duration in minutes.</summary>
    public const int MinCuaLeaseMinutes = 1;

    /// <summary>Maximum allowed CUA lease duration in minutes.</summary>
    public const int MaxCuaLeaseMinutes = 15;

    /// <summary>Default timeout for a <c>device_cua</c> tool request (60 seconds).</summary>
    public const int DefaultCuaTimeoutSeconds = 60;

    /// <summary>Strict per-call timeout for a single <c>cua-driver</c> MCP JSON-RPC call (30 seconds).</summary>
    public const int CuaCallTimeoutSeconds = 30;

    public const int DefaultExecTimeoutSeconds = 180;
    public const int MaxExecTimeoutSeconds = 600;

    /// <summary>Grace window for mid-command WebSocket reconnect before killing the process group (15 seconds).</summary>
    public const int ExecReconnectGraceSeconds = 15;

    /// <summary>Retention window for completed <c>CallKey</c> entries in the node's bounded LRU ledger (15 minutes).</summary>
    public const int CallLedgerTtlMinutes = 15;

    /// <summary>Maximum number of entries retained in the node's <c>CallKey</c> LRU ledger.</summary>
    public const int CallLedgerMaxEntries = 256;

    public const int MaxListEntries = 500;
    public const int DefaultLinesPerPage = 400;
    public const int MaxLinesPerPage = 2_000;

    /// <summary>Default local approval timeout (120 seconds, matching MCP elicitation).</summary>
    public const int DefaultApprovalTimeoutSeconds = 120;

    /// <summary>Reconnect grace window held before hiding <c>device_*</c> tools from prompt cache (60 seconds).</summary>
    public const int ReconnectGraceSeconds = 60;

    public const int KeepAliveSeconds = 15;
    public const int MaxDeviceNameLength = 80;

    /// <summary>Maximum number of local MCP servers advertised per paired node.</summary>
    public const int MaxMcpServersPerNode = 10;

    /// <summary>Maximum number of tools advertised per local MCP server.</summary>
    public const int MaxMcpToolsPerServer = 64;

    /// <summary>Maximum UTF-8 bytes for a single advertised MCP tool input schema.</summary>
    public const int MaxMcpToolSchemaBytes = 16 * 1024;

    /// <summary>Maximum UTF-8 bytes for the serialized <c>NodeHello</c> MCP advertisement payload.</summary>
    public const int MaxMcpHelloPayloadBytes = 256 * 1024;

    /// <summary>Maximum character length for an advertised MCP tool description.</summary>
    public const int MaxMcpDescriptionLength = 1024;

    /// <summary>Strict per-call timeout for a single local MCP JSON-RPC call (60 seconds).</summary>
    public const int McpCallTimeoutSeconds = 60;

    /// <summary>Maximum number of <c>tools/list</c> pagination pages traversed per MCP server.</summary>
    public const int MaxMcpPaginationPages = 5;

    /// <summary>Default local MCP lease duration in minutes.</summary>
    public const int DefaultMcpLeaseMinutes = 10;

    /// <summary>Maximum inline UTF-8 bytes returned in <c>WsRunReply</c>, <c>WsReadFileReply</c>, and <c>WsProcessGetReply</c> (384 KiB).</summary>
    public const int MaxWorkspaceInlineUtf8Bytes = 384 * 1024;

    /// <summary>Maximum concurrent background processes tracked per workspace.</summary>
    public const int MaxWorkspaceProcessesPerWorkspace = 8;

    /// <summary>Maximum concurrent background processes tracked across the entire node daemon.</summary>
    public const int MaxWorkspaceProcessesTotal = 16;

    /// <summary>Per-stream ring buffer size retained for each background workspace process (256 KiB).</summary>
    public const int WorkspaceProcessRingBufferBytes = 256 * 1024;

    /// <summary>Maximum entries returned from <c>ws_list</c>.</summary>
    public const int MaxWorkspaceListEntries = 2_000;

    /// <summary>Maximum matches returned from <c>ws_search_files</c>.</summary>
    public const int MaxWorkspaceSearchResults = 500;

    /// <summary>Maximum files traversed during <c>ws_usage</c>.</summary>
    public const int MaxWorkspaceUsageFiles = 25_000;

    /// <summary>Maximum UTF-8 bytes allowed for text inside a single <c>NodeAcpStreamEvent</c> (64 KiB).</summary>
    public const int MaxAcpEventTextBytes = 64 * 1024;

    /// <summary>Maximum accumulated UTF-8 bytes returned in <c>AcpTurnReply.FinalText</c> (256 KiB).</summary>
    public const int MaxAcpReplyBytes = 256 * 1024;

    /// <summary>Maximum concurrent ACP agent turns allowed per paired node daemon.</summary>
    public const int MaxConcurrentAcpTurns = 2;

    /// <summary>Maximum number of configured/advertised ACP agents per paired node.</summary>
    public const int MaxAcpAgents = 8;
}
