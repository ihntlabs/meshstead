using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Artifacts;

/// <summary>
/// The one place <see cref="ChatArtifact"/> is read. A viewer gets a file only when all of these hold, against the org as
/// it is now: the thread is in that org and the viewer is in its room; the file is in that thread; and
/// <see cref="VisibilityPolicy.CanSee"/> lets them see it, the one rule for a file that the hub's live part asks too. The room check
/// is the store's own: <c>CanSee</c> alone lets a room-scoped record through to anyone it is shared with, and a person-scoped one
/// through to its owner after they leave.
/// A missing id, an id from another thread, a thread they are not in, one they may not see and text that is not an id
/// all answer null (or nothing in a list), and are never told apart: the id is not a capability. The HTTP routes check the
/// viewer's thread too (defence in depth); this check does not rely on them. Registered scoped.
/// </summary>
public sealed class ChatArtifactStore(IQuerySession session)
{
    /// <summary>The file, or null unless <paramref name="id"/> is an artifact id, it is in <paramref name="threadId"/>, its turn is not retired, and the viewer may see it.</summary>
    public async Task<ChatArtifact?> ForViewerAsync(Guid threadId, string id, PersonId viewer, OrgSnapshot org, CancellationToken ct)
    {
        if (!ArtifactIds.IsValid(id) || await ThreadInRoomAsync(threadId, viewer, org, ct) is not { } thread) return null;
        var artifact = await session.LoadAsync<ChatArtifact>(id, ct);
        return artifact is not null
            && artifact.ThreadId == threadId
            && !thread.RetiredTurns.Contains(artifact.TurnId)
            && VisibilityPolicy.CanSee(viewer, VisibilityOf(artifact), org)
            ? artifact
            : null;
    }

    /// <summary>The thread's live (non-retired) files the viewer may see, in the chat's order (oldest first).</summary>
    public async Task<IReadOnlyList<ChatArtifact>> ListForViewerAsync(Guid threadId, PersonId viewer, OrgSnapshot org, CancellationToken ct)
    {
        if (await ThreadInRoomAsync(threadId, viewer, org, ct) is not { } thread) return [];
        var all = await session.Query<ChatArtifact>().Where(a => a.ThreadId == threadId).OrderBy(a => a.Seq).ToListAsync(ct);
        return [.. all.Where(a => !thread.RetiredTurns.Contains(a.TurnId) && VisibilityPolicy.CanSee(viewer, VisibilityOf(a), org))];
    }

    /// <summary>Lists all <see cref="ChatArtifact"/> records in <paramref name="threadId"/> created by <paramref name="turnIds"/> so callers can retire their docs and blobs under lock.</summary>
    public async Task<IReadOnlyList<ChatArtifact>> ListForTurnsForRetirementAsync(Guid threadId, IReadOnlyCollection<Guid> turnIds, CancellationToken ct)
    {
        if (turnIds.Count == 0) return [];
        var ids = turnIds.Distinct().ToArray();
        return await session.Query<ChatArtifact>().Where(a => a.ThreadId == threadId && ids.Contains(a.TurnId)).ToListAsync(ct);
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

    /// <summary>The thread if it exists, is in <paramref name="org"/>, and the viewer is in its room now; otherwise null.</summary>
    private async Task<ConversationThread?> ThreadInRoomAsync(Guid threadId, PersonId viewer, OrgSnapshot org, CancellationToken ct)
    {
        var thread = await session.LoadAsync<ConversationThread>(threadId, ct);
        return thread is not null
            && thread.OrgId == org.Id.Value
            && org.RoomMembers.TryGetValue(new RoomId(thread.RoomId), out var members)
            && members.Contains(viewer)
            ? thread
            : null;
    }

    /// <summary>Who may see <paramref name="artifact"/>, from its stored scope. A scope that can't be read is visible to nobody.</summary>
    public static Visibility VisibilityOf(ChatArtifact artifact) =>
        RecordVisibility.From(artifact.Scope);

    /// <summary>Lists person-scoped <see cref="ChatArtifact"/> entries in <paramref name="orgId"/> so their backing files can be deleted during account erasure.</summary>
    public static async Task<IReadOnlyList<ChatArtifact>> ListInScopeForEraseAsync(
        IQuerySession session,
        Guid orgId,
        string scope,
        CancellationToken ct)
    {
        var candidates = await session.Query<ChatArtifact>()
            .Where(a => a.Scope == scope)
            .ToListAsync(ct);
        if (candidates.Count == 0) return [];
        var threadIds = candidates.Select(a => a.ThreadId).Distinct().ToArray();
        var orgThreadIds = (await session.Query<ConversationThread>()
            .Where(t => t.OrgId == orgId && threadIds.Contains(t.Id))
            .Select(t => t.Id)
            .ToListAsync(ct))
            .ToHashSet();
        return [.. candidates.Where(a => orgThreadIds.Contains(a.ThreadId))];
    }

    /// <summary>Lists <see cref="ChatArtifact.Id"/> values for <paramref name="turnIds"/> in <paramref name="threadId"/> so their backing files can be deleted during retention pruning.</summary>
    public static async Task<IReadOnlyList<string>> ListIdsForTurnsAsync(
        IQuerySession session,
        Guid threadId,
        IReadOnlyCollection<Guid> turnIds,
        CancellationToken ct)
    {
        if (turnIds.Count == 0) return [];
        var ids = turnIds is Guid[] arr ? arr : turnIds.ToArray();
        return await session.Query<ChatArtifact>()
            .Where(a => a.ThreadId == threadId && a.TurnId.IsOneOf(ids))
            .Select(a => a.Id)
            .ToListAsync(ct);
    }
}
