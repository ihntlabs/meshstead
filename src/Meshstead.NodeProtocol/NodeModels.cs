using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.NodeProtocol;

[JsonConverter(typeof(JsonStringEnumConverter<NodeFilesPosture>))]
public enum NodeFilesPosture
{
    Off = 0,
    Ask = 1,
    AllowInRoots = 2,
}

[JsonConverter(typeof(JsonStringEnumConverter<NodeShellPosture>))]
public enum NodeShellPosture
{
    Off = 0,
    Ask = 1,
    Allow = 2,
}

[JsonConverter(typeof(JsonStringEnumConverter<NodeScreenPosture>))]
public enum NodeScreenPosture
{
    Off = 0,
    Ask = 1,
    Allow = 2,
}

[JsonConverter(typeof(JsonStringEnumConverter<NodeCuaPosture>))]
public enum NodeCuaPosture
{
    Off = 0,
    Ask = 1,
    Lease = 2,
}

[JsonConverter(typeof(JsonStringEnumConverter<NodeToolErrorCode>))]
public enum NodeToolErrorCode
{
    None = 0,
    PolicyOff = 1,
    PathDenied = 2,
    ApprovalDenied = 3,
    ApprovalTimedOut = 4,
    NotFound = 5,
    IsDirectory = 6,
    BinaryFile = 7,
    TooLarge = 8,
    AmbiguousMatch = 9,
    NoMatch = 10,
    InvalidArgs = 11,
    Cancelled = 12,
    InternalError = 13,
    TimedOut = 14,
    ProcessFailed = 15,
    Paused = 16,
    DriverUnavailable = 17,
    AppBlocked = 18,
}

[JsonConverter(typeof(JsonStringEnumConverter<NodeApprovalDecision>))]
public enum NodeApprovalDecision
{
    AllowOnce = 0,
    Deny = 1,
}

[JsonConverter(typeof(JsonStringEnumConverter<NodeDeviceProfile>))]
public enum NodeDeviceProfile
{
    Personal = 0,
    LanBridge = 1,
    WorkspaceHost = 2,
}

[JsonConverter(typeof(JsonStringEnumConverter<NodeLocalMcpPosture>))]
public enum NodeLocalMcpPosture
{
    Off = 0,
    Ask = 1,
    Lease = 2,
    Allow = 3,
}

[JsonConverter(typeof(JsonStringEnumConverter<NodeLocalMcpTransport>))]
public enum NodeLocalMcpTransport
{
    Stdio = 0,
    Http = 1,
}

/// <summary>Advertised tool metadata for a local or bridge MCP server.</summary>
public sealed record NodeAdvertisedMcpTool(
    string RemoteName,
    string? Description = null,
    string? InputSchemaJson = null,
    bool? ReadOnlyHint = null,
    bool? DestructiveHint = null);

/// <summary>Advertised local or bridge MCP server summary carried in <see cref="NodeHello"/>.</summary>
public sealed record NodeAdvertisedMcpServer(
    string Slug,
    string Name,
    NodeLocalMcpPosture Posture,
    bool VisionOnly = false,
    bool Healthy = true,
    string? Error = null,
    IReadOnlyList<NodeAdvertisedMcpTool>? Tools = null);

/// <summary>Advertised LAN bridge service summary carried in <see cref="NodeHello"/>.</summary>
public sealed record NodeBridgeServiceInfo(
    string Type,
    string Slug,
    string Name,
    bool Healthy = true,
    bool ReadOnly = false,
    string? Error = null);

/// <summary>Coarse non-secret capability posture advertised by the node on connect (never carries raw local paths).</summary>
public sealed record NodePosture(
    NodeFilesPosture Files,
    NodeShellPosture Shell,
    int AllowedRootCount,
    NodeScreenPosture Screen = NodeScreenPosture.Off,
    NodeCuaPosture Cua = NodeCuaPosture.Off,
    int LocalMcpServerCount = 0,
    int BridgeServiceCount = 0,
    NodeDeviceProfile Profile = NodeDeviceProfile.Personal,
    NodeWorkspacePosture WorkspacePosture = NodeWorkspacePosture.Scrubbed,
    bool AllowGitWorktrees = true,
    bool AllowGitClones = true,
    bool CloneOnly = false);

/// <summary>Initial handshake payload sent by <c>meshstead-node</c> after SignalR handshake completes.</summary>
public sealed record NodeHello(
    int ProtocolVersion,
    string ClientVersion,
    string Os,
    string Arch,
    string Hostname,
    NodePosture Posture,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<NodeAdvertisedMcpServer>? McpServers = null,
    IReadOnlyList<NodeBridgeServiceInfo>? BridgeServices = null,
    NodeDeviceProfile Profile = NodeDeviceProfile.Personal,
    NodeWorkspacePosture WorkspacePosture = NodeWorkspacePosture.Scrubbed,
    bool AllowGitWorktrees = true,
    IReadOnlyList<NodeAdvertisedWorkspaceRoot>? WorkspaceRoots = null,
    IReadOnlyList<NodeAdvertisedAgent>? Agents = null,
    bool AllowGitClones = true,
    bool CloneOnly = false);

/// <summary>Tool invocation dispatched from <c>NodeHub</c> to the paired device.</summary>
public sealed record NodeToolRequest(
    string CallKey,
    string Tool,
    string ArgumentsJson,
    string? AgentName,
    int TimeoutSeconds,
    IReadOnlyList<string>? DangerWarnings = null);

/// <summary>Interim execution update sent from the device back to <c>NodeHub</c> (e.g. awaiting local approval).</summary>
public sealed record NodeToolStatusUpdate(
    string CallKey,
    string State,
    string? Summary = null,
    string? ApprovalId = null);

/// <summary>Bounded Base64 binary chunk streamed from the device to <c>NodeHub</c> before <see cref="NodeToolResponse"/> (used by <c>device_screenshot</c>).</summary>
public sealed record NodeToolChunk(
    string CallKey,
    int ChunkIndex,
    int TotalChunks,
    string DataBase64,
    string MediaType);

/// <summary>Terminal result returned from the device for one <see cref="NodeToolRequest"/>.</summary>
public sealed record NodeToolResponse(
    string CallKey,
    bool Ok,
    string Content,
    NodeToolErrorCode ErrorCode = NodeToolErrorCode.None,
    string? ErrorMessage = null,
    bool Truncated = false,
    bool HasBinary = false,
    string? BinaryMediaType = null,
    long BinaryLength = 0)
{
    /// <summary>In-memory binary payload streamed separately via <see cref="NodeToolChunk"/> frames; never serialized inline into JSON.</summary>
    [JsonIgnore]
    public byte[]? BinaryData { get; init; }
}

/// <summary>Best-effort cancellation signal sent from <c>NodeHub</c> when a turn or call is stopped.</summary>
public sealed record NodeCancelRequest(string CallKey, string Reason);

/// <summary>Request sent by <c>meshstead-node pair</c> to <c>POST /api/node/pair/exchange</c>.</summary>
public sealed record NodePairExchangeRequest(
    string Code,
    string? Name = null,
    string? Os = null,
    string? Arch = null,
    string? ClientVersion = null);

/// <summary>Response returned by <c>POST /api/node/pair/exchange</c> containing the one-time raw <c>msn_...</c> token.</summary>
public sealed record NodePairExchangeResponse(
    Guid DeviceId,
    string DeviceName,
    string Token,
    string TokenPrefix,
    string HubPath);

/// <summary>Local MCP server entry configured in <c>policy.json</c> (personal desktop or LAN bridge).</summary>
public sealed class LocalMcpServerConfig
{
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Preset { get; set; }
    public NodeLocalMcpTransport Transport { get; set; } = NodeLocalMcpTransport.Stdio;
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = [];
    public string? Url { get; set; }
    public string? AuthHeaderName { get; set; }
    public string? AuthToken { get; set; }
    public string? WorkingDirectory { get; set; }
    public NodeLocalMcpPosture Posture { get; set; } = NodeLocalMcpPosture.Ask;
    public int LeaseMinutes { get; set; } = NodeLimits.DefaultMcpLeaseMinutes;
    public bool VisionOnly { get; set; }
    public List<string> DisabledTools { get; set; } = [];
    public List<string> AllowedTools { get; set; } = [];
}

/// <summary>Home Assistant service configuration for a <see cref="NodeDeviceProfile.LanBridge"/> node.</summary>
public sealed class LanBridgeHomeAssistantConfig
{
    public bool Enabled { get; set; }
    public string? Url { get; set; }
    public string? TokenEnv { get; set; }
    public string? Token { get; set; }
    public bool ReadOnly { get; set; }
    public List<string> AllowedDomains { get; set; } = [];
    public List<string> DeniedDomains { get; set; } = ["hassio", "shell_command", "rest_command", "homeassistant"];
}

/// <summary>LAN bridge configuration section in <c>policy.json</c> when <c>profile</c> is <see cref="NodeDeviceProfile.LanBridge"/>.</summary>
public sealed class LanBridgePolicyConfig
{
    public LanBridgeHomeAssistantConfig? HomeAssistant { get; set; }
    public List<LocalMcpServerConfig> McpServers { get; set; } = [];
}

/// <summary>Local <c>policy.json</c> schema owned and enforced exclusively by <c>meshstead-node</c> (Wall 2).</summary>
public sealed class NodePolicyConfig
{
    public NodeDeviceProfile Profile { get; set; } = NodeDeviceProfile.Personal;
    public NodeFilesPosture Files { get; set; } = NodeFilesPosture.Ask;
    public NodeShellPosture Shell { get; set; } = NodeShellPosture.Off;
    public NodeScreenPosture Screen { get; set; } = NodeScreenPosture.Off;
    public NodeCuaPosture Cua { get; set; } = NodeCuaPosture.Off;
    public int CuaLeaseMinutes { get; set; } = NodeLimits.DefaultCuaLeaseMinutes;
    public List<string> CuaAllowedApps { get; set; } = [];
    public List<string> CuaDeniedApps { get; set; } = [];
    public string? CuaDriverPath { get; set; }
    public List<string> AllowInRoots { get; set; } = [];
    public List<string> ExtraDenyPaths { get; set; } = [];
    public List<string> ExtraAskPaths { get; set; } = [];
    public List<string> AllowedEnv { get; set; } = [];
    public bool NativePrompts { get; set; } = true;
    public int ApprovalTimeoutSeconds { get; set; } = NodeLimits.DefaultApprovalTimeoutSeconds;
    public List<LocalMcpServerConfig> LocalMcpServers { get; set; } = [];
    public LanBridgePolicyConfig? LanBridge { get; set; }
    public NodeWorkspacePosture WorkspacePosture { get; set; } = NodeWorkspacePosture.Scrubbed;
    public List<NodeWorkspaceRootConfig> WorkspaceRoots { get; set; } = [];
    public bool AllowGitWorktrees { get; set; } = true;
    public bool AllowGitClones { get; set; } = true;
    public bool CloneOnly { get; set; } = false;
    public bool AllowSshAuthSock { get; set; } = false;
    public List<LocalAcpAgentConfig> AcpAgents { get; set; } = [];
}

/// <summary>Pending local approval item surfaced via <c>meshstead-node approve</c>.</summary>
public sealed record NodeApprovalPrompt(
    string ApprovalId,
    string CallKey,
    string Tool,
    string Summary,
    string? Path,
    string? Detail,
    string? AgentName,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);

/// <summary>Local daemon status reported by <c>meshstead-node status</c>.</summary>
public sealed record NodeDaemonStatus(
    bool Connected,
    string? ServerUrl,
    Guid? DeviceId,
    string? DeviceName,
    string State,
    NodePosture Posture,
    int PendingApprovals,
    DateTimeOffset? ConnectedSince,
    string? LastError,
    DateTimeOffset? CuaLeaseExpiresAt = null,
    IReadOnlyDictionary<string, DateTimeOffset>? McpLeaseExpiries = null,
    NodeDeviceProfile Profile = NodeDeviceProfile.Personal);

/// <summary>Local IPC command sent from CLI subcommands to the running <c>meshstead-node run</c> daemon.</summary>
public sealed record NodeControlCommand(
    string Action,
    string? ApprovalId = null,
    NodeApprovalDecision? Decision = null);

/// <summary>Local IPC reply from the running <c>meshstead-node run</c> daemon.</summary>
public sealed record NodeControlReply(
    bool Ok,
    string? Message = null,
    NodeDaemonStatus? Status = null,
    IReadOnlyList<NodeApprovalPrompt>? PendingApprovals = null);

/// <summary>Arguments for <c>device_list_files</c>.</summary>
public sealed record DeviceListFilesArgs(
    [property: JsonPropertyName("path")] string? Path = null,
    [property: JsonPropertyName("recursive")] bool Recursive = false,
    [property: JsonPropertyName("max_entries")] int? MaxEntries = null);

/// <summary>Arguments for <c>device_read_file</c>.</summary>
public sealed record DeviceReadFileArgs(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("start_line")] int? StartLine = null,
    [property: JsonPropertyName("max_lines")] int? MaxLines = null);

/// <summary>Arguments for <c>device_edit_file</c>.</summary>
public sealed record DeviceEditFileArgs(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("old_text")] string OldText,
    [property: JsonPropertyName("new_text")] string NewText,
    [property: JsonPropertyName("replace_all")] bool ReplaceAll = false);

/// <summary>Arguments for <c>device_write_file</c>.</summary>
public sealed record DeviceWriteFileArgs(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("create_directories")] bool CreateDirectories = false);

/// <summary>
/// Arguments for <c>device_exec</c>. Deliberately omits any <c>secrets</c> property so server Vault /
/// UserSecret credentials never cross <c>/hubs/node</c>.
/// </summary>
public sealed record DeviceExecArgs(
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("working_directory")] string? WorkingDirectory = null,
    [property: JsonPropertyName("timeout_seconds")] int? TimeoutSeconds = null);

/// <summary>Arguments for opt-in <c>device_screenshot</c>.</summary>
public sealed record DeviceScreenshotArgs(
    [property: JsonPropertyName("display")] int? Display = null,
    [property: JsonPropertyName("title")] string? Title = null);

/// <summary>AOT-safe JSON converter accepting either string or numeric JSON tokens as a string (e.g. window_id, since).</summary>
public sealed class FlexibleStringJsonConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => reader.TryGetInt64(out var i)
                ? i.ToString(CultureInfo.InvariantCulture)
                : reader.GetDouble().ToString(CultureInfo.InvariantCulture),
            _ => throw new JsonException($"Expected string or number token, got {reader.TokenType}."),
        };

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }
}

/// <summary>Arguments for opt-in <c>device_cua</c> desktop control via <c>cua-driver</c> MCP.</summary>
public sealed record DeviceCuaArgs(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("pid")] int? Pid = null,
    [property: JsonPropertyName("window_id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? WindowId = null,
    [property: JsonPropertyName("app")] string? App = null,
    [property: JsonPropertyName("query")] string? Query = null,
    [property: JsonPropertyName("include_screenshot")] bool? IncludeScreenshot = null,
    [property: JsonPropertyName("since"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? Since = null,
    [property: JsonPropertyName("element_token")] string? ElementToken = null,
    [property: JsonPropertyName("x")] double? X = null,
    [property: JsonPropertyName("y")] double? Y = null,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("clear")] bool? Clear = null,
    [property: JsonPropertyName("key")] string? Key = null,
    [property: JsonPropertyName("keys")] IReadOnlyList<string>? Keys = null,
    [property: JsonPropertyName("delta_x")] double? DeltaX = null,
    [property: JsonPropertyName("delta_y")] double? DeltaY = null,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = null,
    [property: JsonPropertyName("ms")] int? Ms = null,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("share")] bool? Share = null);

/// <summary>Tool names for paired device tools.</summary>
public static class NodeToolNames
{
    public const string Status = "device_status";
    public const string ListFiles = "device_list_files";
    public const string ReadFile = "device_read_file";
    public const string EditFile = "device_edit_file";
    public const string WriteFile = "device_write_file";
    public const string Exec = "device_exec";
    public const string Screenshot = "device_screenshot";
    public const string Cua = "device_cua";
    public const string AcpTurn = "acp_turn";

    public const string LocalMcpPrefix = "device_mcp_";
    public const string BridgeMcpPrefix = "bridge_mcp_";
    public const string BridgeHaListEntities = "bridge_ha_list_entities";
    public const string BridgeHaGetState = "bridge_ha_get_state";
    public const string BridgeHaCallService = "bridge_ha_call_service";

    public static string FormatLocalMcpToolName(string slug, string remoteToolName) =>
        BuildPrefixedMcpToolName(LocalMcpPrefix, slug, remoteToolName);

    public static string FormatBridgeMcpToolName(string slug, string remoteToolName) =>
        BuildPrefixedMcpToolName(BridgeMcpPrefix, slug, remoteToolName);

    private static string BuildPrefixedMcpToolName(string prefix, string slug, string remoteToolName)
    {
        var slugPart = NormalizeMcpSegment(slug, "app");
        var toolPart = NormalizeMcpSegment(remoteToolName, "tool");
        var full = $"{prefix}{slugPart}_{toolPart}";
        if (full.Length <= 64)
            return full;

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{slug}:{remoteToolName}"));
        var shortHash = Convert.ToHexStringLower(hashBytes.AsSpan(0, 3));
        var maxStem = 64 - 7;
        var stem = full[..Math.Min(full.Length, maxStem)].TrimEnd('_');
        return $"{stem}_{shortHash}";
    }

    private static string NormalizeMcpSegment(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var sb = new StringBuilder(raw.Length);
        var lastUnderscore = false;
        foreach (var ch in raw.Trim())
        {
            var mapped = ch is >= 'a' and <= 'z' ? ch
                : ch is >= 'A' and <= 'Z' ? (char)(ch + 32)
                : ch is >= '0' and <= '9' ? ch
                : '_';
            if (mapped == '_')
            {
                if (sb.Length == 0 || lastUnderscore) continue;
                lastUnderscore = true;
                sb.Append('_');
            }
            else
            {
                lastUnderscore = false;
                sb.Append(mapped);
            }
        }

        var result = sb.ToString().TrimEnd('_');
        return result.Length > 0 ? result : fallback;
    }

    public static bool IsLocalMcpTool(string? toolName) =>
        !string.IsNullOrEmpty(toolName) && toolName.StartsWith(LocalMcpPrefix, StringComparison.Ordinal);

    public static bool IsBridgeMcpTool(string? toolName) =>
        !string.IsNullOrEmpty(toolName) && toolName.StartsWith(BridgeMcpPrefix, StringComparison.Ordinal);

    public static bool IsBridgeHaTool(string? toolName) =>
        toolName is BridgeHaListEntities or BridgeHaGetState or BridgeHaCallService;

    public static readonly string[] Phase1All =
    [
        Status,
        ListFiles,
        ReadFile,
        EditFile,
        WriteFile,
    ];

    public static readonly string[] Phase2All =
    [
        Status,
        ListFiles,
        ReadFile,
        EditFile,
        WriteFile,
        Exec,
    ];

    public static readonly string[] Phase3All =
    [
        Status,
        ListFiles,
        ReadFile,
        EditFile,
        WriteFile,
        Exec,
        Screenshot,
    ];

    public static readonly string[] Phase4All =
    [
        Status,
        ListFiles,
        ReadFile,
        EditFile,
        WriteFile,
        Exec,
        Screenshot,
        Cua,
    ];
}

/// <summary>SignalR hub method names shared between <c>NodeHub</c> and <c>Meshstead.Node</c>.</summary>
public static class NodeHubMethods
{
    // Client -> Server
    public const string Hello = "Hello";
    public const string ReportToolStatus = "ReportToolStatus";
    public const string ReportToolChunk = "ReportToolChunk";
    public const string ReportToolResult = "ReportToolResult";
    public const string ReportAcpEvent = "ReportAcpEvent";
    public const string InvokeAcpLoopbackTool = "InvokeAcpLoopbackTool";

    // Server -> Client
    public const string ExecuteTool = "ExecuteTool";
    public const string CancelTool = "CancelTool";
    public const string DeliverAcpPermissionDecision = "DeliverAcpPermissionDecision";
    public const string DeliverAcpLoopbackToolResult = "DeliverAcpLoopbackToolResult";
}
