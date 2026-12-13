using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Agents;
using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;

namespace Meshstead.Tools.Knowledge;

/// <summary>
/// <c>knowledge_write</c>: creates knowledge collections and upserts/deletes documents with
/// turn-scoped approval (<c>TurnKey = $"knowledge-write:{slug}"</c>, <c>StandingKey = null</c>).
/// </summary>
public sealed class KnowledgeWriteTool : ITool
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private const string Schema = """
        {
          "type": "object",
          "required": ["action"],
          "properties": {
            "action": {
              "type": "string",
              "enum": ["create_collection", "upsert_doc", "delete_doc"],
              "description": "Operation to perform."
            },
            "slug": {
              "type": "string",
              "description": "For create_collection: lowercase slug (2–64 lowercase letters, digits, dashes)."
            },
            "name": {
              "type": "string",
              "description": "For create_collection: display name (1–100 characters)."
            },
            "description": {
              "type": "string",
              "description": "For create_collection: optional short description (up to 500 characters)."
            },
            "scope": {
              "type": "string",
              "enum": ["org", "group", "personal"],
              "description": "For create_collection: collection visibility scope (default org)."
            },
            "group_ids": {
              "type": "array",
              "items": { "type": "string" },
              "description": "For create_collection with scope=group: org group GUIDs."
            },
            "collection": {
              "type": "string",
              "description": "For upsert_doc / delete_doc: target collection slug or GUID."
            },
            "path": {
              "type": "string",
              "description": "For upsert_doc / delete_doc: relative document path (e.g. 'advancement/eagle-rank.md')."
            },
            "content": {
              "type": "string",
              "description": "For upsert_doc: document content (Obsidian-flavored Markdown supported)."
            },
            "title": {
              "type": "string",
              "description": "For upsert_doc: optional explicit title (overrides frontmatter/H1/filename)."
            },
            "content_type": {
              "type": "string",
              "description": "For upsert_doc: MIME type (default 'text/markdown')."
            },
            "source_url": {
              "type": ["string", "null"],
              "description": "For upsert_doc: optional source URL for provenance."
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        KnowledgeTools.Write,
        "Create a knowledge collection or write/delete documents in an existing collection (approval-gated).",
        Schema,
        ToolEffect.Write,
        TimeSpan.FromSeconds(30),
        Group: ToolGroups.Knowledge);

    private sealed record ValidatedPlan(
        string Action,
        string Slug,
        KnowledgeScopeKind ScopeKind,
        string? Name,
        string? Description,
        List<Guid> GroupIds,
        KnowledgeCollection? Collection,
        string? Path,
        string? Content,
        string? Title,
        string ContentType,
        string? SourceUrl,
        KnowledgeDocument? ExistingDoc);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        var p = plan!;
        var target = p.ScopeKind == KnowledgeScopeKind.Personal
            ? Scope.Person(ctx.Speaker)
            : Scope.Org(ctx.Org);

        var reason = p.Action switch
        {
            "create_collection" => $"Create {p.ScopeKind.ToString().ToLowerInvariant()} knowledge collection \"{p.Name}\" (slug: {p.Slug})",
            "upsert_doc" => $"{(p.ExistingDoc is null ? "Create" : "Update")} knowledge document \"{p.Path}\" in \"{p.Slug}\"",
            "delete_doc" => $"Delete knowledge document \"{p.Path}\" from \"{p.Slug}\"",
            _ => $"Write knowledge in \"{p.Slug}\"",
        };

        if (p.Action == "delete_doc")
            return new ApprovalNeed(reason, target);

        return new ApprovalNeed(reason, target)
        {
            TurnKey = $"knowledge-write:{p.Slug}",
            TurnLabel = $"Write knowledge in \"{p.Slug}\"",
            StandingKey = null,
        };
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = KnowledgeToolHelper.ResultVisibility(ctx);
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ToolResult.Fail(failure, vis);

        var p = plan!;
        var db = services.GetRequiredService<IDocumentStore>();
        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();

        await using var session = db.LightweightSession();
        var store = new KnowledgeStore(session);

        if (p.Action == "create_collection")
        {
            var col = new KnowledgeCollection
            {
                Id = Guid.NewGuid(),
                OrgId = ctx.Org.Value,
                Slug = p.Slug,
                Name = p.Name!,
                Description = p.Description ?? "",
                ScopeKind = p.ScopeKind,
                OwnerPersonId = p.ScopeKind == KnowledgeScopeKind.Personal ? ctx.Speaker.Value : null,
                GroupIds = p.ScopeKind == KnowledgeScopeKind.Group ? p.GroupIds : [],
                CreatedBy = ctx.Speaker.Value,
                CreatedAt = now,
                UpdatedAt = now,
            };
            KnowledgeStore.StoreCollection(session, col);
            await session.SaveChangesAsync(ct);

            return ToolResult.Ok(JsonSerializer.Serialize(new
            {
                action = "create_collection",
                id = col.Id,
                slug = col.Slug,
                name = col.Name,
                scope = col.ScopeKind.ToString().ToLowerInvariant(),
                group_ids = col.GroupIds,
            }, JsonOptions), vis);
        }

        if (p.Action == "upsert_doc")
        {
            var col = p.Collection!;
            var content = p.Content!;
            var fallbackTitle = System.IO.Path.GetFileNameWithoutExtension(p.Path!);
            if (string.IsNullOrWhiteSpace(fallbackTitle)) fallbackTitle = p.Path!;

            var isMarkdown = p.ContentType.Contains("markdown", StringComparison.OrdinalIgnoreCase);
            var parsed = isMarkdown
                ? ObsidianMarkdownParser.Parse(content, fallbackTitle)
                : new ParsedKnowledgeMarkdown(fallbackTitle, [], [], [], content);

            var title = !string.IsNullOrWhiteSpace(p.Title)
                ? p.Title!.Trim()
                : (!string.IsNullOrWhiteSpace(parsed.Title) ? parsed.Title! : fallbackTitle);

            var drafts = KnowledgeChunker.Chunk(parsed.Body);
            var existingDoc = p.ExistingDoc is not null
                ? await store.GetDocumentByPathAsync(ctx.Org.Value, col.Id, p.Path!, ct)
                : null;
            var doc = existingDoc ?? new KnowledgeDocument
            {
                Id = Guid.NewGuid(),
                OrgId = ctx.Org.Value,
                CollectionId = col.Id,
                Path = p.Path!,
            };
            doc.Title = title;
            doc.ContentType = p.ContentType;
            doc.SourceUrl = p.SourceUrl;
            doc.Content = content;
            doc.ContentHash = KnowledgeDocument.ComputeContentHash(content);
            doc.Tags = parsed.Tags;
            doc.Aliases = parsed.Aliases;
            doc.Links = parsed.Links;
            doc.ByteCount = Encoding.UTF8.GetByteCount(content);
            doc.UpdatedBy = ctx.Speaker.Value;

            await store.UpsertDocumentAsync(session, doc, drafts, now, ct);

            var embedMsg = new EmbedKnowledgeDocument(ctx.Org.Value, col.Id, doc.Id, doc.ContentHash);
            var outboxEnrolled = false;
            if (services.GetService<IServiceScopeFactory>() is { } scopeFactory)
            {
                await using var outboxScope = scopeFactory.CreateAsyncScope();
                if (outboxScope.ServiceProvider.GetService<Wolverine.Marten.IMartenOutbox>() is { } outbox)
                {
                    outbox.Enroll(session);
                    await outbox.PublishAsync(embedMsg);
                    await session.SaveChangesAsync(ct);
                    outboxEnrolled = true;
                }
            }

            if (!outboxEnrolled)
            {
                await session.SaveChangesAsync(ct);
                if (services.GetService<IMessageBus>() is { } bus)
                    await bus.PublishAsync(embedMsg);
            }

            KnowledgeWritebackResult? writeback = null;
            if (services.GetService<IKnowledgeWriteback>() is { } wb)
                writeback = await wb.TryWritebackAsync(col, doc, ct);

            return ToolResult.Ok(JsonSerializer.Serialize(new
            {
                action = "upsert_doc",
                collection = col.Slug,
                path = doc.Path,
                title = doc.Title,
                chunk_count = doc.ChunkCount,
                tags = doc.Tags,
                links = doc.Links,
                aliases = doc.Aliases,
                writeback = writeback is { Attempted: true }
                    ? new { succeeded = writeback.Succeeded, error = writeback.Error }
                    : null,
            }, JsonOptions), vis);
        }

        // delete_doc
        var deleted = await store.DeleteDocumentAsync(session, ctx.Org.Value, p.ExistingDoc!.Id, now, ct);
        if (!deleted)
            return ToolResult.Fail($"Document '{p.Path}' was not found in collection '{p.Slug}'.", vis);

        await session.SaveChangesAsync(ct);
        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            action = "delete_doc",
            collection = p.Slug,
            path = p.Path,
            deleted = true,
        }, JsonOptions), vis);
    }

    private static async Task<(ValidatedPlan? Plan, string? Failure)> ValidateAsync(
        string rawJson, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!McpManagementHelpers.TryParseObject(rawJson, out var root, out var parseErr))
            return (null, parseErr);

        if (McpManagementHelpers.FindForbiddenRawSecretProperty(root) is { } forbiddenProp)
            return (null, $"Raw secret property \"{forbiddenProp}\" is not allowed.");

        if (!McpManagementHelpers.TryGetOptionalString(root, "action", out var action, out var actErr) || action is null)
            return (null, actErr ?? "Parameter \"action\" is required (create_collection, upsert_doc, or delete_doc).");

        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        var store = services.GetRequiredService<KnowledgeStore>();
        var db = services.GetRequiredService<IDocumentStore>();

        if (string.Equals(action, "create_collection", StringComparison.Ordinal))
        {
            if (!McpManagementHelpers.TryGetOptionalString(root, "slug", out var rawSlug, out var slugErr) || rawSlug is null)
                return (null, slugErr ?? "Parameter \"slug\" is required for create_collection.");

            var slug = rawSlug.ToLowerInvariant();
            if (!KnowledgeCollection.IsValidSlug(slug))
                return (null, "Collection slug must be 2–64 lowercase letters, digits, or dashes.");

            if (!McpManagementHelpers.TryGetOptionalString(root, "name", out var name, out var nameErr) || name is null)
                return (null, nameErr ?? "Parameter \"name\" is required for create_collection.");
            if (name.Length > KnowledgeCollection.MaxNameLength)
                return (null, $"Collection name must be at most {KnowledgeCollection.MaxNameLength} characters.");

            if (!McpManagementHelpers.TryGetOptionalString(root, "description", out var description, out var descErr))
                return (null, descErr);
            if (description is not null && description.Length > KnowledgeCollection.MaxDescriptionLength)
                return (null, $"Collection description must be at most {KnowledgeCollection.MaxDescriptionLength} characters.");

            if (!McpManagementHelpers.TryGetOptionalString(root, "scope", out var rawScope, out var scopeErr))
                return (null, scopeErr);

            var scopeKind = (rawScope?.ToLowerInvariant()) switch
            {
                null or "org" => KnowledgeScopeKind.Org,
                "group" => KnowledgeScopeKind.Group,
                "personal" => KnowledgeScopeKind.Personal,
                _ => (KnowledgeScopeKind)(-1),
            };
            if (!Enum.IsDefined(scopeKind))
                return (null, "Parameter \"scope\" must be \"org\", \"group\", or \"personal\".");

            if (scopeKind != KnowledgeScopeKind.Personal && ctx.InitiatedBy.Any(i => i.Kind == InitiatorKind.Job))
                return (null, "Scheduled jobs cannot create Org or Group knowledge collections.");

            if (!McpManagementHelpers.TryGetOptionalStringList(root, "group_ids", out var rawGroupIds, out var grpListErr))
                return (null, grpListErr);

            var groupIds = new List<Guid>(rawGroupIds.Count);
            foreach (var rawGid in rawGroupIds)
            {
                if (!Guid.TryParse(rawGid, out var gid))
                    return (null, $"Invalid group GUID '{rawGid}' in \"group_ids\".");
                groupIds.Add(gid);
            }
            groupIds = groupIds.Distinct().ToList();

            if (scopeKind == KnowledgeScopeKind.Group)
            {
                if (groupIds.Count == 0)
                    return (null, "Parameter \"group_ids\" is required when scope is \"group\".");
                await using var q = db.QuerySession();
                if (await AgentValidation.CheckGroupsAsync(q, ctx.Org.Value, groupIds, ct) is { } grpErr)
                    return (null, grpErr);
            }

            var ownerPersonId = scopeKind == KnowledgeScopeKind.Personal ? ctx.Speaker.Value : (Guid?)null;
            if (!KnowledgeStore.CanCreateCollection(scopeKind, groupIds, ownerPersonId, ctx.Speaker, org))
                return (null, "You are not authorized to create a knowledge collection with this scope.");

            if (await store.GetCollectionBySlugAsync(ctx.Org.Value, slug, ct) is not null)
                return (null, $"A knowledge collection with slug '{slug}' already exists.");

            return (new ValidatedPlan(
                "create_collection",
                slug,
                scopeKind,
                name,
                description ?? "",
                groupIds,
                null,
                null,
                null,
                null,
                "text/markdown",
                null,
                null), null);
        }

        if (action is not ("upsert_doc" or "delete_doc"))
            return (null, "Parameter \"action\" must be \"create_collection\", \"upsert_doc\", or \"delete_doc\".");

        if (!McpManagementHelpers.TryGetOptionalString(root, "collection", out var collectionIdOrSlug, out var colErr) || collectionIdOrSlug is null)
            return (null, colErr ?? $"Parameter \"collection\" is required for {action}.");

        var col = Guid.TryParse(collectionIdOrSlug, out var cid)
            ? await store.GetCollectionAsync(ctx.Org.Value, cid, ct)
            : await store.GetCollectionBySlugAsync(ctx.Org.Value, collectionIdOrSlug.ToLowerInvariant(), ct);

        if (col is null)
            return (null, $"Knowledge collection '{collectionIdOrSlug}' was not found.");

        if (col.ScopeKind != KnowledgeScopeKind.Personal && ctx.InitiatedBy.Any(i => i.Kind == InitiatorKind.Job))
            return (null, "Scheduled jobs cannot modify Org or Group knowledge collections.");

        if (!KnowledgeStore.CanManageCollection(col, ctx.Speaker, org))
            return (null, $"You are not authorized to write to knowledge collection '{col.Slug}'.");

        if (!McpManagementHelpers.TryGetOptionalString(root, "path", out var rawPath, out var pathArgErr) || rawPath is null)
            return (null, pathArgErr ?? $"Parameter \"path\" is required for {action}.");

        if (!KnowledgeDocument.TryNormalizePath(rawPath, out var path, out var pathErr))
            return (null, pathErr);

        var existingDoc = await store.GetDocumentByPathAsync(ctx.Org.Value, col.Id, path, ct);

        if (action == "delete_doc")
        {
            if (existingDoc is null)
                return (null, $"Document '{path}' was not found in collection '{col.Slug}'.");

            return (new ValidatedPlan(
                "delete_doc",
                col.Slug,
                col.ScopeKind,
                null,
                null,
                col.GroupIds,
                col,
                path,
                null,
                null,
                existingDoc.ContentType,
                null,
                existingDoc), null);
        }

        // upsert_doc
        if (!root.TryGetProperty("content", out var contentEl) || contentEl.ValueKind != JsonValueKind.String)
            return (null, "Parameter \"content\" must be a string for upsert_doc.");
        var content = contentEl.GetString() ?? "";
        if (Encoding.UTF8.GetByteCount(content) > KnowledgeDocument.MaxContentBytes)
            return (null, $"Document content exceeds the {KnowledgeDocument.MaxContentBytes / (1024 * 1024)} MB limit.");

        if (!McpManagementHelpers.TryGetOptionalString(root, "title", out var title, out var titleErr))
            return (null, titleErr);
        if (!McpManagementHelpers.TryGetOptionalString(root, "content_type", out var contentType, out var ctErr))
            return (null, ctErr);
        if (!McpManagementHelpers.TryGetOptionalString(root, "source_url", out var sourceUrl, out var urlErr))
            return (null, urlErr);

        return (new ValidatedPlan(
            "upsert_doc",
            col.Slug,
            col.ScopeKind,
            null,
            null,
            col.GroupIds,
            col,
            path,
            content,
            title,
            contentType ?? "text/markdown",
            sourceUrl,
            existingDoc), null);
    }
}
