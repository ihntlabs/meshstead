using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Lifecycle;

/// <summary>
/// What a delete would lose, as the delete dialog says it. <see cref="Workspace"/> is <c>known</c>; <c>tooLarge</c> (known, and over the most
/// a zip is made of); <c>unknown</c> (the sandbox is down or older, or its count was cut); or <c>hidden</c> (the viewer may not read the
/// workspace, or the workspace was not asked about). The workspace's counts are null unless it is <c>known</c> or <c>tooLarge</c>.
/// Shared files are the ones this viewer may see, never every file of the chat.
/// </summary>
public sealed record LossView(int Chats, int SharedFiles, long SharedBytes, string Workspace, long? WorkspaceFiles, long? WorkspaceBytes,
    int BackupDays, bool OffBoxCopy)
{
    public const string Known = "known";
    public const string TooLarge = "tooLarge";
    public const string Unknown = "unknown";
    public const string Hidden = "hidden";
}

/// <summary>
/// What the loss and download routes share: which chats and which workspace a request is about, and the counts. Every file is
/// listed through <see cref="ChatArtifactStore.ListForViewerAsync"/> and the workspace is measured only when
/// <see cref="Workspaces.ViewerMayReadAsync"/> allows it, so a count says nothing the viewer could not read.
/// </summary>
internal static class LossCounts
{
    /// <summary>The room's open chats in the order they were started. A closed chat is being deleted and is gone to everyone.</summary>
    public static async Task<IReadOnlyList<ConversationThread>> ChatsOfAsync(IQuerySession query, Guid roomId, CancellationToken ct) =>
        await query.Query<ConversationThread>()
            .Where(t => t.RoomId == roomId && t.ClosedAt == null)
            .OrderBy(t => t.StartedAt).ThenBy(t => t.Id)
            .ToListAsync(ct);

    /// <summary>
    /// The workspace one chat of <paramref name="room"/> was asked about: the room's own only when it is private and the
    /// request asked for it (<paramref name="workspace"/>), and null otherwise (a shared room's workspace goes with the room, not with one chat).
    /// </summary>
    public static Workspace? ChatWorkspaceOf(Room room, bool workspace) =>
        workspace && room.Kind == RoomKind.Private ? WorkspaceOf(room) : null;

    /// <summary>The workspace a room's chats run in, or null when a private room names none (<see cref="Workspaces.TryOfRoom"/>).</summary>
    public static Workspace? WorkspaceOf(Room room) =>
        Workspaces.TryOfRoom(room.Id, room.Kind == RoomKind.Shared, room.People, room.Agents);

    public static async Task<LossView> ReadAsync(IReadOnlyList<ConversationThread> chats, Workspace? workspace, PersonId viewer, OrgSnapshot org,
        IQuerySession query, ChatArtifactStore artifacts, ISandboxClient sandbox, BackupSettings backup, ILogger logger, CancellationToken ct)
    {
        var files = 0;
        long bytes = 0;
        foreach (var chat in chats)
        {
            var listed = await artifacts.ListForViewerAsync(chat.Id, viewer, org, ct);
            files += listed.Count;
            bytes += listed.Sum(a => a.Size);
        }

        var (state, usage) = await MeasureAsync(workspace, viewer, org, query, sandbox, logger, ct);
        var counted = state is LossView.Known or LossView.TooLarge;
        return new LossView(chats.Count, files, bytes, state, counted ? usage!.Files : null, counted ? usage!.Bytes : null, backup.Days, backup.OffBox);
    }

    private static async Task<(string State, WorkspaceUsage? Usage)> MeasureAsync(Workspace? workspace, PersonId viewer, OrgSnapshot org,
        IQuerySession query, ISandboxClient sandbox, ILogger logger, CancellationToken ct)
    {
        if (workspace is null || !await Workspaces.ViewerMayReadAsync(workspace, viewer, org, query, ct, logger)) return (LossView.Hidden, null);
        try
        {
            var usage = await sandbox.UsageAsync(workspace.Key, ct);
            if (usage.Cut) return (LossView.Unknown, null);
            return (usage.Bytes > SandboxLimits.MaxZipBytes ? LossView.TooLarge : LossView.Known, usage);
        }
        catch (SandboxUnavailableException)
        {
            // Down, or from before the usage route: the dialog says it can't tell, and the delete is still the person's to make.
            return (LossView.Unknown, null);
        }
    }
}
