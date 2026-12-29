using Meshstead.Tools;

namespace Meshstead.Subagents;

/// <summary>Request passed from the subagent step loop (<c>Meshstead.Agent</c>) into <c>Meshstead.Tools</c>.</summary>
public sealed record SubagentToolRequest(
    Guid SubagentRunId,
    int Step,
    int DelegationDepth,
    IReadOnlyCollection<string> AllowedTools,
    ToolCall Call,
    TurnContext Context,
    int? MaxResultChars);

/// <summary>Outcome of a single tool call executed inside an isolated subagent step.</summary>
public sealed record SubagentToolExecutionResult(
    ToolOutcome Outcome,
    string Content,
    string Scope,
    bool Truncated,
    Guid? SpawnedChildRunId = null,
    bool Withheld = false,
    string? ContentId = null,
    int? ContentLength = null,
    int? CutAtChars = null);

/// <summary>
/// Executes tool calls on behalf of an isolated subagent run, enforcing toolset intersection,
/// secret scrubbing, and unattended approval policy (never blocking on interactive approval cards).
/// </summary>
public interface ISubagentToolRunner
{
    Task<SubagentToolExecutionResult> ExecuteAsync(SubagentToolRequest request, CancellationToken ct);
}
