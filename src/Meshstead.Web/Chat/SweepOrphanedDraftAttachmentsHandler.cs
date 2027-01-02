using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Rooms;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Chat;

/// <summary>
/// Scans for threads with unclaimed draft <see cref="ChatAttachment"/> records older than
/// <see cref="SweepOrphanedDraftAttachments.Retention"/> and fans out per-thread reaping.
/// </summary>
public static class SweepOrphanedDraftAttachmentsHandler
{
    public static async Task<OutgoingMessages> HandleAsync(
        SweepOrphanedDraftAttachments m,
        IDocumentSession session,
        IArtifactFileStore files,
        CancellationToken ct)
    {
        var cutoff = m.Occurrence - SweepOrphanedDraftAttachments.Retention;
        var threadIds = await session.Query<ChatAttachment>()
            .Where(a => a.MessageId == null && a.CreatedAt <= cutoff)
            .Select(a => a.ThreadId)
            .Distinct()
            .Take(200)
            .ToListAsync(ct);

        var outgoing = new OutgoingMessages();
        foreach (var threadId in threadIds)
            outgoing.Add(new ReapOrphanedDraftAttachmentsForThread(threadId, cutoff));

        // Self-heal blob folders left behind when a branch commit failed or rolled back after pre-lock cloning.
        var candidateThreads = await files.ListOrphanCandidateThreadsAsync(cutoff, ct);
        if (candidateThreads.Count > 0)
        {
            var existingIds = (await session.LoadManyAsync<ConversationThread>(ct, candidateThreads))
                .Select(t => t.Id)
                .ToHashSet();
            foreach (var candidateId in candidateThreads.Distinct())
            {
                if (!existingIds.Contains(candidateId))
                    outgoing.Add(new DeleteOrphanThreadBlobs(candidateId));
            }
        }

        return outgoing;
    }
}

/// <summary>
/// Reaps unclaimed draft <see cref="ChatAttachment"/> records for one thread under its exclusive stream lock,
/// then cascades blob deletion.
/// </summary>
public static class ReapOrphanedDraftAttachmentsForThreadHandler
{
    public static async Task<OutgoingMessages> HandleAsync(ReapOrphanedDraftAttachmentsForThread m, IDocumentSession session, CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(m.ThreadId, ct);
        // ThreadEraser already cleans up closed/erased threads.
        if (stream.Aggregate is not { Closed: false })
            return [];

        var expired = await session.Query<ChatAttachment>()
            .Where(a => a.ThreadId == m.ThreadId && a.MessageId == null && a.CreatedAt <= m.Cutoff)
            .Take(200)
            .ToListAsync(ct);

        var outgoing = new OutgoingMessages();
        foreach (var att in expired)
        {
            session.Delete(att);
            outgoing.Add(new DeleteAttachmentBlob(m.ThreadId, att.Id));
        }
        return outgoing;
    }
}

/// <summary>
/// Deletes the stored bytes for an orphaned draft attachment after its Marten document deletion commits.
/// </summary>
public static class DeleteAttachmentBlobHandler
{
    public static readonly TimeSpan[] Retries =
        [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    public static void Configure(HandlerChain chain) =>
        chain.OnException<IOException>().Or<UnauthorizedAccessException>().ScheduleRetry(Retries);

    public static async Task HandleAsync(DeleteAttachmentBlob m, IArtifactFileStore files, ILogger<DeleteAttachmentBlob> logger)
    {
        await files.DeleteAsync(m.ThreadId, m.AttachmentId);
        logger.LogDebug("Deleted attachment blob {AttachmentId} in thread {ThreadId}", m.AttachmentId, m.ThreadId);
    }
}
