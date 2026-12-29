using Marten;
using Meshstead.Agents;
using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Knowledge;

public sealed record CreateKnowledgeCollectionRequest(
    string Name,
    string? Slug = null,
    string? Description = null,
    KnowledgeScopeKind ScopeKind = KnowledgeScopeKind.Org,
    List<Guid>? GroupIds = null,
    Guid? OwnerPersonId = null);

public sealed record UpdateKnowledgeCollectionRequest(
    string Name,
    string? Slug = null,
    string? Description = null,
    KnowledgeScopeKind? ScopeKind = null,
    List<Guid>? GroupIds = null);

public static class ListKnowledgeCollectionsEndpoint
{
    [WolverineGet("/api/knowledge/collections")]
    public static async Task<IReadOnlyList<KnowledgeCollectionView>> Get(
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var orgId = new OrgId(caller.OrgId);
        var personId = new PersonId(caller.Id);
        var org = await snapshots.GetAsync(orgId, ct);
        var collections = await knowledge.ListCollectionsForPersonAsync(orgId, personId, org, ct);
        return [.. collections.Select(c => KnowledgeCollectionView.From(c, personId, org))];
    }
}

public static class CreateKnowledgeCollectionEndpoint
{
    public sealed record Plan(
        string Name,
        string Description,
        string Slug,
        List<Guid> GroupIds,
        Guid? OwnerPersonId,
        OrgSnapshot Org);

    public static async Task<(ProblemDetails, Plan?)> ValidateAsync(
        CreateKnowledgeCollectionRequest req,
        [NotBody] Person caller,
        IQuerySession session,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var name = req.Name?.Trim() ?? "";
        if (name.Length == 0 || name.Length > KnowledgeCollection.MaxNameLength)
            return (Refusals.BadRequest($"Name must be 1-{KnowledgeCollection.MaxNameLength} characters."), null);

        var desc = req.Description?.Trim() ?? "";
        if (desc.Length > KnowledgeCollection.MaxDescriptionLength)
            return (Refusals.BadRequest($"Description must be at most {KnowledgeCollection.MaxDescriptionLength} characters."), null);

        var slug = string.IsNullOrWhiteSpace(req.Slug)
            ? KnowledgeIngestion.Slugify(name)
            : req.Slug.Trim().ToLowerInvariant();
        if (!KnowledgeCollection.IsValidSlug(slug))
            return (Refusals.BadRequest($"Slug must be {KnowledgeCollection.MinSlugLength}-{KnowledgeCollection.MaxSlugLength} lowercase letters, digits, or hyphens."), null);

        var groupIds = req.ScopeKind == KnowledgeScopeKind.Group
            ? (req.GroupIds ?? []).Distinct().ToList()
            : [];
        Guid? ownerId = req.ScopeKind == KnowledgeScopeKind.Personal
            ? (req.OwnerPersonId ?? caller.Id)
            : null;

        if (req.ScopeKind == KnowledgeScopeKind.Group)
        {
            if (groupIds.Count == 0)
                return (Refusals.BadRequest("Select at least one group for a group-scoped collection."), null);
            if (await RoomRules.CheckGroupsAsync(session, caller.OrgId, groupIds, ct) is { } groupError)
                return (Refusals.BadRequest(groupError), null);
        }

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var callerId = new PersonId(caller.Id);
        if (!KnowledgeStore.CanCreateCollection(req.ScopeKind, groupIds, ownerId, callerId, org))
            return (Refusals.Forbidden(), null);

        if (await knowledge.GetCollectionBySlugAsync(caller.OrgId, slug, ct) is not null)
            return (Refusals.Conflict($"A collection with slug '{slug}' already exists."), null);

        return (WolverineContinue.NoProblems, new Plan(name, desc, slug, groupIds, ownerId, org));
    }

    [WolverinePost("/api/knowledge/collections")]
    public static (Created<KnowledgeCollectionView>, IStorageAction<KnowledgeCollection>) Post(
        CreateKnowledgeCollectionRequest req,
        [NotBody] Plan plan,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var col = new KnowledgeCollection
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            Slug = plan.Slug,
            Name = plan.Name,
            Description = plan.Description,
            ScopeKind = req.ScopeKind,
            OwnerPersonId = plan.OwnerPersonId,
            GroupIds = plan.GroupIds,
            CreatedBy = caller.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var view = KnowledgeCollectionView.From(col, new PersonId(caller.Id), plan.Org);
        return (TypedResults.Created($"/api/knowledge/collections/{col.Id}", view), Storage.Store(col));
    }
}

public static class UpdateKnowledgeCollectionEndpoint
{
    public sealed record Plan(
        string Name,
        string Description,
        string Slug,
        KnowledgeScopeKind ScopeKind,
        List<Guid> GroupIds,
        Guid? OwnerPersonId);

    public static async Task<(ProblemDetails, KnowledgeCollection?, OrgSnapshot?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var col = await knowledge.GetCollectionAsync(caller.OrgId, id, ct);
        if (col is null) return (Refusals.NotFound(), null, null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var callerId = new PersonId(caller.Id);
        if (!KnowledgeStore.CanReadCollection(col, callerId, org))
            return (Refusals.NotFound(), null, null);
        if (!KnowledgeStore.CanManageCollection(col, callerId, org))
            return (Refusals.Forbidden(), null, null);

        return (WolverineContinue.NoProblems, col, org);
    }

    public static async Task<(ProblemDetails, Plan?)> ValidateAsync(
        UpdateKnowledgeCollectionRequest req,
        [NotBody] KnowledgeCollection col,
        [NotBody] OrgSnapshot org,
        [NotBody] Person caller,
        IQuerySession session,
        KnowledgeStore knowledge,
        CancellationToken ct)
    {
        var name = req.Name?.Trim() ?? "";
        if (name.Length == 0 || name.Length > KnowledgeCollection.MaxNameLength)
            return (Refusals.BadRequest($"Name must be 1-{KnowledgeCollection.MaxNameLength} characters."), null);

        var desc = req.Description?.Trim() ?? "";
        if (desc.Length > KnowledgeCollection.MaxDescriptionLength)
            return (Refusals.BadRequest($"Description must be at most {KnowledgeCollection.MaxDescriptionLength} characters."), null);

        var slug = col.Slug;
        if (!string.IsNullOrWhiteSpace(req.Slug))
        {
            var candidateSlug = req.Slug.Trim().ToLowerInvariant();
            if (!KnowledgeCollection.IsValidSlug(candidateSlug))
                return (Refusals.BadRequest($"Slug must be {KnowledgeCollection.MinSlugLength}-{KnowledgeCollection.MaxSlugLength} lowercase letters, digits, or hyphens."), null);

            if (!string.Equals(candidateSlug, col.Slug, StringComparison.Ordinal)
                && await knowledge.GetCollectionBySlugAsync(caller.OrgId, candidateSlug, ct) is not null)
                return (Refusals.Conflict($"A collection with slug '{candidateSlug}' already exists."), null);

            slug = candidateSlug;
        }

        var callerId = new PersonId(caller.Id);
        var scopeKind = col.ScopeKind;
        var groupIds = col.GroupIds;
        var ownerId = col.OwnerPersonId;

        if (req.ScopeKind is { } newScope)
        {
            var newGroups = newScope == KnowledgeScopeKind.Group
                ? (req.GroupIds ?? col.GroupIds).Distinct().ToList()
                : [];
            Guid? newOwner = newScope == KnowledgeScopeKind.Personal
                ? (col.OwnerPersonId ?? caller.Id)
                : null;

            if (newScope == KnowledgeScopeKind.Group)
            {
                if (newGroups.Count == 0)
                    return (Refusals.BadRequest("Select at least one group for a group-scoped collection."), null);
                if (await RoomRules.CheckGroupsAsync(session, caller.OrgId, newGroups, ct) is { } groupError)
                    return (Refusals.BadRequest(groupError), null);
            }

            if (!KnowledgeStore.CanCreateCollection(newScope, newGroups, newOwner, callerId, org))
                return (Refusals.Forbidden(), null);

            scopeKind = newScope;
            groupIds = newGroups;
            ownerId = newOwner;
        }
        else if (req.GroupIds is not null && col.ScopeKind == KnowledgeScopeKind.Group)
        {
            var newGroups = req.GroupIds.Distinct().ToList();
            if (newGroups.Count == 0)
                return (Refusals.BadRequest("Select at least one group for a group-scoped collection."), null);
            if (await RoomRules.CheckGroupsAsync(session, caller.OrgId, newGroups, ct) is { } groupError)
                return (Refusals.BadRequest(groupError), null);
            if (!KnowledgeStore.CanCreateCollection(KnowledgeScopeKind.Group, newGroups, null, callerId, org))
                return (Refusals.Forbidden(), null);

            groupIds = newGroups;
        }

        return (WolverineContinue.NoProblems, new Plan(name, desc, slug, scopeKind, groupIds, ownerId));
    }

    [WolverinePut("/api/knowledge/collections/{id}")]
    public static (KnowledgeCollectionView, IStorageAction<KnowledgeCollection>) Put(
        Guid id,
        UpdateKnowledgeCollectionRequest req,
        [NotBody] Plan plan,
        [NotBody] KnowledgeCollection col,
        [NotBody] OrgSnapshot org,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        col.Name = plan.Name;
        col.Description = plan.Description;
        col.Slug = plan.Slug;
        col.ScopeKind = plan.ScopeKind;
        col.GroupIds = plan.GroupIds;
        col.OwnerPersonId = plan.OwnerPersonId;
        col.UpdatedAt = clock.GetUtcNow();

        var view = KnowledgeCollectionView.From(col, new PersonId(caller.Id), org);
        return (view, Storage.Store(col));
    }
}

public sealed record DeleteKnowledgeCollectionContext(IReadOnlyList<AgentDefinition> Agents);

public static class DeleteKnowledgeCollectionEndpoint
{
    public static async Task<(ProblemDetails, KnowledgeCollection?, DeleteKnowledgeCollectionContext?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        KnowledgeStore knowledge,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var col = await knowledge.GetCollectionAsync(caller.OrgId, id, ct);
        if (col is null) return (Refusals.NotFound(), null, null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var callerId = new PersonId(caller.Id);
        if (!KnowledgeStore.CanReadCollection(col, callerId, org))
            return (Refusals.NotFound(), null, null);
        if (!KnowledgeStore.CanManageCollection(col, callerId, org))
            return (Refusals.Forbidden(), null, null);

        var agents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId && a.KnowledgeCollectionIds.Contains(col.Id))
            .ToListAsync(ct);

        return (WolverineContinue.NoProblems, col, new DeleteKnowledgeCollectionContext(agents));
    }

    [WolverineDelete("/api/knowledge/collections/{id}"), EmptyResponse]
    public static OutgoingMessages Delete(
        [NotBody] KnowledgeCollection col,
        [NotBody] DeleteKnowledgeCollectionContext ctx,
        IDocumentSession session)
    {
        KnowledgeStore.StageDeleteCollection(session, col.Id);
        foreach (var agent in ctx.Agents)
        {
            if (agent.KnowledgeCollectionIds.RemoveAll(cid => cid == col.Id) > 0)
                session.Store(agent);
        }

        return [new DeleteKnowledgeClone(col.Id)];
    }
}
