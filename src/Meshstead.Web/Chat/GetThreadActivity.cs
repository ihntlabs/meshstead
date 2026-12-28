using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record SubagentCallSummaryView(
    string CallId,
    string Tool,
    ToolOutcome Outcome,
    bool Withheld,
    Guid? SpawnedChildRunId);

public sealed record SubagentStepSummaryView(
    int Step,
    DateTimeOffset At,
    IReadOnlyList<SubagentCallSummaryView> Calls);

public sealed record SubagentGitStatusView(
    string Branch,
    string BaseBranch,
    string WorktreePath,
    int CommitsAhead,
    int DirtyFiles,
    string? PrUrl,
    int? PrNumber,
    DateTimeOffset UpdatedAt)
{
    public static SubagentGitStatusView From(SubagentGitStatus g) => new(
        g.Branch,
        g.BaseBranch,
        g.WorktreePath,
        g.CommitsAhead,
        g.DirtyFiles,
        g.PrUrl,
        g.PrNumber,
        g.UpdatedAt);
}

public sealed record SubagentRunView(
    Guid Id,
    Guid ParentTurnId,
    Guid? ParentSubagentRunId,
    string ParentAgentId,
    string ParentAgentName,
    string TargetAgentId,
    string TargetAgentName,
    SubagentStatus Status,
    int Depth,
    int MaxDepth,
    int Step,
    int MaxSteps,
    string TaskSummary,
    IReadOnlyList<string> AllowedTools,
    string? ResultSummary,
    string? FailureReason,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    bool CanResume,
    int ResumeCount,
    bool HasPendingCheckpoint,
    DateTimeOffset? LastCheckpointAt,
    DateTimeOffset? NextRetryAt,
    string? RetryReason,
    IReadOnlyList<SubagentStepSummaryView> Steps,
    SubagentGitStatusView? Git = null)
{
    public static SubagentRunView From(SubagentRun r, IReadOnlyList<SubagentStepRecord> steps, AuthorNames names) => new(
        r.Id,
        r.ParentTurnId,
        r.ParentSubagentRunId,
        r.ParentAgentId,
        names.Agent(r.ParentAgentId),
        r.TargetAgentId,
        names.Agent(r.TargetAgentId),
        r.Status,
        r.Depth,
        r.MaxDepth,
        r.Step,
        r.MaxSteps,
        Truncate(r.TaskPrompt, 240) ?? "",
        r.AllowedTools,
        Truncate(r.ResultSummary, 500),
        Truncate(r.FailureReason, 500),
        r.InputTokens,
        r.OutputTokens,
        r.CachedInputTokens,
        r.CreatedAt,
        r.StartedAt,
        r.CompletedAt,
        r.CanResume,
        r.ResumeCount,
        r.PendingStep is not null,
        r.LastCheckpointAt,
        r.NextRetryAt,
        Truncate(r.RetryReason, 200),
        [.. steps.OrderBy(s => s.Step).Select(s => new SubagentStepSummaryView(
            s.Step,
            s.At,
            [.. s.Calls.Select(c => new SubagentCallSummaryView(c.CallId, c.Tool, c.Outcome, c.Withheld, c.SpawnedChildRunId))]))],
        r.Git is { } g ? SubagentGitStatusView.From(g) : null);

    private static string? Truncate(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + "…";
    }
}

public sealed record BackgroundProcessWatchView(
    string ProcessId,
    string? Name,
    string CommandSummary,
    string AgentId,
    string AgentName,
    string Status,
    int? ExitCode,
    int PollCount,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt)
{
    public static BackgroundProcessWatchView From(BackgroundProcessWatch w, AuthorNames names) => new(
        w.ProcessId,
        w.Name,
        w.CommandSummary,
        w.AgentId,
        names.Agent(w.AgentId),
        w.Status,
        w.ExitCode,
        w.PollCount,
        w.StartedAt,
        w.CompletedAt);
}

public sealed record ThreadActivityView(
    Guid ThreadId,
    IReadOnlyList<SubagentRunView> SubagentRuns,
    IReadOnlyList<BackgroundProcessWatchView> Processes);

public static class GetThreadActivityEndpoint
{
    /// <summary>
    /// Strict room-membership gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): refuses outsiders, closed threads,
    /// and cross-org callers with 404 before reading any activity documents.
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    [WolverineGet("/api/threads/{threadId}/activity")]
    public static async Task<ThreadActivityView> Get(
        [NotBody] ConversationThread thread,
        [NotBody] Room room,
        [NotBody] Person caller,
        ThreadActivityReader reader,
        IQuerySession session,
        CancellationToken ct)
    {
        var snapshot = await reader.ReadAsync(thread.OrgId, room.Id, thread.Id, ThreadActivityReader.DefaultRecentLimit, ct);
        var names = await AuthorNames.LoadAsync(session, thread.OrgId, ct);
        return new ThreadActivityView(
            thread.Id,
            [.. snapshot.SubagentRuns.Select(r => SubagentRunView.From(r, snapshot.SubagentSteps.GetValueOrDefault(r.Id) ?? [], names))],
            [.. snapshot.Processes.Select(w => BackgroundProcessWatchView.From(w, names))]);
    }
}
