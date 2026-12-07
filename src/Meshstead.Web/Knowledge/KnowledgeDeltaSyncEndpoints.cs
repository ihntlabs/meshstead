using System.Text;
using Marten;
using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Knowledge;

public sealed record DeltaSyncFileEntry(string Path, string Sha256);

public sealed record DeltaSyncPlanRequest(
    IReadOnlyList<DeltaSyncFileEntry> Files,
    bool DeleteMissing = false);

public sealed record DeltaSyncPlanResponse(
    IReadOnlyList<string> UploadPaths,
    int UnchangedCount,
    IReadOnlyList<string> DeletePaths);

public sealed record DeltaSyncUpsertItem(
    string Path,
    string Content,
    string? Title = null,
    string? ContentType = null);

public sealed record DeltaSyncApplyRequest(
    IReadOnlyList<DeltaSyncUpsertItem>? Upserts = null,
    IReadOnlyList<string>? Deletes = null);

public sealed record DeltaSyncApplyResponse(
    int Upserted,
    int Deleted,
    int QueuedEmbeddings);

public static class DeltaSyncPlanEndpoint
{
    public static async Task<(ProblemDetails, KnowledgeCollection?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, col, _) = await KnowledgeAccess.LoadManageableAsync(id, caller, knowledge, snapshots, ct);
        return (problem, col);
    }

    [WolverinePost("/api/knowledge/collections/{id}/sync/plan")]
    public static async Task<IResult> Post(
        Guid id,
        DeltaSyncPlanRequest req,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        CancellationToken ct)
    {
        var files = req.Files ?? [];
        var normalizedIncoming = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in files)
        {
            if (!KnowledgeDocument.TryNormalizePath(f.Path, out var normalized, out var err))
                return TypedResults.Problem(Refusals.BadRequest($"Invalid path '{f.Path}': {err}"));
            normalizedIncoming[normalized] = f.Sha256 ?? "";
        }

        var manifest = await knowledge.ListDocumentManifestAsync(caller.OrgId, col.Id, ct);
        var existingByPath = manifest.ToDictionary(m => m.Path, m => m.ContentHash, StringComparer.Ordinal);

        var uploadPaths = new List<string>();
        var unchangedCount = 0;

        foreach (var (path, sha256) in normalizedIncoming)
        {
            if (existingByPath.TryGetValue(path, out var existingHash)
                && string.Equals(existingHash, sha256, StringComparison.OrdinalIgnoreCase))
            {
                unchangedCount++;
            }
            else
            {
                uploadPaths.Add(path);
            }
        }

        var deletePaths = new List<string>();
        if (req.DeleteMissing)
        {
            foreach (var existingPath in existingByPath.Keys)
            {
                if (!normalizedIncoming.ContainsKey(existingPath))
                    deletePaths.Add(existingPath);
            }
        }

        return TypedResults.Ok(new DeltaSyncPlanResponse(uploadPaths, unchangedCount, deletePaths));
    }
}

public static class DeltaSyncApplyEndpoint
{
    public static async Task<(ProblemDetails, KnowledgeCollection?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, col, _) = await KnowledgeAccess.LoadManageableAsync(id, caller, knowledge, snapshots, ct);
        return (problem, col);
    }

    [WolverinePost("/api/knowledge/collections/{id}/sync/apply")]
    public static async Task<IResult> Post(
        Guid id,
        DeltaSyncApplyRequest req,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        IDocumentSession session,
        KnowledgeStore knowledge,
        IMessageBus bus,
        TimeProvider clock,
        CancellationToken ct)
    {
        var upserts = req.Upserts ?? [];
        var deletes = req.Deletes ?? [];

        var normalizedUpserts = new List<(string Path, DeltaSyncUpsertItem Item)>(upserts.Count);
        foreach (var item in upserts)
        {
            if (!KnowledgeDocument.TryNormalizePath(item.Path, out var normalized, out var err))
                return TypedResults.Problem(Refusals.BadRequest($"Invalid upsert path '{item.Path}': {err}"));
            if (item.Content is null)
                return TypedResults.Problem(Refusals.BadRequest($"Content is required for '{normalized}'."));
            if (Encoding.UTF8.GetByteCount(item.Content) > KnowledgeDocument.MaxContentBytes)
                return TypedResults.Problem(Refusals.BadRequest($"Document '{normalized}' exceeds the {KnowledgeDocument.MaxContentBytes / (1024 * 1024)} MB limit."));
            normalizedUpserts.Add((normalized, item));
        }

        var normalizedDeletes = new List<string>(deletes.Count);
        foreach (var rawPath in deletes)
        {
            if (!KnowledgeDocument.TryNormalizePath(rawPath, out var normalized, out var err))
                return TypedResults.Problem(Refusals.BadRequest($"Invalid delete path '{rawPath}': {err}"));
            normalizedDeletes.Add(normalized);
        }

        var now = clock.GetUtcNow();
        var queuedDocs = new List<KnowledgeDocument>(normalizedUpserts.Count);
        var deletedCount = 0;

        foreach (var (normalizedPath, item) in normalizedUpserts)
        {
            var existing = await knowledge.GetDocumentByPathAsync(caller.OrgId, col.Id, normalizedPath, ct);
            var (doc, drafts) = KnowledgeIngestion.PrepareDocument(
                caller.OrgId,
                col.Id,
                normalizedPath,
                item.Title,
                item.Content,
                item.ContentType,
                sourceUrl: null,
                caller.Id,
                existing);

            await knowledge.UpsertDocumentAsync(session, doc, drafts, now, ct, recomputeStats: false);
            queuedDocs.Add(doc);
        }

        foreach (var normalizedPath in normalizedDeletes)
        {
            var existing = await knowledge.GetDocumentByPathAsync(caller.OrgId, col.Id, normalizedPath, ct);
            if (existing is not null && await knowledge.DeleteDocumentAsync(session, caller.OrgId, existing.Id, now, ct, recomputeStats: false))
                deletedCount++;
        }

        if (queuedDocs.Count > 0 || deletedCount > 0)
        {
            await session.SaveChangesAsync(ct);
            await knowledge.RecalculateCollectionStatsAsync(session, caller.OrgId, col.Id, now, ct);
            await session.SaveChangesAsync(ct);

            foreach (var doc in queuedDocs)
                await bus.PublishAsync(new EmbedKnowledgeDocument(caller.OrgId, col.Id, doc.Id, doc.ContentHash));
        }

        return TypedResults.Ok(new DeltaSyncApplyResponse(
            Upserted: queuedDocs.Count,
            Deleted: deletedCount,
            QueuedEmbeddings: queuedDocs.Count));
    }
}
