using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// Hourly (the <see cref="ScheduleName"/> recurring schedule): find threads with unclaimed draft <c>ChatAttachment</c>
/// records (<c>MessageId == null</c>) older than <see cref="Retention"/> and fan out per-thread reaping.
/// </summary>
[MessageIdentity("meshstead.chat.sweep-orphaned-draft-attachments.v1")]
public sealed record SweepOrphanedDraftAttachments(DateTimeOffset Occurrence)
{
    public const string ScheduleName = "sweep-orphaned-draft-attachments";
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);
}

/// <summary>
/// Reap unclaimed draft <c>ChatAttachment</c> records in <paramref name="ThreadId"/> created at or before
/// <paramref name="Cutoff"/> under the thread stream's exclusive lock, then cascade blob deletion.
/// </summary>
[MessageIdentity("meshstead.chat.reap-orphaned-draft-attachments.v1")]
public sealed record ReapOrphanedDraftAttachmentsForThread(Guid ThreadId, DateTimeOffset Cutoff);

/// <summary>
/// Delete the stored bytes for an orphaned draft attachment after its Marten record has been committed as deleted.
/// </summary>
[MessageIdentity("meshstead.chat.delete-attachment-blob.v1")]
public sealed record DeleteAttachmentBlob(Guid ThreadId, string AttachmentId);
