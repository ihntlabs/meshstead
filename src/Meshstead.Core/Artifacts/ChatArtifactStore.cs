using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Artifacts;

/// <summary>
/// The one place <see cref="ChatArtifact"/> is read. A viewer gets a file only when all of these hold, against the org as
/// it is now: the thread is in that org and the viewer is in its room; the file is in that thread; and
/// <see cref="CanSee(PersonId, Visibility, bool, OrgSnapshot)"/> lets them see it. The room check is the store's own: <c>CanSee</c> alone lets a
/// room-scoped record through to anyone it is shared with, and a person-scoped one through to its owner after they leave.
/// A missing id, an id from another thread, a thread they are not in, one they may not see and text that is not an id
/// all answer null (or nothing in a list), and are never told apart: the id is not a capability. The HTTP routes check the
/// viewer's thread too (defence in depth); this check does not rely on them. Registered scoped.
/// </summary>
public sealed class ChatArtifactStore(IQuerySession session)
{
    /// <summary>The file, or null unless <paramref name="id"/> is an artifact id, it is in <paramref name="threadId"/> and the viewer may see it.</summary>
    public async Task<ChatArtifact?> ForViewerAsync(Guid threadId, string id, PersonId viewer, OrgSnapshot org, CancellationToken ct)
    {
        if (!ArtifactIds.IsValid(id) || !await InThreadRoomAsync(threadId, viewer, org, ct)) return null;
        var artifact = await session.LoadAsync<ChatArtifact>(id, ct);
        return artifact is not null && artifact.ThreadId == threadId && CanSee(viewer, artifact, org)
            ? artifact
            : null;
    }

    /// <summary>The thread's files the viewer may see, in the chat's order (oldest first).</summary>
    public async Task<IReadOnlyList<ChatArtifact>> ListForViewerAsync(Guid threadId, PersonId viewer, OrgSnapshot org, CancellationToken ct)
    {
        if (!await InThreadRoomAsync(threadId, viewer, org, ct)) return [];
        var all = await session.Query<ChatArtifact>().Where(a => a.ThreadId == threadId).OrderBy(a => a.Seq).ToListAsync(ct);
        return [.. all.Where(a => CanSee(viewer, a, org))];
    }

    /// <summary>
    /// What the limits count, whoever may see the files: how many the turn has shared, and the bytes of every file in the
    /// thread.
    /// </summary>
    public async Task<(int FilesThisTurn, long ThreadBytes)> UsageAsync(Guid threadId, Guid turnId, CancellationToken ct)
    {
        var files = await session.Query<ChatArtifact>().Where(a => a.ThreadId == threadId).Select(a => new { a.TurnId, a.Size }).ToListAsync(ct);
        return (files.Count(a => a.TurnId == turnId), files.Sum(a => a.Size));
    }

    /// <summary>
    /// Which of <paramref name="ids"/> already name a file, in any thread: a server-side check for the tools and the agent
    /// module, never a viewer's read, so it answers nothing about the file but that it exists. Thread-agnostic because an
    /// id names one file everywhere (it is the record's id, and a second part with it projects nothing): an id taken in
    /// another thread can't become a file here either. Text that is not an id is never claimed.
    /// </summary>
    public async Task<IReadOnlySet<string>> ClaimedAsync(IEnumerable<string?> ids, CancellationToken ct)
    {
        var valid = ids.Where(ArtifactIds.IsValid).Select(i => i!).Distinct(StringComparer.Ordinal).ToArray();
        if (valid.Length == 0) return new HashSet<string>(StringComparer.Ordinal);
        var found = await session.Query<ChatArtifact>().Where(a => a.Id.IsOneOf(valid)).Select(a => a.Id).ToListAsync(ct);
        return found.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The thread exists, is in <paramref name="org"/>, and the viewer is in its room now.</summary>
    private async Task<bool> InThreadRoomAsync(Guid threadId, PersonId viewer, OrgSnapshot org, CancellationToken ct)
    {
        var thread = await session.LoadAsync<ConversationThread>(threadId, ct);
        return thread is not null
            && thread.OrgId == org.Id.Value
            && org.RoomMembers.TryGetValue(new RoomId(thread.RoomId), out var members)
            && members.Contains(viewer);
    }

    /// <summary>
    /// Whether <paramref name="viewer"/> may see a part with <paramref name="visibility"/>, against <paramref name="org"/> as it is
    /// now: <see cref="VisibilityPolicy.CanSee"/>, and, for a part <paramref name="writtenWithoutGuest"/>
    /// (<see cref="TurnPartAdded.WrittenWithoutGuest"/>), not a guest unless the org lets guests see such files
    /// (<see cref="OrgSnapshot.GuestsSeeEarlierFiles"/>). The one rule for a file: the reads here and the hub's live part
    /// both ask it. It only ever narrows <c>CanSee</c>.
    /// </summary>
    public static bool CanSee(PersonId viewer, Visibility visibility, bool writtenWithoutGuest, OrgSnapshot org) =>
        VisibilityPolicy.CanSee(viewer, visibility, org)
        && !(writtenWithoutGuest && !org.GuestsSeeEarlierFiles && org.People.TryGetValue(viewer, out var role) && role == OrgRole.Guest);

    private static bool CanSee(PersonId viewer, ChatArtifact artifact, OrgSnapshot org) =>
        CanSee(viewer, VisibilityOf(artifact), artifact.WrittenWithoutGuest, org);

    /// <summary>Who may see <paramref name="artifact"/>, from its stored fields. A scope that can't be read is visible to nobody.</summary>
    public static Visibility VisibilityOf(ChatArtifact artifact) =>
        RecordVisibility.From(artifact.Scope, artifact.Tags, artifact.SharedWith, artifact.GuestVisible);
}
