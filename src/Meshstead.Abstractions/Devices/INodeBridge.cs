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
    DateTimeOffset? DisconnectedAt = null);

public sealed record NodeBridgeCallRequest(
    Guid DeviceId,
    TurnContext Turn,
    string CallKey,
    string Tool,
    string ArgumentsJson,
    string? AgentName,
    int TimeoutSeconds,
    Guid? ParentSubagentRunId = null,
    int DelegationDepth = 0);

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
    bool Truncated = false);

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
    /// Re-verifies Wall-1 turn eligibility, device ownership, revocation, and org <c>AllowPersonalDevices</c> right before send.
    /// </summary>
    Task<NodeBridgeCallResult> InvokeAsync(
        NodeBridgeCallRequest request,
        Func<NodeBridgeStatusUpdate, Task>? onStatus,
        CancellationToken ct);

    /// <summary>Best-effort cancel signal for an in-flight call on a paired device.</summary>
    Task CancelAsync(Guid deviceId, string callKey, string reason, CancellationToken ct);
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
}
