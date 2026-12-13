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

    /// <summary>
    /// Reads workspace-root instruction files plus any nested instruction files in ancestor directories of
    /// <paramref name="touchedPaths"/>. Defaults to <see cref="ReadAsync(TurnContext, CancellationToken)"/>.
    /// </summary>
    Task<IReadOnlyList<WorkspaceInstructionFile>> ReadAsync(
        TurnContext ctx,
        IReadOnlyCollection<string>? touchedPaths,
        CancellationToken ct) => ReadAsync(ctx, ct);
}

public sealed class NoWorkspaceInstructionReader : IWorkspaceInstructionReader
{
    public Task<IReadOnlyList<WorkspaceInstructionFile>> ReadAsync(TurnContext ctx, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WorkspaceInstructionFile>>([]);
}
