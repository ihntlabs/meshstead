using JasperFx;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;

namespace Meshstead.Tools;

/// <summary>
/// The one place artifacts are read and written. A turn reads an artifact only when it is in the turn's org and every
/// person the turn speaks to may see it (<see cref="VisibilityPolicy.UsableFor"/> against the org as it is now). The
/// audience is the turn's own, which is already pinned to those it started with who are still in the room.
/// Every save and read opens its own session, so nothing else staged in the call's scope is committed with it.
/// Registered scoped: one per tool call.
/// </summary>
public sealed class ArtifactStore(IDocumentStore store, IOrgSnapshotSource snapshots, ToolSettings? settings = null)
    : IToolOutputArchiver
{
    /// <summary>Stores <paramref name="artifact"/>, replacing one with the same id (a call run again).</summary>
    public async Task SaveAsync(Artifact artifact, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        session.Store(artifact);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Ensures every artifact in <paramref name="artifacts"/> exists in the store without overwriting any existing
    /// artifact (such as a full <see cref="Artifact.ToolResult"/> already spilled by <c>ExecuteToolHandler</c>).
    /// Fails closed on an empty <see cref="Artifact.OrgId"/> or an unreadable <see cref="Artifact.Scope"/>.
    /// </summary>
    public async Task EnsureArchivedBatchAsync(IReadOnlyList<Artifact> artifacts, CancellationToken ct)
    {
        if (artifacts.Count == 0) return;

        var unique = new List<Artifact>(artifacts.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var artifact in artifacts)
        {
            if (artifact.OrgId == Guid.Empty)
                throw new ArgumentException($"Artifact '{artifact.Id}' must have a non-empty OrgId.", nameof(artifacts));
            if (VisibilityOf(artifact) is null)
                throw new ArgumentException($"Artifact '{artifact.Id}' has an invalid Scope.", nameof(artifacts));
            if (seen.Add(artifact.Id))
                unique.Add(artifact);
        }

        await InsertMissingAsync(unique, ct);
    }

    /// <inheritdoc />
    public Task EnsureArchivedBatchAsync(IReadOnlyList<ArchivedToolOutput> outputs, CancellationToken ct)
    {
        if (outputs.Count == 0) return Task.CompletedTask;

        var maxChars = settings?.MaxArtifactChars ?? new ToolSettings().MaxArtifactChars;
        var artifacts = new List<Artifact>(outputs.Count);
        foreach (var o in outputs)
        {
            var kept = o.Text.Length <= maxChars ? o.Text : o.Text[..TextCuts.End(o.Text, maxChars)];
            artifacts.Add(new Artifact
            {
                Id = o.Id,
                OrgId = o.OrgId,
                ThreadId = o.ThreadId,
                Kind = Artifact.CompactedToolOutput,
                Name = o.Name,
                Scope = o.Scope,
                Text = kept,
                Length = o.Text.Length,
                Cut = kept.Length < o.Text.Length,
                CreatedInTurn = o.CreatedInTurn,
                CreatedAt = o.CreatedAt,
            });
        }
        return EnsureArchivedBatchAsync(artifacts, ct);
    }

    private async Task InsertMissingAsync(IReadOnlyList<Artifact> candidates, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var session = store.LightweightSession();
            var ids = candidates.Select(a => a.Id).ToArray();
            var existing = (await session.LoadManyAsync<Artifact>(ct, ids))
                .Select(a => a.Id)
                .ToHashSet(StringComparer.Ordinal);

            var missing = candidates.Where(a => !existing.Contains(a.Id)).ToList();
            if (missing.Count == 0) return;

            session.Insert(missing.ToArray());
            try
            {
                await session.SaveChangesAsync(ct);
                return;
            }
            catch (Exception e) when (attempt == 0 && StoreRaces.IsLostRace(e))
            {
                // A concurrent writer inserted one or more ids; re-check and insert only remaining missing ones.
            }
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, HydratedToolOutput>> ReadBatchForAsync(
        IReadOnlyCollection<string> ids,
        TurnContext ctx,
        CancellationToken ct)
    {
        var empty = new Dictionary<string, HydratedToolOutput>(StringComparer.Ordinal);
        if (ids.Count == 0 || ctx.Audience.Count == 0)
            return empty;

        var distinctIds = ids
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (distinctIds.Length == 0)
            return empty;

        await using var query = store.QuerySession();
        var loaded = await query.LoadManyAsync<Artifact>(ct, distinctIds);
        if (loaded.Count == 0)
            return empty;

        var org = await snapshots.GetAsync(ctx.Org, ct);
        var result = new Dictionary<string, HydratedToolOutput>(loaded.Count, StringComparer.Ordinal);
        foreach (var artifact in loaded)
        {
            if (artifact.OrgId != ctx.Org.Value || VisibilityOf(artifact) is not { } visibility)
                continue;
            if (VisibilityPolicy.UsableFor(ctx.Audience, visibility, org))
                result[artifact.Id] = new HydratedToolOutput(artifact.Id, artifact.Text, artifact.Length, artifact.Cut);
        }
        return result;
    }

    /// <summary>
    /// The artifact, or null when there is none with that id, it is in another org, or someone the turn speaks to may
    /// not see it. The three are never told apart.
    /// </summary>
    public async Task<Artifact?> ReadForAsync(string id, TurnContext ctx, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var artifact = await query.LoadAsync<Artifact>(id, ct);
        if (artifact is null || artifact.OrgId != ctx.Org.Value || VisibilityOf(artifact) is not { } visibility) return null;
        var org = await snapshots.GetAsync(ctx.Org, ct);
        return VisibilityPolicy.UsableFor(ctx.Audience, visibility, org) ? artifact : null;
    }

    /// <summary>Who may see <paramref name="artifact"/>, from its stored scope; null when its scope can't be read.</summary>
    public static Visibility? VisibilityOf(Artifact artifact) =>
        Scope.TryParse(artifact.Scope, out var scope)
            ? Visibility.Of(scope)
            : null;
}
