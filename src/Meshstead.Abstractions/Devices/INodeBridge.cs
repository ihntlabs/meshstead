namespace Meshstead.Devices;

public enum NodeBridgeFilesPosture
{
    Off = 0,
    Ask = 1,
    AllowInRoots = 2,
}

public enum NodeBridgeShellPosture
{
    Off = 0,
    Ask = 1,
    Allow = 2,
}

public enum NodeBridgeScreenPosture
{
    Off = 0,
    Ask = 1,
    Allow = 2,
}

public enum NodeDeviceKind
{
    Personal = 0,
    LanBridge = 1,
    WorkspaceHost = 2,
}

public enum NodeBridgeCuaPosture
{
    Off = 0,
    Ask = 1,
    Lease = 2,
}

public sealed record NodeBridgeMcpToolInfo(
    string RemoteName,
    string? Description = null,
    string? InputSchemaJson = null,
    bool? ReadOnlyHint = null,
    bool? DestructiveHint = null);

public sealed record NodeBridgeMcpServerInfo(
    string Slug,
    string Name,
    string Posture,
    bool VisionOnly = false,
    bool Healthy = true,
    string? Error = null,
    IReadOnlyList<NodeBridgeMcpToolInfo>? Tools = null);

public sealed record NodeBridgeServiceInfo(
    string Type,
    string Slug,
    string Name,
    bool Healthy = true,
    bool ReadOnly = false,
    string? Error = null);

/// <summary>Live or recently-disconnected (within 60s prompt-cache grace window) paired device summary.</summary>
public sealed record NodeBridgeDevice(
    Guid DeviceId,
    Guid PersonId,
    Guid OrgId,
    string Name,
    string Slug,
    bool Online,
    bool InGraceWindow,
    NodeBridgeFilesPosture FilesPosture,
    NodeBridgeShellPosture ShellPosture,
    int AllowedRootCount,
    string? Os = null,
    string? Arch = null,
    string? ClientVersion = null,
    DateTimeOffset? ConnectedAt = null,
    DateTimeOffset? DisconnectedAt = null,
    bool Paused = false,
    NodeBridgeScreenPosture ScreenPosture = NodeBridgeScreenPosture.Off,
    NodeBridgeCuaPosture CuaPosture = NodeBridgeCuaPosture.Off,
    IReadOnlyList<NodeBridgeMcpServerInfo>? McpServers = null);

/// <summary>Live or recently-disconnected org-scoped LAN bridge node summary.</summary>
public sealed record LanBridgeDevice(
    Guid DeviceId,
    Guid OrgId,
    string Name,
    string Slug,
    bool Online,
    bool InGraceWindow,
    bool Paused = false,
    IReadOnlyList<NodeBridgeServiceInfo>? Services = null,
    IReadOnlyList<NodeBridgeMcpServerInfo>? McpServers = null,
    string? Os = null,
    string? Arch = null,
    string? ClientVersion = null,
    DateTimeOffset? ConnectedAt = null,
    DateTimeOffset? DisconnectedAt = null);

public sealed record LanBridgeCallRequest(
    Guid BridgeId,
    TurnContext Turn,
    string CallKey,
    string Tool,
    string ArgumentsJson,
    string? AgentName,
    int TimeoutSeconds,
    Guid? ParentSubagentRunId = null,
    int DelegationDepth = 0);

public sealed record NodeBridgeCallRequest(
    Guid DeviceId,
    TurnContext Turn,
    string CallKey,
    string Tool,
    string ArgumentsJson,
    string? AgentName,
    int TimeoutSeconds,
    Guid? ParentSubagentRunId = null,
    int DelegationDepth = 0,
    IReadOnlyList<string>? DangerWarnings = null);

public sealed record NodeBridgeStatusUpdate(
    string CallKey,
    string State,
    string? Summary = null,
    string? ApprovalId = null);

public sealed record NodeBridgeCallResult(
    bool Ok,
    string Content,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool Truncated = false,
    byte[]? BinaryData = null,
    string? BinaryMediaType = null);

public sealed record NodeWorkspaceCallRequest(
    Guid OrgId,
    Guid OwnerPersonId,
    Guid DeviceId,
    string WorkspaceKey,
    bool RequireDirectAllowed,
    string Tool,
    string ArgumentsJson,
    TurnContext? Turn = null,
    Guid? ParentSubagentRunId = null,
    int DelegationDepth = 0,
    Guid? ViewerPersonId = null,
    bool IsBackgroundProcessPoll = false,
    bool IsLifecycleCleanup = false);

public sealed record NodeWorkspaceCallResult(
    bool Ok,
    string PayloadJson,
    byte[]? BinaryBytes = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record NodeAcpPlanItemUpdate(string Content, string Status);

public sealed record NodeAcpPermissionOptionUpdate(string OptionId, string Name, string Kind);

public sealed record NodeAcpPermissionPromptUpdate(
    string PermissionId,
    string ToolTitle,
    string Kind,
    IReadOnlyList<NodeAcpPermissionOptionUpdate> Options);

/// <summary>Incremental ACP turn update forwarded from <c>NodeHub.ReportAcpEvent</c> to <c>RunExternalAgentTurnHandler</c>.</summary>
public sealed record NodeAcpTurnUpdate(
    string CallKey,
    int Seq,
    string Kind,
    string? Text = null,
    string? ToolCallId = null,
    string? ToolTitle = null,
    string? ToolStatus = null,
    IReadOnlyList<NodeAcpPlanItemUpdate>? Plan = null,
    NodeAcpPermissionPromptUpdate? Permission = null,
    bool? LocallyGranted = null,
    string? LocalMode = null);

/// <summary>Descriptor of a Meshstead platform tool exposed over a per-turn ephemeral loopback MCP server.</summary>
public sealed record NodeAcpLoopbackToolSpecInfo(
    string Name,
    string Description,
    string InputSchemaJson);

/// <summary>Inbound loopback MCP tool call dispatched from a paired node for an active ACP turn.</summary>
public sealed record NodeAcpLoopbackToolCall(
    string CallKey,
    string RequestId,
    string ToolName,
    string ArgumentsJson);

/// <summary>Outcome returned to the node for one loopback MCP tool call.</summary>
public sealed record NodeAcpLoopbackToolOutcome(
    bool Ok,
    string Content,
    bool IsError);

/// <summary>Request payload for invoking one bridged external ACP turn over <c>/hubs/node</c>.</summary>
public sealed record NodeAcpTurnRequest(
    Guid OrgId,
    Guid OwnerPersonId,
    Guid DeviceId,
    TurnContext Turn,
    string AgentSlug,
    string? ExistingSessionId,
    string PromptText,
    string? FallbackHistorySummary,
    string? BoundRootAlias,
    int BoundMode,
    string? WorktreeBranch,
    string? WorkspaceKey,
    bool AutoApproveAll,
    IReadOnlyList<NodeAcpLoopbackToolSpecInfo>? LoopbackTools = null,
    Func<NodeAcpLoopbackToolCall, CancellationToken, Task<NodeAcpLoopbackToolOutcome>>? OnLoopbackToolCall = null);

/// <summary>Terminal outcome of a bridged external ACP turn invocation.</summary>
public sealed record NodeAcpTurnResult(
    bool Ok,
    string? SessionId,
    string FinalText,
    string? StopReason,
    bool ReCreatedSession,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>Live chat status banner payload when a local <c>Ask</c> approval wait starts, resumes, or finishes.</summary>
public sealed record NodeApprovalBanner(
    Guid ThreadId,
    Guid TurnId,
    Guid RoomId,
    Guid OrgId,
    Guid PersonId,
    Guid DeviceId,
    string DeviceName,
    string CallKey,
    string Tool,
    string Summary,
    string State,
    string? ApprovalId = null);

/// <summary>
/// Direct SignalR notifier pushing live local-approval banners (<c>"Waiting for local approval on &lt;Device&gt;…"</c>)
/// exclusively to the private-room owner's active browser sessions.
/// </summary>
public interface INodeApprovalNotifier
{
    Task NotifyAsync(NodeApprovalBanner status, CancellationToken ct = default);
}

public sealed class NullNodeApprovalNotifier : INodeApprovalNotifier
{
    public static readonly NullNodeApprovalNotifier Instance = new();
    public Task NotifyAsync(NodeApprovalBanner status, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>
/// Seam between <c>Meshstead.Tools</c>/<c>Meshstead.Agent</c> and <c>Meshstead.Web</c>'s <c>NodeHub</c>,
/// keeping core/tools/agent free of SignalR and web-host dependencies.
/// </summary>
public interface INodeBridge
{
    /// <summary>
    /// Returns the person's currently online or reconnect-grace (<60s) paired devices for prompt offering
    /// and tool routing. Returns empty if personal devices are disabled for the org or no devices are connected.
    /// </summary>
    IReadOnlyList<NodeBridgeDevice> GetAvailableDevices(Guid orgId, Guid personId);

    /// <summary>
    /// Dispatches a single tool call to a paired device over <c>/hubs/node</c>.
    /// Re-verifies Wall-1 turn eligibility, device ownership, revocation, pause state, and org <c>AllowPersonalDevices</c> right before send.
    /// </summary>
    Task<NodeBridgeCallResult> InvokeAsync(
        NodeBridgeCallRequest request,
        Func<NodeBridgeStatusUpdate, Task>? onStatus,
        CancellationToken ct);

    /// <summary>Best-effort cancel signal for an in-flight call on a paired device.</summary>
    Task CancelAsync(Guid deviceId, string callKey, string reason, CancellationToken ct);

    /// <summary>Cancels all in-flight paired-device tool calls belonging to a stopped turn.</summary>
    Task CancelForTurnAsync(Guid turnId, string reason, CancellationToken ct);

    /// <summary>Cancels all in-flight tool calls currently running on a specific paired device (e.g. on pause).</summary>
    Task CancelForDeviceAsync(Guid deviceId, string reason, CancellationToken ct);

    /// <summary>Returns the organization's currently online or reconnect-grace org-scoped LAN bridges.</summary>
    IReadOnlyList<LanBridgeDevice> GetAvailableLanBridges(Guid orgId);

    /// <summary>Dispatches a single bridge tool call (<c>bridge_ha_*</c> or <c>bridge_mcp_*</c>) to an org-scoped LAN bridge.</summary>
    Task<NodeBridgeCallResult> InvokeLanBridgeAsync(
        LanBridgeCallRequest request,
        Func<NodeBridgeStatusUpdate, Task>? onStatus,
        CancellationToken ct);

    /// <summary>
    /// Dispatches a workspace tool call (<c>ws_*</c>) to a paired personal device over <c>/hubs/node</c>.
    /// Re-verifies Wall-1 org policy, ownership, device revocation/pause state, and the strictly enumerated caller context on every call.
    /// </summary>
    Task<NodeWorkspaceCallResult> InvokeWorkspaceAsync(
        NodeWorkspaceCallRequest request,
        CancellationToken ct) =>
        Task.FromResult(new NodeWorkspaceCallResult(
            Ok: false,
            PayloadJson: "",
            BinaryBytes: null,
            ErrorCode: "not_implemented",
            ErrorMessage: "Node workspace routing is not configured."));

    /// <summary>
    /// Dispatches a bridged external ACP agent turn (<c>acp_turn</c>) to a paired personal device over <c>/hubs/node</c>.
    /// Streams incremental updates via <paramref name="onEvent"/> until the turn finishes, fails, or is cancelled.
    /// </summary>
    Task<NodeAcpTurnResult> InvokeAcpTurnAsync(
        NodeAcpTurnRequest request,
        Func<NodeAcpTurnUpdate, CancellationToken, ValueTask> onEvent,
        CancellationToken ct) =>
        Task.FromResult(new NodeAcpTurnResult(
            Ok: false,
            SessionId: null,
            FinalText: "",
            StopReason: null,
            ReCreatedSession: false,
            ErrorCode: "not_implemented",
            ErrorMessage: "External ACP turn routing is not configured."));
}

/// <summary>Default no-op bridge used when no live SignalR host is registered (e.g. unit tests).</summary>
public sealed class NullNodeBridge : INodeBridge
{
    public static readonly NullNodeBridge Instance = new();

    public IReadOnlyList<NodeBridgeDevice> GetAvailableDevices(Guid orgId, Guid personId) => [];

    public Task<NodeBridgeCallResult> InvokeAsync(
        NodeBridgeCallRequest request,
        Func<NodeBridgeStatusUpdate, Task>? onStatus,
        CancellationToken ct) =>
        Task.FromResult(new NodeBridgeCallResult(
            Ok: false,
            Content: "",
            ErrorCode: "DeviceOffline",
            ErrorMessage: "No paired device is currently connected."));

    public Task CancelAsync(Guid deviceId, string callKey, string reason, CancellationToken ct) =>
        Task.CompletedTask;

    public Task CancelForTurnAsync(Guid turnId, string reason, CancellationToken ct) =>
        Task.CompletedTask;

    public Task CancelForDeviceAsync(Guid deviceId, string reason, CancellationToken ct) =>
        Task.CompletedTask;

    public IReadOnlyList<LanBridgeDevice> GetAvailableLanBridges(Guid orgId) => [];

    public Task<NodeBridgeCallResult> InvokeLanBridgeAsync(
        LanBridgeCallRequest request,
        Func<NodeBridgeStatusUpdate, Task>? onStatus,
        CancellationToken ct) =>
        Task.FromResult(new NodeBridgeCallResult(
            Ok: false,
            Content: "",
            ErrorCode: "BridgeOffline",
            ErrorMessage: "No LAN bridge is currently connected."));

    public Task<NodeWorkspaceCallResult> InvokeWorkspaceAsync(
        NodeWorkspaceCallRequest request,
        CancellationToken ct) =>
        Task.FromResult(new NodeWorkspaceCallResult(
            Ok: false,
            PayloadJson: "",
            BinaryBytes: null,
            ErrorCode: "device_offline",
            ErrorMessage: "No paired device is currently connected."));

    public Task<NodeAcpTurnResult> InvokeAcpTurnAsync(
        NodeAcpTurnRequest request,
        Func<NodeAcpTurnUpdate, CancellationToken, ValueTask> onEvent,
        CancellationToken ct) =>
        Task.FromResult(new NodeAcpTurnResult(
            Ok: false,
            SessionId: null,
            FinalText: "",
            StopReason: null,
            ReCreatedSession: false,
            ErrorCode: "device_offline",
            ErrorMessage: "No paired device is currently connected."));
}
