using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Devices;

/// <summary>Result of executing a single loopback Meshstead MCP platform tool during an external ACP turn.</summary>
public sealed record LoopbackMcpToolExecutionResult(
    bool Ok,
    string ScrubbedText,
    bool IsError,
    IReadOnlyList<TurnPartAdded>? Parts = null);

/// <summary>
/// Seam between <c>Meshstead.Agent</c>'s <c>RunExternalAgentTurnHandler</c> and <c>Meshstead.Tools</c>'s
/// <c>LoopbackMcpToolExecutor</c> (which enforces allowlist, budgets, approval gating, visibility, and Wall-3 scrubbing).
/// </summary>
public interface ILoopbackMcpToolExecutor
{
    IReadOnlyList<NodeAcpLoopbackToolSpecInfo> BuildToolSpecs(AgentDefinition agent, Organization org);

    Task<LoopbackMcpToolExecutionResult> ExecuteAsync(
        TurnContext ctx,
        AgentDefinition agent,
        Organization org,
        string toolName,
        string argumentsJson,
        int callCountSoFar,
        CancellationToken ct);
}
