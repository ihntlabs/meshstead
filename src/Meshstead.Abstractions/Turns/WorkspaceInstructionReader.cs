namespace Meshstead.Turns;

/// <summary>One instruction file discovered in the agent's workspace (such as <c>AGENTS.md</c>).</summary>
public sealed record WorkspaceInstructionFile(string FileName, string Content, bool Truncated);

/// <summary>
/// Reads workspace instruction files (<c>.meshstead.md</c>, <c>AGENTS.md</c>, <c>CLAUDE.md</c>) for a turn,
/// applying size and truncation bounds.
/// </summary>
public interface IWorkspaceInstructionReader
{
    Task<IReadOnlyList<WorkspaceInstructionFile>> ReadAsync(TurnContext ctx, CancellationToken ct);
}

public sealed class NoWorkspaceInstructionReader : IWorkspaceInstructionReader
{
    public Task<IReadOnlyList<WorkspaceInstructionFile>> ReadAsync(TurnContext ctx, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WorkspaceInstructionFile>>([]);
}
