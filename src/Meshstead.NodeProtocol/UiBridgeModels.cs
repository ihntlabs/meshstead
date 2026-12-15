using System.Text.Json.Serialization;

namespace Meshstead.NodeProtocol;

public sealed record McpDoctorCheck(
    string Name,
    bool Ok,
    string Detail);

/// <summary>
/// Newline-delimited JSON (NDJSON) command sent over <c>stdin</c> by a desktop companion UI
/// to <c>meshstead-node run --ui-bridge</c>.
/// </summary>
public sealed record UiBridgeCommand(
    string Type,
    string? RequestId = null,
    string? ServerUrl = null,
    string? Code = null,
    string? DeviceName = null,
    NodePolicyConfig? Policy = null,
    string? ApprovalId = null,
    NodeApprovalDecision? Decision = null,
    int? LeaseMinutes = null,
    string? Slug = null,
    string? PresetId = null,
    LocalMcpServerConfig? McpServer = null);

/// <summary>
/// Newline-delimited JSON (NDJSON) event emitted on <c>stdout</c> by <c>meshstead-node run --ui-bridge</c>.
/// </summary>
public sealed record UiBridgeEvent(
    string Type,
    string? RequestId = null,
    bool? Ok = null,
    string? Message = null,
    NodeDaemonStatus? Status = null,
    string? Version = null,
    string? TokenStorage = null,
    bool? CuaDriverInstalled = null,
    string? CuaDriverPath = null,
    NodePolicyConfig? Policy = null,
    NodeApprovalPrompt? Approval = null,
    string? ApprovalId = null,
    NodeApprovalDecision? Decision = null,
    IReadOnlyList<string>? DoctorTools = null,
    IReadOnlyList<LocalMcpPreset>? McpPresets = null,
    IReadOnlyList<NodeAdvertisedMcpServer>? McpServers = null,
    IReadOnlyList<McpDoctorCheck>? DoctorChecks = null,
    string? Slug = null);
