using Meshstead.Orgs;

namespace Meshstead.Rooms;

/// <summary>Coarse display/handling category of a user-uploaded chat attachment.</summary>
public enum AttachmentKind
{
    Image,
    Audio,
    File,
}

/// <summary>
/// Lightweight immutable attachment metadata embedded on <see cref="MessagePosted"/> and <see cref="MessageRecord"/>.
/// Bytes live in <see cref="Artifacts.IArtifactFileStore"/> under <see cref="AttachmentId"/>.
/// </summary>
public sealed record MessageAttachment(
    string AttachmentId,
    string FileName,
    string MediaType,
    AttachmentKind Kind,
    long Size,
    string Sha256,
    string? FileExtension = null);

/// <summary>
/// A user-uploaded chat attachment stored in Marten. Created on upload with <see cref="MessageId"/> null (draft),
/// then claimed atomically (optimistic concurrency) when <see cref="MessagePosted"/> attaches it to a message.
/// </summary>
public sealed class ChatAttachment
{
    public string Id { get; set; } = "";
    public Guid ThreadId { get; set; }
    public Guid RoomId { get; set; }
    public Guid OrgId { get; set; }
    public Guid UploadedBy { get; set; }
    public Guid? MessageId { get; set; }
    public string FileName { get; set; } = "";
    public string? FileExtension { get; set; }
    public string MediaType { get; set; } = "";
    public AttachmentKind Kind { get; set; }
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public string Scope { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }

    public MessageAttachment ToMessageAttachment() =>
        new(Id, FileName, MediaType, Kind, Size, Sha256, FileExtension);

    public Visibility ToVisibility() => RecordVisibility.From(Scope);
}

/// <summary>
/// Authorization policy for user-uploaded chat attachments, aligned with <see cref="ApprovalAuthority"/> and
/// <see cref="VisibilityPolicy"/>: room membership, org/thread match, uploader ownership for drafts, and visibility for reads.
/// </summary>
public static class AttachmentAuthority
{
    /// <summary>Whether <paramref name="actor"/> may upload an attachment into <paramref name="room"/>.</summary>
    public static bool CanUpload(PersonId actor, Room room, OrgSnapshot org) =>
        !room.Gone
        && !room.Archived
        && room.OrgId == org.Id.Value
        && org.RoomMembers.TryGetValue(new RoomId(room.Id), out var members)
        && members.Contains(actor);

    /// <summary>
    /// Whether <paramref name="actor"/> may attach <paramref name="attachment"/> to a new message in <paramref name="thread"/>:
    /// they must be a current member of the thread's non-archived room, own the draft upload, and the upload must belong to
    /// the same thread and not yet be attached to any message.
    /// </summary>
    public static bool CanAttach(PersonId actor, ChatAttachment attachment, ConversationThread thread, Room room, OrgSnapshot org) =>
        !thread.Closed
        && thread.RoomId == room.Id
        && CanUpload(actor, room, org)
        && attachment.ThreadId == thread.Id
        && attachment.RoomId == room.Id
        && attachment.OrgId == org.Id.Value
        && attachment.UploadedBy == actor.Value
        && attachment.MessageId is null;

    /// <summary>
    /// Whether <paramref name="viewer"/> may read/download <paramref name="attachment"/> in <paramref name="thread"/>:
    /// they must be a current member of the room, the attachment must belong to the thread, and either it is posted and passes
    /// <see cref="VisibilityPolicy.CanSee"/> or it is an unposted draft belonging to <paramref name="viewer"/>.
    /// </summary>
    public static bool CanRead(PersonId viewer, ChatAttachment attachment, ConversationThread thread, Room room, OrgSnapshot org)
    {
        if (thread.Closed || thread.RoomId != room.Id || room.Gone || room.OrgId != org.Id.Value)
            return false;
        if (!org.RoomMembers.TryGetValue(new RoomId(room.Id), out var members) || !members.Contains(viewer))
            return false;
        if (attachment.ThreadId != thread.Id || attachment.OrgId != org.Id.Value)
            return false;
        if (attachment.MessageId is null)
            return attachment.UploadedBy == viewer.Value;
        return VisibilityPolicy.CanSee(viewer, attachment.ToVisibility(), org);
    }

    /// <summary>
    /// Whether <paramref name="actor"/> may delete an unposted draft <paramref name="attachment"/>: only its uploader
    /// while still in the non-archived room and before it has been attached to a message.
    /// </summary>
    public static bool CanDeleteDraft(PersonId actor, ChatAttachment attachment, ConversationThread thread, Room room, OrgSnapshot org) =>
        CanAttach(actor, attachment, thread, room, org);
}
