using Marten;
using Meshstead.Circles;

namespace Meshstead.Tools;

/// <summary>
/// The one place artifacts are read and written. A turn reads an artifact only when it is in the turn's circle and every
/// person the turn speaks to may see it (<see cref="VisibilityPolicy.UsableFor"/> against the circle as it is now). The
/// audience is the turn's own, which is already pinned to those it started with who are still in the room.
/// Every save and read opens its own session, so nothing else staged in the call's scope is committed with it.
/// Registered scoped: one per tool call.
/// </summary>
public sealed class ArtifactStore(IDocumentStore store, ICircleSnapshotSource snapshots)
{
    /// <summary>Stores <paramref name="artifact"/>, replacing one with the same id (a call run again).</summary>
    public async Task SaveAsync(Artifact artifact, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        session.Store(artifact);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The artifact, or null when there is none with that id, it is in another circle, or someone the turn speaks to may
    /// not see it. The three are never told apart.
    /// </summary>
    public async Task<Artifact?> ReadForAsync(string id, TurnContext ctx, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var artifact = await query.LoadAsync<Artifact>(id, ct);
        if (artifact is null || artifact.CircleId != ctx.Circle.Value || VisibilityOf(artifact) is not { } visibility) return null;
        var circle = await snapshots.GetAsync(ctx.Circle, ct);
        return VisibilityPolicy.UsableFor(ctx.Audience, visibility, circle) ? artifact : null;
    }

    /// <summary>Who may see <paramref name="artifact"/>, from its stored fields; null when its scope can't be read.</summary>
    public static Visibility? VisibilityOf(Artifact artifact) =>
        Scope.TryParse(artifact.Scope, out var scope)
            ? new Visibility(scope, artifact.Tags.ToHashSet(StringComparer.Ordinal), artifact.SharedWith.Select(p => new PersonId(p)).ToHashSet(),
                artifact.GuestVisible)
            : null;
}
