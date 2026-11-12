using Marten;
using Meshstead.Circles;
using Meshstead.Rooms;

namespace Meshstead.Artifacts;

/// <summary>
/// The one place <see cref="ChatArtifact"/> is read. A viewer gets a file only when it is in the thread asked about and
/// <see cref="VisibilityPolicy.CanSee"/> lets them see it against the circle as it is now. A missing id, an id from another
/// thread, one they may not see and text that is not an id all answer null, and are never told apart: the id is not a
/// capability. Registered scoped.
/// </summary>
public sealed class ChatArtifactStore(IQuerySession session)
{
    /// <summary>The file, or null unless <paramref name="id"/> is an artifact id, it is in <paramref name="threadId"/> and the viewer may see it.</summary>
    public async Task<ChatArtifact?> ForViewerAsync(Guid threadId, string id, PersonId viewer, CircleSnapshot circle, CancellationToken ct)
    {
        if (!ArtifactIds.IsValid(id)) return null;
        var artifact = await session.LoadAsync<ChatArtifact>(id, ct);
        return artifact is not null && artifact.ThreadId == threadId && VisibilityPolicy.CanSee(viewer, VisibilityOf(artifact), circle)
            ? artifact
            : null;
    }

    /// <summary>The thread's files the viewer may see, in the chat's order (oldest first).</summary>
    public async Task<IReadOnlyList<ChatArtifact>> ListForViewerAsync(Guid threadId, PersonId viewer, CircleSnapshot circle, CancellationToken ct)
    {
        var all = await session.Query<ChatArtifact>().Where(a => a.ThreadId == threadId).OrderBy(a => a.Seq).ToListAsync(ct);
        return [.. all.Where(a => VisibilityPolicy.CanSee(viewer, VisibilityOf(a), circle))];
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

    /// <summary>Who may see <paramref name="artifact"/>, from its stored fields. A scope that can't be read is visible to nobody.</summary>
    public static Visibility VisibilityOf(ChatArtifact artifact) =>
        RecordVisibility.From(artifact.Scope, artifact.Tags, artifact.SharedWith, artifact.GuestVisible);
}
