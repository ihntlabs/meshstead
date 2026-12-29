using System.Globalization;
using Marten;
using Meshstead.Orgs;

namespace Meshstead.Knowledge;

/// <summary>
/// Single read/write path for <see cref="KnowledgeCollection"/>, <see cref="KnowledgeDocument"/>, and <see cref="KnowledgeChunk"/>.
/// Enforces fail-closed visibility across Org, Group, and Personal scopes.
/// </summary>
public sealed class KnowledgeStore(IQuerySession q)
{
    public const string CollectionUniqueIndex = "idx_knowledge_collections_org_slug";
    public const string DocumentUniqueIndex = "idx_knowledge_documents_collection_path";
    public const double MinVectorCosine = 0.25;
    public const int DefaultSearchLimit = 10;
    public const int MaxSearchLimit = 30;
    private const double RrfK = 60.0;

    private string ChunkTable => $"{q.DocumentStore.Options.DatabaseSchemaName}.mt_doc_knowledgechunk";

    // ── Visibility & Authorization (fail-closed) ─────────────────────────────────────────────

    /// <summary>
    /// Whether <paramref name="person"/> may read <paramref name="collection"/> under <paramref name="org"/>.
    /// Fails closed for unknown people, missing groups, or non-owners of Personal collections.
    /// </summary>
    public static bool CanReadCollection(KnowledgeCollection collection, PersonId person, OrgSnapshot org)
    {
        if (!org.People.TryGetValue(person, out var role))
            return false;

        return collection.ScopeKind switch
        {
            KnowledgeScopeKind.Org => true,
            KnowledgeScopeKind.Group => role == OrgRole.Admin
                || (org.GroupMembers is not null
                    && collection.GroupIds.Any(gid => org.GroupMembers.TryGetValue(gid, out var members) && members.Contains(person))),
            KnowledgeScopeKind.Personal => collection.OwnerPersonId == person.Value,
            _ => false,
        };
    }

    /// <summary>
    /// Whether <paramref name="collection"/> is usable in the current turn: every person in <paramref name="ctx"/>'s
    /// <see cref="TurnContext.Audience"/> must be able to read it.
    /// </summary>
    public static bool UsableInTurn(KnowledgeCollection collection, TurnContext ctx, OrgSnapshot org) =>
        collection.OrgId == ctx.Org.Value
        && ctx.Audience.Count > 0
        && ctx.Audience.All(person => CanReadCollection(collection, person, org));

    /// <summary>
    /// Whether <paramref name="person"/> may manage (edit/delete/sync/write) <paramref name="collection"/> under <paramref name="org"/>.
    /// </summary>
    public static bool CanManageCollection(KnowledgeCollection collection, PersonId person, OrgSnapshot org)
    {
        if (!org.People.TryGetValue(person, out var role))
            return false;

        return collection.ScopeKind switch
        {
            KnowledgeScopeKind.Org => role == OrgRole.Admin,
            KnowledgeScopeKind.Group => role == OrgRole.Admin
                || (org.GroupManagers is not null
                    && collection.GroupIds.Any(gid => org.GroupManagers.TryGetValue(gid, out var managers) && managers.Contains(person))),
            KnowledgeScopeKind.Personal => collection.OwnerPersonId == person.Value,
            _ => false,
        };
    }

    /// <summary>
    /// Whether <paramref name="caller"/> may create a collection with the given scope and target groups/owner.
    /// </summary>
    public static bool CanCreateCollection(KnowledgeScopeKind scopeKind, IReadOnlyList<Guid> groupIds, Guid? ownerPersonId,
        PersonId caller, OrgSnapshot org)
    {
        if (!org.People.TryGetValue(caller, out var role))
            return false;

        return scopeKind switch
        {
            KnowledgeScopeKind.Org => role == OrgRole.Admin,
            KnowledgeScopeKind.Group => groupIds.Count > 0 && (role == OrgRole.Admin
                || (org.GroupManagers is not null
                    && groupIds.All(gid => org.GroupManagers.TryGetValue(gid, out var managers) && managers.Contains(caller)))),
            KnowledgeScopeKind.Personal => ownerPersonId == caller.Value,
            _ => false,
        };
    }

    // ── Collection Reads ─────────────────────────────────────────────────────────────────────

    public async Task<KnowledgeCollection?> GetCollectionAsync(Guid orgId, Guid collectionId, CancellationToken ct)
    {
        var col = await q.LoadAsync<KnowledgeCollection>(collectionId, ct);
        return col is not null && col.OrgId == orgId ? col : null;
    }

    public async Task<KnowledgeCollection?> GetCollectionBySlugAsync(Guid orgId, string slug, CancellationToken ct) =>
        await q.Query<KnowledgeCollection>()
            .Where(c => c.OrgId == orgId && c.Slug == slug)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<KnowledgeCollection>> ListCollectionsForPersonAsync(OrgId orgId, PersonId person, OrgSnapshot org, CancellationToken ct)
    {
        if (!org.People.ContainsKey(person)) return [];
        var all = await q.Query<KnowledgeCollection>()
            .Where(c => c.OrgId == orgId.Value)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
        return [.. all.Where(c => CanReadCollection(c, person, org))];
    }

    public async Task<IReadOnlyList<KnowledgeCollection>> ListAllCollectionsInOrgAsync(Guid orgId, CancellationToken ct) =>
        await q.Query<KnowledgeCollection>()
            .Where(c => c.OrgId == orgId)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);

    /// <summary>Loads a collection by id for system workers and webhooks (no org filter).</summary>
    public async Task<KnowledgeCollection?> GetCollectionByIdForSystemAsync(Guid collectionId, CancellationToken ct) =>
        await q.LoadAsync<KnowledgeCollection>(collectionId, ct);

    /// <summary>Lists all collections configured for periodic Directory or Git sync that are currently due.</summary>
    public async Task<IReadOnlyList<KnowledgeCollection>> ListDueSyncCollectionsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var all = await q.Query<KnowledgeCollection>()
            .Where(c => c.Source.Kind != KnowledgeSourceKind.Manual && c.Source.SyncIntervalMinutes > 0)
            .ToListAsync(ct);
        return [.. all.Where(c => c.Source.LastSyncedAt is null || c.Source.LastSyncedAt.Value.AddMinutes(c.Source.SyncIntervalMinutes) <= now)];
    }

    /// <summary>Returns all non-empty encrypted auth tokens across all collections (for <c>IKnownSecrets</c>).</summary>
    public async Task<IReadOnlyList<string>> ListAllEncryptedAuthTokensAsync(CancellationToken ct)
    {
        var tokens = await q.Query<KnowledgeCollection>()
            .Where(c => c.Source.EncryptedAuthToken != null && c.Source.EncryptedAuthToken != "")
            .Select(c => c.Source.EncryptedAuthToken!)
            .ToListAsync(ct);
        return tokens;
    }

    /// <summary>
    /// Collections usable in <paramref name="ctx"/>. When <paramref name="agentCollectionIds"/> is non-empty,
    /// restricts to those collection ids (still filtered by <see cref="UsableInTurn"/>).
    /// </summary>
    public async Task<IReadOnlyList<KnowledgeCollection>> UsableCollectionsForTurnAsync(
        TurnContext ctx, IReadOnlyCollection<Guid>? agentCollectionIds, OrgSnapshot org, CancellationToken ct)
    {
        if (ctx.Audience.Count == 0) return [];
        var all = await q.Query<KnowledgeCollection>()
            .Where(c => c.OrgId == ctx.Org.Value)
            .OrderBy(c => c.Slug)
            .ToListAsync(ct);

        HashSet<Guid>? filter = agentCollectionIds is { Count: > 0 } ? [.. agentCollectionIds] : null;
        return [.. all.Where(c => (filter is null || filter.Contains(c.Id)) && UsableInTurn(c, ctx, org))];
    }

    // ── Document & Chunk Reads ───────────────────────────────────────────────────────────────

    public async Task<KnowledgeDocument?> GetDocumentAsync(Guid orgId, Guid documentId, CancellationToken ct)
    {
        var doc = await q.LoadAsync<KnowledgeDocument>(documentId, ct);
        return doc is not null && doc.OrgId == orgId ? doc : null;
    }

    public async Task<KnowledgeDocument?> GetDocumentByPathAsync(Guid orgId, Guid collectionId, string path, CancellationToken ct) =>
        await q.Query<KnowledgeDocument>()
            .Where(d => d.OrgId == orgId && d.CollectionId == collectionId && d.Path == path)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<KnowledgeDocument>> ListDocumentsAsync(Guid orgId, Guid collectionId, CancellationToken ct, int limit = 200) =>
        await q.Query<KnowledgeDocument>()
            .Where(d => d.OrgId == orgId && d.CollectionId == collectionId)
            .OrderBy(d => d.Path)
            .Take(limit)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<KnowledgeDocument>> ListDocumentsFilteredAsync(
        Guid orgId, Guid collectionId, string? prefix, string? tag, CancellationToken ct, int limit = 500)
    {
        var docs = await q.Query<KnowledgeDocument>()
            .Where(d => d.OrgId == orgId && d.CollectionId == collectionId)
            .OrderBy(d => d.Path)
            .ToListAsync(ct);

        IEnumerable<KnowledgeDocument> filtered = docs;
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            var p = prefix.Trim().Replace('\\', '/').TrimStart('/');
            filtered = filtered.Where(d => d.Path.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(tag))
        {
            var t = tag.Trim().TrimStart('#');
            filtered = filtered.Where(d => d.Tags.Any(dt => string.Equals(dt, t, StringComparison.OrdinalIgnoreCase)));
        }
        return [.. filtered.Take(Math.Clamp(limit, 1, 2000))];
    }

    public async Task<IReadOnlyList<(Guid Id, string Path, string ContentHash)>> ListDocumentManifestAsync(
        Guid orgId, Guid collectionId, CancellationToken ct)
    {
        var rows = await q.Query<KnowledgeDocument>()
            .Where(d => d.OrgId == orgId && d.CollectionId == collectionId)
            .OrderBy(d => d.Path)
            .Select(d => new { d.Id, d.Path, d.ContentHash })
            .ToListAsync(ct);
        return [.. rows.Select(r => (r.Id, r.Path, r.ContentHash))];
    }

    /// <summary>Lists all documents in a collection without pagination, for sync delta comparison.</summary>
    public async Task<IReadOnlyList<KnowledgeDocument>> ListAllDocumentsInCollectionAsync(Guid orgId, Guid collectionId, CancellationToken ct) =>
        await q.Query<KnowledgeDocument>()
            .Where(d => d.OrgId == orgId && d.CollectionId == collectionId)
            .ToListAsync(ct);
    public async Task<IReadOnlyList<KnowledgeChunk>> GetChunksForDocumentAsync(Guid orgId, Guid documentId, CancellationToken ct) =>
        await q.Query<KnowledgeChunk>()
            .Where(c => c.OrgId == orgId && c.DocumentId == documentId)
            .OrderBy(c => c.ChunkIndex)
            .ToListAsync(ct);

    // ── Hybrid Search (FTS + model-guarded pgvector combined via RRF) ────────────────────────

    /// <summary>
    /// Searches chunks across <paramref name="usableCollectionIds"/> using Postgres English <c>ts_rank_cd</c>
    /// and model-guarded <c>pgvector</c> cosine similarity combined via Reciprocal Rank Fusion (RRF),
    /// falling back to FTS-only when <paramref name="vector"/> is null.
    /// </summary>
    public async Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(
        OrgId orgId,
        IReadOnlyList<Guid> usableCollectionIds,
        string query,
        float[]? vector,
        string? embeddingKey,
        CancellationToken ct,
        string? tag = null,
        int limit = DefaultSearchLimit)
    {
        if (usableCollectionIds.Count == 0) return [];
        limit = Math.Clamp(limit, 1, MaxSearchLimit);

        var hasVector = vector is { Length: > 0 } && !string.IsNullOrWhiteSpace(embeddingKey);
        var hasText = !string.IsNullOrWhiteSpace(query);
        var hasTag = !string.IsNullOrWhiteSpace(tag);

        if (!hasText && !hasVector && !hasTag) return [];

        var collectionIds = usableCollectionIds.ToArray();
        var table = ChunkTable;
        var tagFilterSql = hasTag
            ? "and exists (select 1 from jsonb_array_elements_text(data->'Tags') t where lower(t) = lower(?))"
            : "";

        if (!hasText && !hasVector)
        {
            var tagSql = $"""
                select data from {table}
                where CAST(data->>'OrgId' as uuid) = ?
                  and CAST(data->>'CollectionId' as uuid) = any(?)
                  {tagFilterSql}
                order by data->>'DocumentTitle', (data->>'ChunkIndex')::int, id
                limit ?
                """;
            return await q.QueryAsync<KnowledgeChunk>(tagSql, ct, orgId.Value, collectionIds, tag!.Trim(), limit);
        }

        if (hasVector)
        {
            var vectorLiteral = "[" + string.Join(",", vector!.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + "]";
            var ftsExpr = hasText
                ? "ts_rank_cd(to_tsvector('english', coalesce(data->>'DocumentTitle', '') || ' ' || coalesce(data->>'HeadingPath', '') || ' ' || coalesce(data->>'Text', '')), websearch_to_tsquery('english', ?), 0)"
                : "0.0";

            var sql = $"""
                with candidates as (
                  select data, id,
                    {ftsExpr} as fts_rank,
                    case
                      when data->>'EmbeddingKey' = ? and data->>'Embedding' is not null
                      then greatest(0.0, 1.0 - ((data->>'Embedding')::vector <=> ?::vector))
                      else 0.0
                    end as cosine
                  from {table}
                  where CAST(data->>'OrgId' as uuid) = ?
                    and CAST(data->>'CollectionId' as uuid) = any(?)
                    {tagFilterSql}
                ),
                filtered as (
                  select data, id, fts_rank, cosine,
                    case when fts_rank > 0 then 1.0 / ({RrfK} + row_number() over (order by fts_rank desc, id)) else 0.0 end as fts_rrf,
                    case when cosine >= ? then 1.0 / ({RrfK} + row_number() over (order by cosine desc, id)) else 0.0 end as vec_rrf
                  from candidates
                  where fts_rank > 0 or cosine >= ?
                )
                select data from filtered
                order by (fts_rrf + vec_rrf) desc, fts_rank desc, id
                limit ?
                """;

            var args = new List<object>(10);
            if (hasText) args.Add(query);
            args.Add(embeddingKey!);
            args.Add(vectorLiteral);
            args.Add(orgId.Value);
            args.Add(collectionIds);
            if (hasTag) args.Add(tag!.Trim());
            args.Add(MinVectorCosine);
            args.Add(MinVectorCosine);
            args.Add(limit);

            return await q.QueryAsync<KnowledgeChunk>(sql, ct, [.. args]);
        }
        else
        {
            var sql = $"""
                with candidates as (
                  select data, id,
                    ts_rank_cd(to_tsvector('english', coalesce(data->>'DocumentTitle', '') || ' ' || coalesce(data->>'HeadingPath', '') || ' ' || coalesce(data->>'Text', '')), websearch_to_tsquery('english', ?), 0) as fts_rank
                  from {table}
                  where CAST(data->>'OrgId' as uuid) = ?
                    and CAST(data->>'CollectionId' as uuid) = any(?)
                    {tagFilterSql}
                )
                select data from candidates
                where fts_rank > 0
                order by fts_rank desc, id
                limit ?
                """;

            var args = new List<object>(5) { query, orgId.Value, collectionIds };
            if (hasTag) args.Add(tag!.Trim());
            args.Add(limit);

            return await q.QueryAsync<KnowledgeChunk>(sql, ct, [.. args]);
        }
    }

    // ── Writes ───────────────────────────────────────────────────────────────────────────────

    public static void StoreCollection(IDocumentSession session, KnowledgeCollection collection) =>
        session.Store(collection);

    public async Task<IReadOnlyList<KnowledgeChunk>> UpsertDocumentAsync(
        IDocumentSession session,
        KnowledgeDocument document,
        IReadOnlyList<KnowledgeChunkDraft> drafts,
        DateTimeOffset now,
        CancellationToken ct,
        bool recomputeStats = true)
    {
        if (document.Id == Guid.Empty)
            document.Id = Guid.NewGuid();

        // Remove any prior chunks for this document before storing new ones.
        session.DeleteWhere<KnowledgeChunk>(c => c.DocumentId == document.Id);

        var chunks = new List<KnowledgeChunk>(drafts.Count);
        foreach (var d in drafts)
        {
            var chunk = new KnowledgeChunk
            {
                Id = Guid.NewGuid(),
                OrgId = document.OrgId,
                CollectionId = document.CollectionId,
                DocumentId = document.Id,
                DocumentPath = document.Path,
                DocumentTitle = document.Title,
                HeadingPath = d.HeadingPath,
                Tags = [.. document.Tags],
                ChunkIndex = d.ChunkIndex,
                Text = d.Text,
            };
            chunks.Add(chunk);
            session.Store(chunk);
        }

        document.ChunkCount = chunks.Count;
        document.UpdatedAt = now;
        session.Store(document);

        if (recomputeStats)
            await RecomputeCollectionStatsAsync(session, document.OrgId, document.CollectionId, document, deleted: false, now, ct);
        return chunks;
    }

    public async Task<bool> DeleteDocumentAsync(IDocumentSession session, Guid orgId, Guid documentId, DateTimeOffset now, CancellationToken ct, bool recomputeStats = true)
    {
        var doc = await GetDocumentAsync(orgId, documentId, ct);
        if (doc is null) return false;

        session.DeleteWhere<KnowledgeChunk>(c => c.DocumentId == documentId);
        session.Delete<KnowledgeDocument>(documentId);
        if (recomputeStats)
            await RecomputeCollectionStatsAsync(session, orgId, doc.CollectionId, doc, deleted: true, now, ct);
        return true;
    }

    /// <summary>
    /// Reloads <paramref name="collectionId"/>, recomputes its document/chunk/byte totals from persisted documents,
    /// applies <paramref name="update"/>, and stores the collection once in <paramref name="session"/>.
    /// </summary>
    public async Task FinalizeSyncCollectionAsync(
        IDocumentSession session,
        Guid orgId,
        Guid collectionId,
        DateTimeOffset now,
        Action<KnowledgeCollection> update,
        CancellationToken ct)
    {
        var col = await session.LoadAsync<KnowledgeCollection>(collectionId, ct);
        if (col is null || col.OrgId != orgId) return;

        var docs = await q.Query<KnowledgeDocument>()
            .Where(d => d.OrgId == orgId && d.CollectionId == collectionId)
            .Select(d => new { d.ChunkCount, d.ByteCount })
            .ToListAsync(ct);

        col.DocumentCount = docs.Count;
        col.ChunkCount = docs.Sum(d => d.ChunkCount);
        col.TotalBytes = docs.Sum(d => (long)d.ByteCount);
        col.UpdatedAt = now;
        update(col);
        session.Store(col);
    }

    /// <summary>Lists all collections in <paramref name="orgId"/> referencing <paramref name="groupId"/>.</summary>
    public async Task<IReadOnlyList<KnowledgeCollection>> ListByGroupAsync(
        IQuerySession session,
        Guid orgId,
        Guid groupId,
        CancellationToken ct) =>
        await session.Query<KnowledgeCollection>()
            .Where(c => c.OrgId == orgId && c.GroupIds.Contains(groupId))
            .ToListAsync(ct);

    /// <summary>Counts personal knowledge collections owned by <paramref name="personId"/> inside a batch query.</summary>
    public static Task<long> CountPersonal(Marten.Services.BatchQuerying.IBatchedQuery batch, Guid orgId, Guid personId) =>
        batch.Query<KnowledgeCollection>()
            .Where(c => c.OrgId == orgId && c.ScopeKind == KnowledgeScopeKind.Personal && c.OwnerPersonId == personId)
            .Count();

    /// <summary>Lists all personal knowledge collections owned by <paramref name="personId"/> for personal data export.</summary>
    public static Task<IReadOnlyList<KnowledgeCollection>> ListPersonalForExportAsync(
        IQuerySession session,
        Guid orgId,
        Guid personId,
        CancellationToken ct) =>
        ListPersonalForEraseAsync(session, orgId, personId, ct);

    /// <summary>Lists all personal knowledge collections owned by <paramref name="personId"/> for account erasure.</summary>
    public static Task<IReadOnlyList<KnowledgeCollection>> ListPersonalForEraseAsync(
        IQuerySession session,
        Guid orgId,
        Guid personId,
        CancellationToken ct) =>
        session.Query<KnowledgeCollection>()
            .Where(c => c.OrgId == orgId && c.ScopeKind == KnowledgeScopeKind.Personal && c.OwnerPersonId == personId)
            .ToListAsync(ct);

    /// <summary>Stages deletion of a collection, all of its documents, and all of its chunks in the caller's session.</summary>
    public static void StageDeleteCollection(IDocumentSession session, Guid collectionId)
    {
        session.DeleteWhere<KnowledgeChunk>(c => c.CollectionId == collectionId);
        session.DeleteWhere<KnowledgeDocument>(d => d.CollectionId == collectionId);
        session.Delete<KnowledgeCollection>(collectionId);
    }

    public async Task<bool> DeleteCollectionAsync(IDocumentSession session, Guid orgId, Guid collectionId, CancellationToken ct)
    {
        var col = await GetCollectionAsync(orgId, collectionId, ct);
        if (col is null) return false;

        StageDeleteCollection(session, collectionId);
        return true;
    }

    /// <summary>
    /// Updates embeddings on chunks of <paramref name="documentId"/> only if the document still exists
    /// and its <see cref="KnowledgeDocument.ContentHash"/> still matches <paramref name="contentHash"/>.
    /// </summary>
    public async Task<bool> UpdateChunkEmbeddingsAsync(
        IDocumentSession session,
        Guid orgId,
        Guid documentId,
        string contentHash,
        string embeddingKey,
        IReadOnlyDictionary<Guid, float[]> embeddings,
        CancellationToken ct)
    {
        var doc = await GetDocumentAsync(orgId, documentId, ct);
        if (doc is null || !string.Equals(doc.ContentHash, contentHash, StringComparison.Ordinal))
            return false;

        var chunks = await GetChunksForDocumentAsync(orgId, documentId, ct);
        foreach (var chunk in chunks)
        {
            if (embeddings.TryGetValue(chunk.Id, out var vec))
            {
                chunk.Embedding = vec;
                chunk.EmbeddingKey = embeddingKey;
                session.Store(chunk);
            }
        }
        return true;
    }

    private Task RecomputeCollectionStatsAsync(
        IDocumentSession session,
        Guid orgId,
        Guid collectionId,
        KnowledgeDocument pendingDoc,
        bool deleted,
        DateTimeOffset now,
        CancellationToken ct) =>
        RecalculateCollectionStatsAsync(
            session,
            orgId,
            collectionId,
            deleted ? [] : [pendingDoc],
            deleted ? new HashSet<Guid> { pendingDoc.Id } : new HashSet<Guid>(),
            now,
            ct);

    /// <summary>
    /// Recomputes <see cref="KnowledgeCollection"/> counts from persisted documents merged with pending
    /// in-session upserts and deletes so stats stay accurate in a single unit of work without intermediate saves.
    /// </summary>
    public async Task RecalculateCollectionStatsAsync(
        IDocumentSession session,
        Guid orgId,
        Guid collectionId,
        IReadOnlyList<KnowledgeDocument> pendingUpserts,
        IReadOnlySet<Guid> pendingDeleteIds,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var col = await session.LoadAsync<KnowledgeCollection>(collectionId, ct);
        if (col is null || col.OrgId != orgId) return;

        var existingDocs = await q.Query<KnowledgeDocument>()
            .Where(d => d.OrgId == orgId && d.CollectionId == collectionId)
            .Select(d => new { d.Id, d.ChunkCount, d.ByteCount })
            .ToListAsync(ct);

        var upsertsById = new Dictionary<Guid, KnowledgeDocument>(pendingUpserts.Count);
        foreach (var doc in pendingUpserts)
            upsertsById[doc.Id] = doc;

        var docCount = 0;
        var chunkCount = 0;
        long totalBytes = 0;

        foreach (var d in existingDocs)
        {
            if (pendingDeleteIds.Contains(d.Id) || upsertsById.ContainsKey(d.Id))
                continue;

            docCount++;
            chunkCount += d.ChunkCount;
            totalBytes += d.ByteCount;
        }

        foreach (var doc in upsertsById.Values)
        {
            if (pendingDeleteIds.Contains(doc.Id))
                continue;

            docCount++;
            chunkCount += doc.ChunkCount;
            totalBytes += doc.ByteCount;
        }

        col.DocumentCount = docCount;
        col.ChunkCount = chunkCount;
        col.TotalBytes = totalBytes;
        col.UpdatedAt = now;
        session.Store(col);
    }
}
