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
}

[JsonConverter(typeof(JsonStringEnumConverter<NodeApprovalDecision>))]
public enum NodeApprovalDecision
{
    AllowOnce = 0,
    Deny = 1,
}

/// <summary>Coarse non-secret capability posture advertised by the node on connect (never carries raw local paths).</summary>
public sealed record NodePosture(
    NodeFilesPosture Files,
    NodeShellPosture Shell,
    int AllowedRootCount,
    NodeScreenPosture Screen = NodeScreenPosture.Off);

/// <summary>Initial handshake payload sent by <c>meshstead-node</c> after SignalR handshake completes.</summary>
public sealed record NodeHello(
    int ProtocolVersion,
    string ClientVersion,
    string Os,
    string Arch,
    string Hostname,
    NodePosture Posture,
    IReadOnlyList<string> Capabilities);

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

/// <summary>Local <c>policy.json</c> schema owned and enforced exclusively by <c>meshstead-node</c> (Wall 2).</summary>
public sealed class NodePolicyConfig
{
    public NodeFilesPosture Files { get; set; } = NodeFilesPosture.Ask;
    public NodeShellPosture Shell { get; set; } = NodeShellPosture.Off;
    public NodeScreenPosture Screen { get; set; } = NodeScreenPosture.Off;
    public List<string> AllowInRoots { get; set; } = [];
    public List<string> ExtraDenyPaths { get; set; } = [];
    public List<string> ExtraAskPaths { get; set; } = [];
    public List<string> AllowedEnv { get; set; } = [];
    public bool NativePrompts { get; set; } = true;
    public int ApprovalTimeoutSeconds { get; set; } = NodeLimits.DefaultApprovalTimeoutSeconds;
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
    string? LastError);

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
}

/// <summary>SignalR hub method names shared between <c>NodeHub</c> and <c>Meshstead.Node</c>.</summary>
public static class NodeHubMethods
{
    // Client -> Server
    public const string Hello = "Hello";
    public const string ReportToolStatus = "ReportToolStatus";
    public const string ReportToolChunk = "ReportToolChunk";
    public const string ReportToolResult = "ReportToolResult";

    // Server -> Client
    public const string ExecuteTool = "ExecuteTool";
    public const string CancelTool = "CancelTool";
}
