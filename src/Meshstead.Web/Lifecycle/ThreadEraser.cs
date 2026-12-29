using Marten;
using Marten.Patching;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Channels;
using Meshstead.Egress;
using Meshstead.Memories;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Vault;

namespace Meshstead.Web.Lifecycle;

/// <summary>What an erase removed that something outside the database still holds: the turns, their checkpoints in the sandbox, and any learned memories to forget externally.</summary>
public sealed record ErasedThread(List<Guid> TurnIds, IReadOnlyList<CheckpointFile> Checkpoints, IReadOnlyList<LearnedMemory>? ErasedLearned = null);

/// <summary>
/// Erases a chat from the database: its stream and every document projected from it or written for it. Marten's tombstone
/// removes the stream and its events but leaves projected documents in place, so each is deleted here, in the same unit of
/// work. It only deletes: the turn ids come from <see cref="TurnRecord"/>, the checkpoints from
/// <see cref="CheckpointStore.FilesOfThreadAsync"/>, and no ruled document is queried. Safe to run again: a missing stream or
/// document is no change. Left alone: <see cref="ProviderCallRecord"/> (ids and counts, so usage still adds up) and standing
/// approvals (the person's settings).
/// </summary>
public sealed class ThreadEraser(CheckpointStore checkpoints)
{
    /// <summary>
    /// Stages the erase in <paramref name="session"/> (the caller commits it) and returns what the caller still has to tell
    /// the sandbox about. The checkpoints are read first, while their records are still there.
    /// </summary>
    public async Task<ErasedThread> EraseAsync(IDocumentSession session, Guid threadId, CancellationToken ct, bool collectExternalMemories = false)
    {
        var files = await checkpoints.FilesOfThreadAsync(threadId, ct);
        var turns = (await session.Query<TurnRecord>().Where(t => t.ThreadId == threadId).Select(t => t.Id).ToListAsync(ct)).ToList();
        var subagentRuns = await ThreadActivityReader.RunIdsOfThreadAsync(session, threadId, ct);
        turns.AddRange(subagentRuns);
        var erasedLearned = collectExternalMemories
            ? await LearnedStore.ListForThreadEraseAsync(session, threadId, ct)
            : [];

        session.Events.TombstoneStream(threadId);
        session.DeleteWhere<MessageRecord>(m => m.ThreadId == threadId);
        session.DeleteWhere<TurnRecord>(t => t.ThreadId == threadId);
        session.DeleteWhere<TurnLeaseRecord>(l => l.ThreadId == threadId);
        session.DeleteWhere<TurnStepRecord>(s => s.ThreadId == threadId);
        session.DeleteWhere<ThreadSummaryRecord>(s => s.ThreadId == threadId);
        session.DeleteWhere<SubagentStepRecord>(s => s.ParentThreadId == threadId);
        session.DeleteWhere<SubagentRun>(r => r.ParentThreadId == threadId);
        session.DeleteWhere<ChatArtifact>(a => a.ThreadId == threadId);
        session.DeleteWhere<ChatAttachment>(a => a.ThreadId == threadId);
        session.DeleteWhere<HiddenThread>(h => h.ThreadId == threadId);
        session.DeleteWhere<ThreadReadCursor>(c => c.ThreadId == threadId);
        session.DeleteWhere<ThreadNotificationPref>(p => p.ThreadId == threadId);
        // The checkpoints and their baselines go as one statement: the ids are read from the rows the delete removes.
        checkpoints.DeleteCheckpointsOfThread(session, threadId);
        session.DeleteWhere<NetworkUse>(n => n.ThreadId == threadId);
        session.DeleteWhere<Meshstead.Delivery.Delivery>(d => d.ThreadId == threadId);
        session.DeleteWhere<BackgroundProcessWatch>(w => w.ThreadId == threadId);
        session.DeleteWhere<EgressApprovalRequest>(r => r.ThreadId == threadId);
        session.DeleteWhere<WorkspaceEgressGrant>(g => g.ThreadId == threadId);
        ExternalAgentSessionStore.EraseThread(session, threadId);
        session.DeleteWhere<ChannelMessageLink>(l => l.ThreadId == threadId);
        session.DeleteWhere<ChannelApprovalAction>(a => a.ThreadId == threadId);
        session.Patch<ChannelTopicLink>(t => t.ActiveThreadId == threadId)
            .Delete(t => t.ActiveThreadId!);
        SkillStore.ForgetThread(session, threadId);
        LearnedStore.EraseThread(session, threadId);
        VaultRequestStore.EraseThread(session, threadId);
        Meshstead.Tools.Admin.AdminConfigRequestStore.EraseThread(session, threadId);
        Meshstead.MailCalendar.MailCalConfigRequestStore.EraseThread(session, threadId);
        session.DeleteWhere<ToolRun>(r => r.ThreadId == threadId);
        session.DeleteWhere<Artifact>(a => a.ThreadId == threadId);
        DeleteTurnKeyed(session, turns);
        session.Delete<ConversationThread>(threadId);
        return new ErasedThread(turns, files, erasedLearned);
    }

    /// <summary>
    /// Legacy fallback for documents keyed <c>"{turnId:N}:{callId}"</c> (<see cref="ToolRun.IdFor"/>) written before
    /// <c>ThreadId</c> was indexed on <see cref="ToolRun"/> and <see cref="Artifact"/> (or job check outputs without a thread id).
    /// </summary>
    public static void DeleteTurnKeyed(IDocumentSession session, IEnumerable<Guid> turns)
    {
        foreach (var turn in turns)
        {
            var prefix = $"{turn:N}:";
            session.DeleteWhere<ToolRun>(r => r.ThreadId == null && r.Id.StartsWith(prefix));
            session.DeleteWhere<Artifact>(a => a.ThreadId == null && a.Id.StartsWith(prefix));
        }
    }
}
