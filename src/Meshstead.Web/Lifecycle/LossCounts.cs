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
    /// The workspaces one chat of <paramref name="room"/> was asked about: the room's own only when it is private and the
    /// request asked for it (<paramref name="workspace"/>), and null otherwise (a shared room's workspaces go with the room, not with one chat).
    /// </summary>
    public static IReadOnlyList<Workspace>? ChatWorkspacesOf(Room room, bool workspace) =>
        workspace && room.Kind == RoomKind.Private ? WorkspacesOf(room) : null;

    /// <summary>The workspaces a room's chats run in, or null when a private room names none.</summary>
    public static IReadOnlyList<Workspace>? WorkspacesOf(Room room) =>
        room.Kind == RoomKind.Shared
            ? Workspaces.AllOfRoom(room.Id, shared: true, room.People, room.Agents)
            : Workspaces.TryOfPrivateRoom(room.People, room.Agents) is { } w ? [w] : null;

    public static async Task<LossView> ReadAsync(IReadOnlyList<ConversationThread> chats, IReadOnlyList<Workspace>? workspaces, PersonId viewer, OrgSnapshot org,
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

        var (state, usage) = await MeasureAsync(workspaces, viewer, org, sandbox, ct);
        var counted = state is LossView.Known or LossView.TooLarge;
        return new LossView(chats.Count, files, bytes, state, counted ? usage!.Files : null, counted ? usage!.Bytes : null, backup.Days, backup.OffBox);
    }

    private static async Task<(string State, WorkspaceUsage? Usage)> MeasureAsync(IReadOnlyList<Workspace>? workspaces, PersonId viewer, OrgSnapshot org,
        ISandboxClient sandbox, CancellationToken ct)
    {
        if (workspaces is null) return (LossView.Hidden, null);
        if (workspaces.Count == 0) return (LossView.Known, new WorkspaceUsage(0, 0, false));
        var readable = workspaces.Where(w => Workspaces.ViewerMayRead(w, viewer, org)).ToList();
        if (readable.Count == 0) return (LossView.Hidden, null);

        long totalFiles = 0;
        long totalBytes = 0;
        var tooLarge = false;
        try
        {
            foreach (var workspace in readable)
            {
                var usage = await sandbox.UsageAsync(workspace.Key, ct);
                if (usage.Cut) return (LossView.Unknown, null);
                totalFiles += usage.Files;
                totalBytes += usage.Bytes;
                tooLarge |= usage.Bytes > SandboxLimits.MaxZipBytes;
            }
            return (tooLarge || totalBytes > SandboxLimits.MaxZipBytes ? LossView.TooLarge : LossView.Known, new WorkspaceUsage(totalFiles, totalBytes, false));
        }
        catch (SandboxUnavailableException)
        {
            // Down, or from before the usage route: the dialog says it can't tell, and the delete is still the person's to make.
            return (LossView.Unknown, null);
        }
    }
}
