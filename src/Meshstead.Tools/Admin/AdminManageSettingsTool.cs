using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Marten;
using Meshstead.Agents;
using Meshstead.Knowledge;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;

namespace Meshstead.Tools.Admin;

/// <summary>
/// <c>admin_manage_settings</c>: updates non-secret organization settings (embeddings, knowledge re-embedding,
/// external memory, and knowledge collections) with explicit single-call admin approval.
/// Never accepts raw API keys, tokens, or secrets.
/// </summary>
public sealed partial class AdminManageSettingsTool : ITool
{
    public const string Name = "admin_manage_settings";
    public const string Group = AdminManageAgentTool.Group;

    [GeneratedRegex("[^a-z0-9-]+")]
    private static partial Regex NonSlugRun();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex ValidMcpArgRegex();

    private static readonly HashSet<string> ForbiddenSecretKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "api_key", "apikey", "secret", "token", "password", "protected_key", "encrypted_api_key", "client_secret",
    };

    private const string Schema = """
        {
          "type": "object",
          "required": ["target"],
          "properties": {
            "target": {
              "type": "string",
              "enum": ["embeddings", "reembed_knowledge", "external_memory", "knowledge_collection"],
              "description": "Which non-secret org setting to update."
            },
            "enabled": {
              "type": "boolean",
              "description": "For embeddings: whether semantic embeddings are enabled."
            },
            "provider": {
              "type": "string",
              "description": "For embeddings: configured provider id."
            },
            "model": {
              "type": "string",
              "description": "For embeddings: embedding model id."
            },
            "collection_id": {
              "type": ["string", "null"],
              "description": "For reembed_knowledge (optional) or knowledge_collection update (required): collection GUID or slug."
            },
            "mode": {
              "type": "string",
              "enum": ["augment", "replace_recall"],
              "description": "For external_memory: recall mode."
            },
            "isolate_private_by_agent": {
              "type": "boolean",
              "description": "For external_memory: isolate private 1:1 banks per agent."
            },
            "timeout_seconds": {
              "type": "integer",
              "description": "For external_memory: request timeout in seconds (1–30)."
            },
            "mcp_server_slug": {
              "type": ["string", "null"],
              "description": "For external_memory: configured MCP server slug (sets provider kind to Mcp)."
            },
            "mcp_recall_tool": {
              "type": ["string", "null"],
              "description": "For external_memory: MCP tool name for recall."
            },
            "mcp_recall_query_arg": {
              "type": ["string", "null"],
              "description": "For external_memory: MCP argument name for recall query."
            },
            "mcp_retain_tool": {
              "type": ["string", "null"],
              "description": "For external_memory: MCP tool name for retain."
            },
            "mcp_retain_text_arg": {
              "type": ["string", "null"],
              "description": "For external_memory: MCP argument name for retain text."
            },
            "mcp_scope_arg": {
              "type": ["string", "null"],
              "description": "For external_memory: MCP argument name for scope/bank."
            },
            "action": {
              "type": "string",
              "enum": ["create", "update"],
              "description": "For knowledge_collection: create or update."
            },
            "slug": {
              "type": "string",
              "description": "For knowledge_collection create: optional URL slug."
            },
            "name": {
              "type": "string",
              "description": "For knowledge_collection: display name."
            },
            "description": {
              "type": ["string", "null"],
              "description": "For knowledge_collection: description."
            },
            "scope_kind": {
              "type": "string",
              "enum": ["org", "group"],
              "description": "For knowledge_collection: org or group visibility."
            },
            "group_ids": {
              "type": "array",
              "items": { "type": "string" },
              "description": "For knowledge_collection with group scope: OrgGroup GUIDs."
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Update non-secret organization settings (embeddings, knowledge re-embedding, external memory, or knowledge collections). Requires explicit admin approval.",
        Schema,
        ToolEffect.Write,
        ToolLimits.Ordinary,
        Group: Group);

    private sealed record EmbeddingsPlan(bool Enabled, string? Provider, string? Model);

    private sealed record ReembedPlan(KnowledgeCollection? Collection);

    private sealed record ExternalMemoryPlan(
        ExternalMemoryMode? Mode,
        bool? IsolatePrivateByAgent,
        int? TimeoutSeconds,
        bool HasMcpServerSlug,
        string? McpServerSlug,
        bool HasMcpRecallTool,
        string? McpRecallTool,
        bool HasMcpRecallQueryArg,
        string? McpRecallQueryArg,
        bool HasMcpRetainTool,
        string? McpRetainTool,
        bool HasMcpRetainTextArg,
        string? McpRetainTextArg,
        bool HasMcpScopeArg,
        string? McpScopeArg);

    private sealed record KnowledgeCollectionPlan(
        bool IsCreate,
        KnowledgeCollection? Existing,
        string? Slug,
        string? Name,
        bool HasDescription,
        string? Description,
        KnowledgeScopeKind? ScopeKind,
        List<Guid>? GroupIds);

    private sealed record ValidatedPlan(
        string Target,
        Person Admin,
        EmbeddingsPlan? Embeddings,
        ReembedPlan? Reembed,
        ExternalMemoryPlan? ExternalMemory,
        KnowledgeCollectionPlan? KnowledgeCollection);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        return new ApprovalNeed(BuildSummary(plan!), Scope.Org(ctx.Org));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Workspaces.For(ctx).Scope);
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ToolResult.Fail(failure, vis);

        var p = plan!;
        var db = services.GetRequiredService<IDocumentStore>();
        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();

        switch (p.Target)
        {
            case "embeddings":
            {
                var ep = p.Embeddings!;
                if (ep.Enabled)
                {
                    try
                    {
                        await using var conn = db.Storage.Database.CreateConnection();
                        await conn.OpenAsync(ct);
                        await using var sql = conn.CreateCommand();
                        sql.CommandText = "CREATE EXTENSION IF NOT EXISTS vector;";
                        await sql.ExecuteNonQueryAsync(ct);
                    }
                    catch (PostgresException)
                    {
                        return ToolResult.Fail("PostgreSQL pgvector extension is not installed on this database.", vis);
                    }
                }

                await using var session = db.LightweightSession();
                var config = await session.LoadAsync<EmbeddingConfig>(ctx.Org.Value, ct)
                    ?? new EmbeddingConfig { OrgId = ctx.Org.Value };
                config.Disabled = !ep.Enabled;
                config.Provider = ep.Enabled ? ep.Provider : null;
                config.Model = ep.Enabled ? ep.Model : null;
                config.UpdatedAt = now;
                config.UpdatedBy = p.Admin.Id;
                session.Store(config);
                await session.SaveChangesAsync(ct);

                services.GetService<IEmbeddingCacheInvalidator>()?.InvalidateCache();

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    target = "embeddings",
                    enabled = !config.Disabled,
                    provider = config.Provider,
                    model = config.Model,
                }, AdminToolHelpers.JsonOptions), vis);
            }
            case "reembed_knowledge":
            {
                var knowledge = services.GetRequiredService<KnowledgeStore>();
                var collections = p.Reembed!.Collection is { } single
                    ? [single]
                    : await knowledge.ListAllCollectionsInOrgAsync(ctx.Org.Value, ct);

                var messages = new List<EmbedKnowledgeDocument>();
                var collectionsQueued = 0;
                foreach (var col in collections)
                {
                    var manifest = await knowledge.ListDocumentManifestAsync(ctx.Org.Value, col.Id, ct);
                    if (manifest.Count == 0) continue;
                    collectionsQueued++;
                    foreach (var (docId, _, contentHash) in manifest)
                        messages.Add(new EmbedKnowledgeDocument(ctx.Org.Value, col.Id, docId, contentHash));
                }

                if (messages.Count > 0)
                {
                    var outboxEnrolled = false;
                    if (services.GetService<IServiceScopeFactory>() is { } scopeFactory)
                    {
                        await using var outboxScope = scopeFactory.CreateAsyncScope();
                        if (outboxScope.ServiceProvider.GetService<Wolverine.Marten.IMartenOutbox>() is { } outbox)
                        {
                            await using var session = db.LightweightSession();
                            outbox.Enroll(session);
                            foreach (var msg in messages)
                                await outbox.PublishAsync(msg);
                            await session.SaveChangesAsync(ct);
                            outboxEnrolled = true;
                        }
                    }

                    if (!outboxEnrolled)
                    {
                        var bus = services.GetRequiredService<IMessageBus>();
                        foreach (var msg in messages)
                            await bus.PublishAsync(msg);
                    }
                }

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    target = "reembed_knowledge",
                    collections_queued = collectionsQueued,
                    documents_queued = messages.Count,
                }, AdminToolHelpers.JsonOptions), vis);
            }
            case "external_memory":
            {
                var em = p.ExternalMemory!;
                await using var session = db.LightweightSession();
                var config = await session.LoadAsync<ExternalMemoryConfig>(ctx.Org.Value, ct)
                    ?? new ExternalMemoryConfig { OrgId = ctx.Org.Value };

                if (em.Mode is { } mode) config.Mode = mode;
                if (em.IsolatePrivateByAgent is { } iso) config.IsolatePrivateByAgent = iso;
                if (em.TimeoutSeconds is { } timeout) config.TimeoutSeconds = timeout;
                if (em.HasMcpServerSlug)
                {
                    config.McpServerSlug = em.McpServerSlug;
                    if (!string.IsNullOrEmpty(em.McpServerSlug))
                        config.ProviderKind = ExternalMemoryProviderKind.Mcp;
                }
                if (em.HasMcpRecallTool) config.McpRecallTool = em.McpRecallTool;
                if (em.HasMcpRecallQueryArg) config.McpRecallQueryArg = em.McpRecallQueryArg;
                if (em.HasMcpRetainTool) config.McpRetainTool = em.McpRetainTool;
                if (em.HasMcpRetainTextArg) config.McpRetainTextArg = em.McpRetainTextArg;
                if (em.HasMcpScopeArg) config.McpScopeArg = em.McpScopeArg;

                config.UpdatedAt = now;
                config.UpdatedBy = p.Admin.Id;
                session.Store(config);
                await session.SaveChangesAsync(ct);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    target = "external_memory",
                    provider_kind = config.ProviderKind.ToString(),
                    mode = config.Mode.ToString(),
                    isolate_private_by_agent = config.IsolatePrivateByAgent,
                    timeout_seconds = config.TimeoutSeconds,
                    mcp_server_slug = config.McpServerSlug,
                    mcp_recall_tool = config.McpRecallTool,
                    mcp_recall_query_arg = config.McpRecallQueryArg,
                    mcp_retain_tool = config.McpRetainTool,
                    mcp_retain_text_arg = config.McpRetainTextArg,
                    mcp_scope_arg = config.McpScopeArg,
                }, AdminToolHelpers.JsonOptions), vis);
            }
            case "knowledge_collection":
            {
                var kc = p.KnowledgeCollection!;
                await using var session = db.LightweightSession();
                KnowledgeCollection col;
                if (kc.IsCreate)
                {
                    var scopeKind = kc.ScopeKind ?? KnowledgeScopeKind.Org;
                    col = new KnowledgeCollection
                    {
                        Id = Guid.NewGuid(),
                        OrgId = ctx.Org.Value,
                        Slug = kc.Slug!,
                        Name = kc.Name!,
                        Description = kc.Description ?? "",
                        ScopeKind = scopeKind,
                        GroupIds = scopeKind == KnowledgeScopeKind.Group ? (kc.GroupIds ?? []) : [],
                        CreatedBy = p.Admin.Id,
                        CreatedAt = now,
                        UpdatedAt = now,
                    };
                    session.Insert(col);
                }
                else
                {
                    var knowledge = services.GetRequiredService<KnowledgeStore>();
                    col = (await knowledge.GetCollectionAsync(ctx.Org.Value, kc.Existing!.Id, ct))!;
                    if (kc.Name is not null) col.Name = kc.Name;
                    if (kc.HasDescription) col.Description = kc.Description ?? "";
                    if (kc.ScopeKind is { } sk) col.ScopeKind = sk;
                    if (kc.GroupIds is not null)
                        col.GroupIds = col.ScopeKind == KnowledgeScopeKind.Group ? kc.GroupIds : [];
                    else if (col.ScopeKind == KnowledgeScopeKind.Org)
                        col.GroupIds = [];
                    col.UpdatedAt = now;
                    session.Store(col);
                }
                await session.SaveChangesAsync(ct);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    target = "knowledge_collection",
                    action = kc.IsCreate ? "create" : "update",
                    id = col.Id,
                    slug = col.Slug,
                    name = col.Name,
                    description = col.Description,
                    scope_kind = col.ScopeKind.ToString(),
                    group_ids = col.GroupIds,
                }, AdminToolHelpers.JsonOptions), vis);
            }
            default:
                return ToolResult.Fail($"Unsupported target '{p.Target}'.", vis);
        }
    }

    private static async Task<(ValidatedPlan? Plan, string? Failure)> ValidateAsync(
        string rawJson, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!AdminToolHelpers.TryParseObject(rawJson, out var root, out var parseErr))
            return (null, parseErr);

        foreach (var prop in root.EnumerateObject())
        {
            if (ForbiddenSecretKeys.Contains(prop.Name))
                return (null, $"Secret parameter \"{prop.Name}\" is not allowed in admin_manage_settings.");
        }

        var db = services.GetRequiredService<IDocumentStore>();
        await using var q = db.QuerySession();

        var (admin, authError) = await AdminToolHelpers.AuthorizeActiveAdminAsync(ctx, q, "manage organization settings", ct);
        if (authError is not null)
            return (null, authError);

        if (!AdminToolHelpers.TryGetRequiredString(root, "target", out var target, out var targetErr))
            return (null, targetErr);

        switch (target)
        {
            case "embeddings":
            {
                if (!AdminToolHelpers.TryGetOptionalBool(root, "enabled", out var hasEnabled, out var enabled, out var enErr))
                    return (null, enErr);
                if (!hasEnabled || enabled is null)
                    return (null, "Parameter \"enabled\" (boolean) is required for target \"embeddings\".");

                string? provider = null;
                string? model = null;
                if (enabled.Value)
                {
                    if (!AdminToolHelpers.TryGetRequiredString(root, "provider", out var prov, out var provErr))
                        return (null, provErr);
                    if (!AdminToolHelpers.TryGetRequiredString(root, "model", out var mod, out var modErr))
                        return (null, modErr);
                    if (mod.Length > EmbeddingConfig.MaxModelLength || mod.Any(c => c <= ' ' || c >= '\u007f'))
                        return (null, $"Embedding model id must be 1–{EmbeddingConfig.MaxModelLength} printable non-whitespace characters.");

                    var providers = services.GetRequiredService<IAgentProviderCatalog>();
                    if (!await providers.HasProviderAsync(prov, ct))
                        return (null, $"Provider '{prov}' is not configured.");

                    provider = prov;
                    model = mod;
                }

                return (new ValidatedPlan(target, admin!, new EmbeddingsPlan(enabled.Value, provider, model), null, null, null), null);
            }
            case "reembed_knowledge":
            {
                if (!AdminToolHelpers.TryGetOptionalString(root, "collection_id", out _, out var colIdRaw, out var colErr))
                    return (null, colErr);

                KnowledgeCollection? col = null;
                if (!string.IsNullOrWhiteSpace(colIdRaw))
                {
                    var knowledge = services.GetRequiredService<KnowledgeStore>();
                    var trimmed = colIdRaw.Trim();
                    col = Guid.TryParse(trimmed, out var cid)
                        ? await knowledge.GetCollectionAsync(ctx.Org.Value, cid, ct)
                        : await knowledge.GetCollectionBySlugAsync(ctx.Org.Value, trimmed.ToLowerInvariant(), ct);
                    if (col is null)
                        return (null, $"Knowledge collection '{trimmed}' does not exist in this organization.");
                }

                return (new ValidatedPlan(target, admin!, null, new ReembedPlan(col), null, null), null);
            }
            case "external_memory":
            {
                if (!AdminToolHelpers.TryGetOptionalString(root, "mode", out var hasMode, out var rawMode, out var modeErr))
                    return (null, modeErr);
                ExternalMemoryMode? mode = null;
                if (hasMode && rawMode is not null)
                {
                    mode = rawMode.Trim().ToLowerInvariant() switch
                    {
                        "augment" => ExternalMemoryMode.Augment,
                        "replace_recall" or "replacerecall" => ExternalMemoryMode.ReplaceRecall,
                        _ => null,
                    };
                    if (mode is null)
                        return (null, "Parameter \"mode\" must be \"augment\" or \"replace_recall\".");
                }

                if (!AdminToolHelpers.TryGetOptionalBool(root, "isolate_private_by_agent", out _, out var isolate, out var isoErr))
                    return (null, isoErr);
                if (!AdminToolHelpers.TryGetOptionalInt(root, "timeout_seconds", out var hasTimeout, out var timeout, out var toErr))
                    return (null, toErr);
                if (hasTimeout && timeout is { } t && (t < ExternalMemoryConfig.MinTimeoutSeconds || t > ExternalMemoryConfig.MaxTimeoutSeconds))
                    return (null, $"Parameter \"timeout_seconds\" must be between {ExternalMemoryConfig.MinTimeoutSeconds} and {ExternalMemoryConfig.MaxTimeoutSeconds}.");

                if (!AdminToolHelpers.TryGetOptionalString(root, "mcp_server_slug", out var hasSlug, out var slug, out var slugErr))
                    return (null, slugErr);
                if (!AdminToolHelpers.TryGetOptionalString(root, "mcp_recall_tool", out var hasRecallTool, out var recallTool, out var rtErr))
                    return (null, rtErr);
                if (!AdminToolHelpers.TryGetOptionalString(root, "mcp_recall_query_arg", out var hasRecallArg, out var recallArg, out var rqaErr))
                    return (null, rqaErr);
                if (!AdminToolHelpers.TryGetOptionalString(root, "mcp_retain_tool", out var hasRetainTool, out var retainTool, out var retErr))
                    return (null, retErr);
                if (!AdminToolHelpers.TryGetOptionalString(root, "mcp_retain_text_arg", out var hasRetainArg, out var retainArg, out var rtaErr))
                    return (null, rtaErr);
                if (!AdminToolHelpers.TryGetOptionalString(root, "mcp_scope_arg", out var hasScopeArg, out var scopeArg, out var saErr))
                    return (null, saErr);

                foreach (var (argName, argVal) in new[]
                {
                    ("mcp_recall_query_arg", recallArg),
                    ("mcp_retain_text_arg", retainArg),
                    ("mcp_scope_arg", scopeArg),
                })
                {
                    if (!string.IsNullOrWhiteSpace(argVal) && !ValidMcpArgRegex().IsMatch(argVal.Trim()))
                        return (null, $"Parameter \"{argName}\" must be 1–64 characters using letters, digits, '_', or '-'.");
                }

                McpServer? server = null;
                var normalizedSlug = string.IsNullOrWhiteSpace(slug) ? null : slug.Trim();
                if (normalizedSlug is not null)
                {
                    var mcpStore = services.GetRequiredService<McpServerStore>();
                    server = await mcpStore.FindBySlugAsync(ctx.Org, normalizedSlug, ct);
                    if (server is null)
                        return (null, $"MCP server '{normalizedSlug}' does not exist in this organization.");
                }
                else if (hasRecallTool || hasRetainTool)
                {
                    var existing = await q.LoadAsync<ExternalMemoryConfig>(ctx.Org.Value, ct);
                    if (!string.IsNullOrWhiteSpace(existing?.McpServerSlug))
                    {
                        var mcpStore = services.GetRequiredService<McpServerStore>();
                        server = await mcpStore.FindBySlugAsync(ctx.Org, existing.McpServerSlug, ct);
                    }
                }

                if (server is not null)
                {
                    if (!string.IsNullOrWhiteSpace(recallTool) && !server.Tools.Any(x => string.Equals(x.RemoteName, recallTool.Trim(), StringComparison.Ordinal)))
                        return (null, $"Recall tool '{recallTool.Trim()}' was not found on MCP server '{server.Slug}'.");
                    if (!string.IsNullOrWhiteSpace(retainTool) && !server.Tools.Any(x => string.Equals(x.RemoteName, retainTool.Trim(), StringComparison.Ordinal)))
                        return (null, $"Retain tool '{retainTool.Trim()}' was not found on MCP server '{server.Slug}'.");
                }

                var emPlan = new ExternalMemoryPlan(
                    mode,
                    isolate,
                    timeout,
                    hasSlug,
                    normalizedSlug,
                    hasRecallTool,
                    string.IsNullOrWhiteSpace(recallTool) ? null : recallTool.Trim(),
                    hasRecallArg,
                    string.IsNullOrWhiteSpace(recallArg) ? null : recallArg.Trim(),
                    hasRetainTool,
                    string.IsNullOrWhiteSpace(retainTool) ? null : retainTool.Trim(),
                    hasRetainArg,
                    string.IsNullOrWhiteSpace(retainArg) ? null : retainArg.Trim(),
                    hasScopeArg,
                    string.IsNullOrWhiteSpace(scopeArg) ? null : scopeArg.Trim());

                return (new ValidatedPlan(target, admin!, null, null, emPlan, null), null);
            }
            case "knowledge_collection":
            {
                if (!AdminToolHelpers.TryGetRequiredString(root, "action", out var action, out var actErr))
                    return (null, actErr);
                if (action is not ("create" or "update"))
                    return (null, "Parameter \"action\" must be \"create\" or \"update\" for target \"knowledge_collection\".");

                var isCreate = action == "create";
                var knowledge = services.GetRequiredService<KnowledgeStore>();
                KnowledgeCollection? existing = null;
                if (!isCreate)
                {
                    if (!AdminToolHelpers.TryGetRequiredString(root, "collection_id", out var colIdRaw, out var cidErr))
                        return (null, cidErr);
                    existing = Guid.TryParse(colIdRaw, out var cid)
                        ? await knowledge.GetCollectionAsync(ctx.Org.Value, cid, ct)
                        : await knowledge.GetCollectionBySlugAsync(ctx.Org.Value, colIdRaw.ToLowerInvariant(), ct);
                    if (existing is null)
                        return (null, $"Knowledge collection '{colIdRaw}' does not exist in this organization.");
                }

                if (!AdminToolHelpers.TryGetOptionalString(root, "name", out var hasName, out var rawName, out var nameErr))
                    return (null, nameErr);
                if (isCreate && (!hasName || string.IsNullOrWhiteSpace(rawName)))
                    return (null, "Parameter \"name\" is required to create a knowledge collection.");
                string? name = null;
                if (hasName)
                {
                    if (string.IsNullOrWhiteSpace(rawName))
                        return (null, "Collection name cannot be empty.");
                    name = rawName.Trim();
                    if (name.Length > KnowledgeCollection.MaxNameLength)
                        return (null, $"Collection name must be at most {KnowledgeCollection.MaxNameLength} characters.");
                }

                string? slug = null;
                if (isCreate)
                {
                    if (!AdminToolHelpers.TryGetOptionalString(root, "slug", out var hasSlug, out var rawSlug, out var slugErr))
                        return (null, slugErr);
                    slug = hasSlug && !string.IsNullOrWhiteSpace(rawSlug)
                        ? rawSlug.Trim().ToLowerInvariant()
                        : SlugifyCollection(name!);
                    if (!KnowledgeCollection.IsValidSlug(slug))
                        return (null, "Collection slug must be 2–64 lowercase letters, digits, or hyphens.");
                    if (await knowledge.GetCollectionBySlugAsync(ctx.Org.Value, slug, ct) is not null)
                        return (null, $"A knowledge collection with slug '{slug}' already exists in this organization.");
                }

                if (!AdminToolHelpers.TryGetOptionalString(root, "description", out var hasDesc, out var desc, out var descErr))
                    return (null, descErr);
                if (hasDesc && desc is { Length: > KnowledgeCollection.MaxDescriptionLength })
                    return (null, $"Collection description must be at most {KnowledgeCollection.MaxDescriptionLength} characters.");

                if (!AdminToolHelpers.TryGetOptionalString(root, "scope_kind", out var hasScope, out var rawScope, out var scopeErr))
                    return (null, scopeErr);
                KnowledgeScopeKind? scopeKind = null;
                if (hasScope && rawScope is not null)
                {
                    scopeKind = rawScope.Trim().ToLowerInvariant() switch
                    {
                        "org" => KnowledgeScopeKind.Org,
                        "group" => KnowledgeScopeKind.Group,
                        _ => null,
                    };
                    if (scopeKind is null)
                        return (null, "Parameter \"scope_kind\" must be \"org\" or \"group\".");
                }

                if (!AdminToolHelpers.TryGetOptionalGuidList(root, "group_ids", out var hasGroups, out var groupIds, out var grpErr))
                    return (null, grpErr);
                if (hasGroups && groupIds.Count > 0)
                {
                    var foundGroups = await q.Query<OrgGroup>()
                        .Where(g => g.OrgId == ctx.Org.Value && groupIds.Contains(g.Id))
                        .Select(g => g.Id)
                        .ToListAsync(ct);
                    var foundSet = foundGroups.ToHashSet();
                    var missing = groupIds.FirstOrDefault(id => !foundSet.Contains(id));
                    if (missing != Guid.Empty)
                        return (null, $"Group '{missing}' does not exist in this organization.");
                }

                var kcPlan = new KnowledgeCollectionPlan(
                    isCreate,
                    existing,
                    slug,
                    name,
                    hasDesc,
                    desc?.Trim(),
                    scopeKind,
                    hasGroups ? groupIds : null);

                return (new ValidatedPlan(target, admin!, null, null, null, kcPlan), null);
            }
            default:
                return (null, "Parameter \"target\" must be one of: embeddings, reembed_knowledge, external_memory, knowledge_collection.");
        }
    }

    private static string SlugifyCollection(string name)
    {
        var slug = NonSlugRun().Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');
        return slug.Length > KnowledgeCollection.MaxSlugLength ? slug[..KnowledgeCollection.MaxSlugLength].TrimEnd('-') : slug;
    }

    private static string BuildSummary(ValidatedPlan p)
    {
        var sb = new StringBuilder();
        switch (p.Target)
        {
            case "embeddings":
                sb.Append(p.Embeddings!.Enabled
                    ? $"Enable embeddings ({p.Embeddings.Provider}/{p.Embeddings.Model})"
                    : "Disable embeddings");
                break;
            case "reembed_knowledge":
                sb.Append(p.Reembed!.Collection is { } col
                    ? $"Re-embed knowledge collection \"{col.Name}\" ({col.Slug})"
                    : "Re-embed all knowledge collections in the organization");
                break;
            case "external_memory":
                sb.Append("Update external memory settings");
                if (p.ExternalMemory!.Mode is { } mode) sb.Append($"\nMode: {mode}");
                if (p.ExternalMemory.McpServerSlug is not null) sb.Append($"\nMCP server: {p.ExternalMemory.McpServerSlug}");
                if (p.ExternalMemory.McpRecallTool is not null) sb.Append($"\nRecall tool: {p.ExternalMemory.McpRecallTool}");
                if (p.ExternalMemory.McpRetainTool is not null) sb.Append($"\nRetain tool: {p.ExternalMemory.McpRetainTool}");
                break;
            case "knowledge_collection":
                var kc = p.KnowledgeCollection!;
                sb.Append(kc.IsCreate
                    ? $"Create knowledge collection \"{kc.Name}\" ({kc.Slug})"
                    : $"Update knowledge collection \"{kc.Existing!.Name}\" ({kc.Existing.Slug})");
                break;
        }
        return sb.ToString();
    }
}
