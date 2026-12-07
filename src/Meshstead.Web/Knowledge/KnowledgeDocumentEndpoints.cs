using System.Text;
using Marten;
using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Knowledge;

public sealed record UpsertKnowledgeDocumentRequest(
    string Path,
    string Content,
    string? Title = null,
    string? ContentType = null,
    string? SourceUrl = null);

internal static class KnowledgeAccess
{
    public static async Task<(ProblemDetails Problem, KnowledgeCollection? Collection, OrgSnapshot? Org)> LoadReadableAsync(
        Guid id,
        Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var col = await knowledge.GetCollectionAsync(caller.OrgId, id, ct);
        if (col is null) return (Refusals.NotFound(), null, null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        if (!KnowledgeStore.CanReadCollection(col, new PersonId(caller.Id), org))
            return (Refusals.NotFound(), null, null);

        return (WolverineContinue.NoProblems, col, org);
    }

    public static async Task<(ProblemDetails Problem, KnowledgeCollection? Collection, OrgSnapshot? Org)> LoadManageableAsync(
        Guid id,
        Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, col, org) = await LoadReadableAsync(id, caller, knowledge, snapshots, ct);
        if (col is null || org is null) return (problem, null, null);

        if (!KnowledgeStore.CanManageCollection(col, new PersonId(caller.Id), org))
            return (Refusals.Forbidden(), null, null);

        return (WolverineContinue.NoProblems, col, org);
    }
}

public static class ListKnowledgeDocumentsEndpoint
{
    public static async Task<(ProblemDetails, KnowledgeCollection?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, col, _) = await KnowledgeAccess.LoadReadableAsync(id, caller, knowledge, snapshots, ct);
        return (problem, col);
    }

    [WolverineGet("/api/knowledge/collections/{id}/documents")]
    public static async Task<IReadOnlyList<KnowledgeDocumentSummaryView>> Get(
        Guid id,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        CancellationToken ct,
        string? prefix = null,
        string? tag = null)
    {
        var docs = await knowledge.ListDocumentsFilteredAsync(caller.OrgId, col.Id, prefix, tag, ct);
        return [.. docs.Select(KnowledgeDocumentSummaryView.From)];
    }
}

public static class GetKnowledgeDocumentContentEndpoint
{
    public static async Task<(ProblemDetails, KnowledgeCollection?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, col, _) = await KnowledgeAccess.LoadReadableAsync(id, caller, knowledge, snapshots, ct);
        return (problem, col);
    }

    [WolverineGet("/api/knowledge/collections/{id}/documents/content")]
    public static async Task<IResult> Get(
        Guid id,
        string path,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        CancellationToken ct)
    {
        if (!KnowledgeDocument.TryNormalizePath(path, out var normalized, out var error))
            return TypedResults.Problem(Refusals.BadRequest(error!));

        var doc = await knowledge.GetDocumentByPathAsync(caller.OrgId, col.Id, normalized, ct);
        if (doc is null)
            return TypedResults.Problem(Refusals.NotFound());

        return TypedResults.Ok(KnowledgeDocumentDetailView.From(doc));
    }
}

public static class UpsertKnowledgeDocumentEndpoint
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

    [WolverinePut("/api/knowledge/collections/{id}/documents")]
    public static async Task<IResult> Put(
        Guid id,
        UpsertKnowledgeDocumentRequest req,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        IDocumentSession session,
        KnowledgeStore knowledge,
        IMessageBus bus,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!KnowledgeDocument.TryNormalizePath(req.Path, out var normalized, out var pathError))
            return TypedResults.Problem(Refusals.BadRequest(pathError!));

        if (req.Content is null)
            return TypedResults.Problem(Refusals.BadRequest("Content is required."));

        var byteCount = Encoding.UTF8.GetByteCount(req.Content);
        if (byteCount > KnowledgeDocument.MaxContentBytes)
            return TypedResults.Problem(Refusals.BadRequest($"Document content exceeds the {KnowledgeDocument.MaxContentBytes / (1024 * 1024)} MB limit."));

        var existing = await knowledge.GetDocumentByPathAsync(caller.OrgId, col.Id, normalized, ct);
        var (doc, drafts) = KnowledgeIngestion.PrepareDocument(
            caller.OrgId,
            col.Id,
            normalized,
            req.Title,
            req.Content,
            req.ContentType,
            req.SourceUrl,
            caller.Id,
            existing);

        var now = clock.GetUtcNow();
        await knowledge.UpsertDocumentAsync(session, doc, drafts, now, ct);
        await session.SaveChangesAsync(ct);

        await bus.PublishAsync(new EmbedKnowledgeDocument(caller.OrgId, col.Id, doc.Id, doc.ContentHash));
        return TypedResults.Ok(KnowledgeDocumentDetailView.From(doc));
    }
}

public static class DeleteKnowledgeDocumentEndpoint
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

    [WolverineDelete("/api/knowledge/collections/{id}/documents")]
    public static async Task<IResult> Delete(
        Guid id,
        string path,
        [NotBody] KnowledgeCollection col,
        [NotBody] Person caller,
        IDocumentSession session,
        KnowledgeStore knowledge,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!KnowledgeDocument.TryNormalizePath(path, out var normalized, out var pathError))
            return TypedResults.Problem(Refusals.BadRequest(pathError!));

        var doc = await knowledge.GetDocumentByPathAsync(caller.OrgId, col.Id, normalized, ct);
        if (doc is null)
            return TypedResults.Problem(Refusals.NotFound());

        await knowledge.DeleteDocumentAsync(session, caller.OrgId, doc.Id, clock.GetUtcNow(), ct);
        await session.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }
}
