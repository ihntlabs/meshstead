using Meshstead.Tools;

namespace Meshstead.Artifacts;

/// <summary>
/// Hydrated full text of a previously offloaded or archived tool output, scoped and authorized for a <see cref="TurnContext"/>.
/// </summary>
public sealed record HydratedToolOutput(string Id, string Text, int Length, bool Cut);

/// <summary>
/// One tool output to archive during zero-LLM pruning or thread compaction so it can be recalled later via
/// <c>artifact_read</c>.
/// </summary>
public sealed record ArchivedToolOutput(
    string Id,
    Guid OrgId,
    string Name,
    string Scope,
    string Text,
    Guid CreatedInTurn,
    DateTimeOffset CreatedAt,
    Guid? ThreadId = null)
{
    /// <summary>Matches <c>ToolRun.IdFor</c> (<c>"{turnId:N}:{callId}"</c>).</summary>
    public static string IdFor(Guid turnId, string callId) => $"{turnId:N}:{callId}";
}

/// <summary>
/// Batch-archives and batch-hydrates offloaded, pruned, or compacted tool outputs via the artifact store
/// without coupling <c>Meshstead.Agent</c> to <c>Meshstead.Tools</c>.
/// </summary>
public interface IToolOutputArchiver
{
    Task EnsureArchivedBatchAsync(IReadOnlyList<ArchivedToolOutput> outputs, CancellationToken ct);

    Task<IReadOnlyDictionary<string, HydratedToolOutput>> ReadBatchForAsync(
        IReadOnlyCollection<string> ids,
        TurnContext ctx,
        CancellationToken ct);
}
