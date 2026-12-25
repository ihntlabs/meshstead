using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Agents;
using Meshstead.Knowledge;
using Meshstead.Orgs;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Admin;

/// <summary>
/// <c>admin_manage_agent</c>: creates or updates an org <see cref="AgentDefinition"/> with explicit single-call
/// admin approval (<see cref="ApprovalNeed"/> with <c>TurnKey = null</c> and <c>StandingKey = null</c>).
/// </summary>
public sealed class AdminManageAgentTool : ITool
{
    public const string Name = "admin_manage_agent";
    public const string Group = "Admin";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private const string Schema = """
        {
          "type": "object",
          "required": ["action", "id"],
          "properties": {
            "action": {
              "type": "string",
              "enum": ["create", "update"],
              "description": "Whether to create a new agent or update an existing agent in this organization."
            },
            "id": {
              "type": "string",
              "description": "Agent slug id (lowercase letter followed by 1–31 lowercase letters, digits, or dashes)."
            },
            "display_name": {
              "type": "string",
              "description": "Display name (1–100 characters). Required for create; optional for update."
            },
            "soul": {
              "type": "string",
              "description": "System persona / SOUL.md markdown instructions (up to 100,000 characters)."
            },
            "role": {
              "type": "string",
              "description": "One-line role summary (up to 160 characters) shown to other agents in shared rooms."
            },
            "provider": {
              "type": "string",
              "description": "Configured provider name. Required for create; optional for update."
            },
            "model": {
              "type": "string",
              "description": "Model id offered by the provider. Required for create; optional for update."
            },
            "tools": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Tool names this agent may call."
            },
            "context_window": {
              "type": ["integer", "null"],
              "description": "Context window override in tokens (1,000–2,000,000) or null for default."
            },
            "command_seconds": {
              "type": ["integer", "null"],
              "description": "Max seconds for a single long command (30–600) or null for default."
            },
            "tts_voice": {
              "type": ["string", "null"],
              "description": "Optional TTS voice id override (up to 128 characters) or null to clear."
            },
            "fallbacks": {
              "type": "array",
              "items": {
                "type": "object",
                "required": ["provider", "model"],
                "properties": {
                  "provider": { "type": "string" },
                  "model": { "type": "string" }
                }
              },
              "description": "Up to 2 outage backup provider/model pairs."
            },
            "escalation_model": {
              "type": ["object", "null"],
              "description": "Optional dedicated stronger provider/model pair for verification-gated escalation and manual retry (null clears).",
              "required": ["provider", "model"],
              "properties": {
                "provider": { "type": "string" },
                "model": { "type": "string" }
              }
            },
            "group_ids": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Org group GUIDs restricting visibility (empty = org-wide)."
            },
            "knowledge_collections": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Knowledge collection slugs or GUIDs this agent can access (empty = all readable collections in the turn)."
            },
            "memory_scope": {
              "type": "string",
              "enum": ["conversation", "shared"],
              "description": "Whether memories are isolated per conversation or shared across everyone who can use this agent."
            },
            "exclude_private_chats_from_shared_memory": {
              "type": "boolean",
              "description": "When memory_scope is 'shared', keeps private 1:1 chats from writing into the agent's shared memory."
            },
            "model_routing": {
              "type": ["object", "null"],
              "description": "Optional verification-gated local-first routing policy. Requires escalation_model when enabled.",
              "properties": {
                "enabled": { "type": "boolean" },
                "escalate_on_high_effort": { "type": "boolean" },
                "escalate_on_doom_loop": { "type": "boolean" },
                "escalate_on_verification_failure": { "type": "boolean" },
                "escalate_on_context_overflow": { "type": "boolean" },
                "escalate_on_complex_task": { "type": "boolean" },
                "use_advisor_before_escalation": { "type": "boolean" }
              }
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Create or update an organization agent definition (requires explicit admin approval).",
        Schema,
        ToolEffect.Destructive,
        ToolLimits.Ordinary,
        Group: Group);

    private sealed record ValidatedPlan(
        bool IsCreate,
        string Id,
        string DisplayName,
        string Soul,
        string Role,
        string Provider,
        string Model,
        List<string> Tools,
        int? ContextWindow,
        int? CommandSeconds,
        string? TtsVoice,
        List<ProviderChoice> Fallbacks,
        ProviderChoice? EscalationModel,
        List<Guid> GroupIds,
        List<Guid> KnowledgeCollectionIds,
        List<string> KnowledgeCollectionSlugs,
        AgentMemoryScope MemoryScope,
        bool ExcludePrivateChatsFromSharedMemory,
        ModelRoutingPolicy? ModelRouting,
        AgentDefinition? Existing);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        var summary = BuildSummary(plan!);
        return new ApprovalNeed(summary, Scope.Org(ctx.Org));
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

        await using var session = db.LightweightSession();
        AgentDefinition agent;
        if (p.IsCreate)
        {
            agent = new AgentDefinition
            {
                Id = p.Id,
                OrgId = ctx.Org.Value,
                DisplayName = p.DisplayName,
                Soul = p.Soul,
                Role = p.Role,
                Provider = p.Provider,
                Model = p.Model,
                Tools = p.Tools,
                ContextWindow = p.ContextWindow,
                CommandSeconds = p.CommandSeconds,
                TtsVoice = p.TtsVoice,
                Fallbacks = p.Fallbacks,
                EscalationModel = p.EscalationModel,
                GroupIds = p.GroupIds,
                KnowledgeCollectionIds = p.KnowledgeCollectionIds,
                MemoryScope = p.MemoryScope,
                ExcludePrivateChatsFromSharedMemory = p.ExcludePrivateChatsFromSharedMemory,
                ModelRouting = ModelRoutingPolicy.Normalize(p.ModelRouting),
            };
            session.Insert(agent);
        }
        else
        {
            agent = p.Existing!;
            agent.DisplayName = p.DisplayName;
            agent.Soul = p.Soul;
            agent.Role = p.Role;
            agent.Provider = p.Provider;
            agent.Model = p.Model;
            agent.Tools = p.Tools;
            agent.ContextWindow = p.ContextWindow;
            agent.CommandSeconds = p.CommandSeconds;
            agent.TtsVoice = p.TtsVoice;
            agent.Fallbacks = p.Fallbacks;
            agent.EscalationModel = p.EscalationModel;
            agent.GroupIds = p.GroupIds;
            agent.KnowledgeCollectionIds = p.KnowledgeCollectionIds;
            agent.MemoryScope = p.MemoryScope;
            agent.ExcludePrivateChatsFromSharedMemory = p.ExcludePrivateChatsFromSharedMemory;
            agent.ModelRouting = ModelRoutingPolicy.Normalize(p.ModelRouting);
            session.Store(agent);
        }

        session.Insert(AgentAudit.Of(
            ctx.Org.Value,
            agent.Id,
            p.IsCreate ? AgentAuditKind.Created : AgentAuditKind.Updated,
            ctx.Speaker.Value,
            now));

        await session.SaveChangesAsync(ct);

        var result = new
        {
            action = p.IsCreate ? "create" : "update",
            id = agent.Id,
            display_name = agent.DisplayName,
            role = agent.Role,
            provider = agent.Provider,
            model = agent.Model,
            tools = agent.Tools,
            context_window = agent.ContextWindow,
            command_seconds = agent.CommandSeconds,
            tts_voice = agent.TtsVoice,
            fallbacks = agent.Fallbacks.Select(f => new { provider = f.Provider, model = f.Model }).ToList(),
            escalation_model = agent.EscalationModel is { } esc ? new { provider = esc.Provider, model = esc.Model } : null,
            group_ids = agent.GroupIds,
            knowledge_collections = agent.KnowledgeCollectionIds,
            memory_scope = agent.MemoryScope.ToString(),
            exclude_private_chats_from_shared_memory = agent.ExcludePrivateChatsFromSharedMemory,
            model_routing = agent.ModelRouting,
        };
        return ToolResult.Ok(JsonSerializer.Serialize(result, JsonOptions), vis);
    }

    private static async Task<string?> AuthorizeActiveAdminAsync(TurnContext ctx, IQuerySession q, CancellationToken ct)
    {
        if (ctx.InitiatedBy.Any(i => i.Kind == InitiatorKind.Job))
            return "Scheduled jobs cannot create or update agents.";

        var person = await q.LoadAsync<Person>(ctx.Speaker.Value, ct);
        if (person is null || person.OrgId != ctx.Org.Value || person.Role != OrgRole.Admin || person.DisabledAt is not null)
            return "Only an active org admin can create or update agents.";

        return null;
    }

    private static async Task<(ValidatedPlan? Plan, string? Failure)> ValidateAsync(
        string rawJson, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryParseObject(rawJson, out var root, out var parseErr))
            return (null, parseErr);

        var db = services.GetRequiredService<IDocumentStore>();
        await using var q = db.QuerySession();

        if (await AuthorizeActiveAdminAsync(ctx, q, ct) is { } authError)
            return (null, authError);

        if (!TryGetRequiredString(root, "action", out var action, out var actionErr))
            return (null, actionErr);

        bool isCreate;
        if (string.Equals(action, "create", StringComparison.Ordinal))
            isCreate = true;
        else if (string.Equals(action, "update", StringComparison.Ordinal))
            isCreate = false;
        else
            return (null, "Parameter \"action\" must be \"create\" or \"update\".");

        if (!TryGetRequiredString(root, "id", out var rawId, out var idErr))
            return (null, idErr);
        if (!AgentId.TryParse(rawId, out var agentId))
            return (null, "An agent id is a lowercase slug: a letter, then 1-31 letters, digits or dashes.");

        var existing = await q.LoadAsync<AgentDefinition>(agentId.Value, ct);
        if (isCreate && existing is not null)
            return (null, $"An agent '{agentId.Value}' already exists.");
        if (!isCreate && (existing is null || existing.OrgId != ctx.Org.Value))
            return (null, $"No agent '{agentId.Value}' exists in this organization.");

        if (!TryReadStringField(root, "display_name", isCreate, existing?.DisplayName, trim: true, out var displayName, out var dnErr))
            return (null, dnErr);
        if (!TryReadOptionalText(root, "soul", existing?.Soul ?? "", trim: false, out var soul, out var soulErr))
            return (null, soulErr);
        if (!TryReadOptionalText(root, "role", existing?.Role ?? "", trim: true, out var role, out var roleErr))
            return (null, roleErr);
        if (!TryReadStringField(root, "provider", isCreate, existing?.Provider, trim: true, out var provider, out var provErr))
            return (null, provErr);
        if (!TryReadStringField(root, "model", isCreate, existing?.Model, trim: true, out var model, out var modelErr))
            return (null, modelErr);

        if (!TryReadTools(root, existing?.Tools, out var tools, out var toolsErr))
            return (null, toolsErr);
        if (!TryReadNullableInt(root, "context_window", existing?.ContextWindow, out var contextWindow, out var cwErr))
            return (null, cwErr);
        if (!TryReadNullableInt(root, "command_seconds", existing?.CommandSeconds, out var commandSeconds, out var csErr))
            return (null, csErr);
        if (!TryReadNullableString(root, "tts_voice", existing?.TtsVoice, out var ttsVoice, out var ttsErr))
            return (null, ttsErr);
        if (!TryReadFallbacks(root, existing?.Fallbacks, out var fallbacks, out var fbErr))
            return (null, fbErr);
        if (!TryReadEscalationModel(root, existing?.EscalationModel, out var escalationModel, out var escErr))
            return (null, escErr);
        if (!TryReadModelRouting(root, existing?.ModelRouting, out var modelRouting, out var mrErr))
            return (null, mrErr);
        if (!TryReadGroupIds(root, existing?.GroupIds, out var groupIds, out var grpErr))
            return (null, grpErr);
        if (!TryReadKnowledgeCollections(root, out var hasKnowledgeCollections, out var rawKnowledgeCollections, out var kcErr))
            return (null, kcErr);

        var memoryScope = existing?.MemoryScope ?? AgentMemoryScope.Conversation;
        if (root.TryGetProperty("memory_scope", out var msProp) && msProp.ValueKind != JsonValueKind.Null)
        {
            if (msProp.ValueKind != JsonValueKind.String
                || !Enum.TryParse<AgentMemoryScope>(msProp.GetString(), ignoreCase: true, out var parsedScope)
                || !Enum.IsDefined(parsedScope))
            {
                return (null, "Parameter \"memory_scope\" must be \"conversation\" or \"shared\".");
            }
            memoryScope = parsedScope;
        }

        var excludePrivateChats = existing?.ExcludePrivateChatsFromSharedMemory ?? false;
        if (root.TryGetProperty("exclude_private_chats_from_shared_memory", out var epProp) && epProp.ValueKind != JsonValueKind.Null)
        {
            if (epProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return (null, "Parameter \"exclude_private_chats_from_shared_memory\" must be a boolean.");
            excludePrivateChats = epProp.GetBoolean();
        }

        var providers = services.GetRequiredService<IAgentProviderCatalog>();
        var catalog = services.GetRequiredService<IToolCatalog>();
        var mcpServers = services.GetRequiredService<McpServerStore>();
        var extraTools = (await mcpServers.ListAsync(ctx.Org, ct))
            .SelectMany(s => s.Tools.Select(t => t.ToolName))
            .ToHashSet(StringComparer.Ordinal);

        var validationError =
            await AgentValidation.CheckAsync(displayName!, soul, role, provider!, model!, providers, tools, contextWindow, commandSeconds, catalog, ct, extraTools)
            ?? await AgentValidation.CheckModelAsync(provider!, model!, providers, ct)
            ?? await AgentValidation.CheckFallbacksAsync(provider!, model!, fallbacks, providers, ct)
            ?? await AgentValidation.CheckEscalationModelAsync(provider!, model!, escalationModel, providers, ct)
            ?? AgentValidation.CheckModelRouting(modelRouting, escalationModel)
            ?? AgentValidation.CheckTtsVoice(ttsVoice)
            ?? await AgentValidation.CheckGroupsAsync(q, ctx.Org.Value, groupIds, ct);

        if (validationError is not null)
            return (null, validationError);

        var knowledgeStore = services.GetRequiredService<KnowledgeStore>();
        List<Guid> knowledgeCollectionIds;
        var knowledgeCollectionSlugs = new List<string>();
        if (hasKnowledgeCollections)
        {
            knowledgeCollectionIds = [];
            var seenIds = new HashSet<Guid>();
            foreach (var identifier in rawKnowledgeCollections)
            {
                var col = Guid.TryParse(identifier, out var cid)
                    ? await knowledgeStore.GetCollectionAsync(ctx.Org.Value, cid, ct)
                    : await knowledgeStore.GetCollectionBySlugAsync(ctx.Org.Value, identifier.ToLowerInvariant(), ct);
                if (col is null)
                    return (null, $"Knowledge collection '{identifier}' does not exist in this organization.");
                if (seenIds.Add(col.Id))
                {
                    knowledgeCollectionIds.Add(col.Id);
                    knowledgeCollectionSlugs.Add(col.Slug);
                }
            }
        }
        else if (!isCreate && existing is not null)
        {
            knowledgeCollectionIds = [.. existing.KnowledgeCollectionIds];
            foreach (var cid in knowledgeCollectionIds)
            {
                var col = await knowledgeStore.GetCollectionAsync(ctx.Org.Value, cid, ct);
                knowledgeCollectionSlugs.Add(col?.Slug ?? cid.ToString());
            }
        }
        else
        {
            knowledgeCollectionIds = [];
        }

        var normalizedTools = AgentValidation.StoredTools(tools);
        var normalizedFallbacks = AgentValidation.StoredFallbacks(fallbacks);
        var normalizedEscalation = AgentValidation.StoredEscalationModel(escalationModel);
        var normalizedGroups = groupIds.Distinct().ToList();
        var normalizedVoice = string.IsNullOrWhiteSpace(ttsVoice) ? null : ttsVoice.Trim();

        return (new ValidatedPlan(
            isCreate,
            agentId.Value,
            displayName!.Trim(),
            soul ?? "",
            role?.Trim() ?? "",
            provider!.Trim(),
            model!.Trim(),
            normalizedTools,
            contextWindow,
            commandSeconds,
            normalizedVoice,
            normalizedFallbacks,
            normalizedEscalation,
            normalizedGroups,
            knowledgeCollectionIds,
            knowledgeCollectionSlugs,
            memoryScope,
            excludePrivateChats,
            ModelRoutingPolicy.Normalize(modelRouting),
            existing), null);
    }

    private static string BuildSummary(ValidatedPlan plan)
    {
        var sb = new StringBuilder();
        var verb = plan.IsCreate ? "Create" : "Update";
        sb.Append($"{verb} agent \"{plan.DisplayName}\" ({plan.Id}) — {plan.Provider}/{plan.Model}");
        if (!string.IsNullOrEmpty(plan.Role))
            sb.Append($"\nRole: {plan.Role}");
        sb.Append($"\nTools ({plan.Tools.Count}): {(plan.Tools.Count > 0 ? string.Join(", ", plan.Tools) : "none")}");
        if (plan.GroupIds.Count > 0)
            sb.Append($"\nGroups: {string.Join(", ", plan.GroupIds)}");
        if (plan.KnowledgeCollectionSlugs.Count > 0)
            sb.Append($"\nKnowledge collections: {string.Join(", ", plan.KnowledgeCollectionSlugs)}");
        if (plan.MemoryScope == AgentMemoryScope.Shared)
            sb.Append($"\nMemory scope: Shared{(plan.ExcludePrivateChatsFromSharedMemory ? " (excluding private chat writes)" : "")}");
        if (plan.Fallbacks.Count > 0)
            sb.Append($"\nFallbacks: {string.Join(", ", plan.Fallbacks.Select(f => $"{f.Provider}/{f.Model}"))}");
        if (plan.EscalationModel is { } esc)
            sb.Append($"\nEscalation model: {esc.Provider}/{esc.Model}");
        if (plan.ModelRouting is { Enabled: true })
            sb.Append("\nModel routing: verification-gated escalation enabled");
        if (plan.IsCreate && !string.IsNullOrEmpty(plan.Soul))
            sb.Append($"\nSoul: {plan.Soul.Length} chars");
        else if (!plan.IsCreate && plan.Existing is not null && !string.Equals(plan.Soul, plan.Existing.Soul, StringComparison.Ordinal))
            sb.Append($"\nSoul: updated ({plan.Soul.Length} chars)");
        return sb.ToString();
    }

    private static bool TryParseObject(string rawJson, out JsonElement root, out string? error)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                root = default;
                error = "Tool arguments must be a JSON object.";
                return false;
            }
            root = doc.RootElement.Clone();
            error = null;
            return true;
        }
        catch (JsonException)
        {
            root = default;
            error = "Tool arguments were not valid JSON.";
            return false;
        }
    }

    private static bool TryGetRequiredString(JsonElement root, string name, out string value, out string? error)
    {
        value = "";
        error = null;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            error = $"Parameter \"{name}\" is required.";
            return false;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            error = $"Parameter \"{name}\" must be a string.";
            return false;
        }
        var s = el.GetString()?.Trim();
        if (string.IsNullOrEmpty(s))
        {
            error = $"Parameter \"{name}\" is required.";
            return false;
        }
        value = s;
        return true;
    }

    private static bool TryReadStringField(JsonElement root, string name, bool required, string? fallback, bool trim, out string? value, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var el))
        {
            if (required)
            {
                value = null;
                error = $"Parameter \"{name}\" is required.";
                return false;
            }
            value = fallback;
            return true;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            value = null;
            error = $"Parameter \"{name}\" must be a string.";
            return false;
        }
        var s = el.GetString();
        value = trim ? s?.Trim() : s;
        return true;
    }

    private static bool TryReadOptionalText(JsonElement root, string name, string fallback, bool trim, out string value, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var el))
        {
            value = fallback;
            return true;
        }
        if (el.ValueKind == JsonValueKind.Null)
        {
            value = "";
            return true;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            value = "";
            error = $"Parameter \"{name}\" must be a string.";
            return false;
        }
        var s = el.GetString() ?? "";
        value = trim ? s.Trim() : s;
        return true;
    }

    private static bool TryReadNullableString(JsonElement root, string name, string? fallback, out string? value, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var el))
        {
            value = fallback;
            return true;
        }
        if (el.ValueKind == JsonValueKind.Null)
        {
            value = null;
            return true;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            value = null;
            error = $"Parameter \"{name}\" must be a string or null.";
            return false;
        }
        value = el.GetString();
        return true;
    }

    private static bool TryReadNullableInt(JsonElement root, string name, int? fallback, out int? value, out string? error)
    {
        error = null;
        if (!root.TryGetProperty(name, out var el))
        {
            value = fallback;
            return true;
        }
        if (el.ValueKind == JsonValueKind.Null)
        {
            value = null;
            return true;
        }
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var parsed))
        {
            value = null;
            error = $"Parameter \"{name}\" must be an integer or null.";
            return false;
        }
        value = parsed;
        return true;
    }

    private static bool TryReadTools(JsonElement root, List<string>? fallback, out List<string> tools, out string? error)
    {
        error = null;
        if (!root.TryGetProperty("tools", out var el))
        {
            tools = fallback is not null ? [.. fallback] : [];
            return true;
        }
        if (el.ValueKind == JsonValueKind.Null)
        {
            tools = [];
            return true;
        }
        if (el.ValueKind != JsonValueKind.Array)
        {
            tools = [];
            error = "Parameter \"tools\" must be an array of strings.";
            return false;
        }
        tools = [];
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = "Every item in \"tools\" must be a string.";
                return false;
            }
            var s = item.GetString();
            if (s is not null) tools.Add(s);
        }
        return true;
    }

    private static bool TryReadFallbacks(JsonElement root, List<ProviderChoice>? fallback, out List<ProviderChoice> fallbacks, out string? error)
    {
        error = null;
        if (!root.TryGetProperty("fallbacks", out var el))
        {
            fallbacks = fallback is not null ? [.. fallback] : [];
            return true;
        }
        if (el.ValueKind == JsonValueKind.Null)
        {
            fallbacks = [];
            return true;
        }
        if (el.ValueKind != JsonValueKind.Array)
        {
            fallbacks = [];
            error = "Parameter \"fallbacks\" must be an array of { provider, model } objects.";
            return false;
        }
        fallbacks = [];
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                error = "Every item in \"fallbacks\" must be an object with \"provider\" and \"model\".";
                return false;
            }
            var p = item.TryGetProperty("provider", out var pe) && pe.ValueKind == JsonValueKind.String ? pe.GetString() ?? "" : "";
            var m = item.TryGetProperty("model", out var me) && me.ValueKind == JsonValueKind.String ? me.GetString() ?? "" : "";
            fallbacks.Add(new ProviderChoice(p, m));
        }
        return true;
    }

    private static bool TryReadEscalationModel(JsonElement root, ProviderChoice? fallback, out ProviderChoice? escalationModel, out string? error)
    {
        error = null;
        if (!root.TryGetProperty("escalation_model", out var el))
        {
            escalationModel = fallback;
            return true;
        }
        if (el.ValueKind == JsonValueKind.Null)
        {
            escalationModel = null;
            return true;
        }
        if (el.ValueKind != JsonValueKind.Object)
        {
            escalationModel = null;
            error = "Parameter \"escalation_model\" must be an object with \"provider\" and \"model\", or null.";
            return false;
        }
        var p = el.TryGetProperty("provider", out var pe) && pe.ValueKind == JsonValueKind.String ? pe.GetString() ?? "" : "";
        var m = el.TryGetProperty("model", out var me) && me.ValueKind == JsonValueKind.String ? me.GetString() ?? "" : "";
        escalationModel = new ProviderChoice(p, m);
        return true;
    }

    private static bool TryReadModelRouting(JsonElement root, ModelRoutingPolicy? fallback, out ModelRoutingPolicy? routing, out string? error)
    {
        error = null;
        if (!root.TryGetProperty("model_routing", out var el))
        {
            routing = fallback;
            return true;
        }
        if (el.ValueKind == JsonValueKind.Null)
        {
            routing = null;
            return true;
        }
        if (el.ValueKind != JsonValueKind.Object)
        {
            routing = null;
            error = "Parameter \"model_routing\" must be an object or null.";
            return false;
        }

        var enabled = fallback?.Enabled ?? false;
        var highEffort = fallback?.EscalateOnHighEffort ?? true;
        var doomLoop = fallback?.EscalateOnDoomLoop ?? true;
        var verification = fallback?.EscalateOnVerificationFailure ?? true;
        var contextOverflow = fallback?.EscalateOnContextOverflow ?? true;
        var complexTask = fallback?.EscalateOnComplexTask ?? true;
        var useAdvisor = fallback?.UseAdvisorBeforeEscalation ?? false;

        if (!TryReadOptionalBool(el, "enabled", ref enabled, out error)
            || !TryReadOptionalBool(el, "escalate_on_high_effort", ref highEffort, out error)
            || !TryReadOptionalBool(el, "escalate_on_doom_loop", ref doomLoop, out error)
            || !TryReadOptionalBool(el, "escalate_on_verification_failure", ref verification, out error)
            || !TryReadOptionalBool(el, "escalate_on_context_overflow", ref contextOverflow, out error)
            || !TryReadOptionalBool(el, "escalate_on_complex_task", ref complexTask, out error)
            || !TryReadOptionalBool(el, "use_advisor_before_escalation", ref useAdvisor, out error))
        {
            routing = null;
            return false;
        }

        routing = new ModelRoutingPolicy
        {
            Enabled = enabled,
            EscalateOnHighEffort = highEffort,
            EscalateOnDoomLoop = doomLoop,
            EscalateOnVerificationFailure = verification,
            EscalateOnContextOverflow = contextOverflow,
            EscalateOnComplexTask = complexTask,
            UseAdvisorBeforeEscalation = useAdvisor,
        };
        return true;
    }

    private static bool TryReadOptionalBool(JsonElement obj, string name, ref bool target, out string? error)
    {
        error = null;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = $"Parameter \"model_routing.{name}\" must be a boolean.";
            return false;
        }
        target = prop.GetBoolean();
        return true;
    }

    private static bool TryReadGroupIds(JsonElement root, List<Guid>? fallback, out List<Guid> groupIds, out string? error)
    {
        error = null;
        if (!root.TryGetProperty("group_ids", out var el))
        {
            groupIds = fallback is not null ? [.. fallback] : [];
            return true;
        }
        if (el.ValueKind == JsonValueKind.Null)
        {
            groupIds = [];
            return true;
        }
        if (el.ValueKind != JsonValueKind.Array)
        {
            groupIds = [];
            error = "Parameter \"group_ids\" must be an array of group GUIDs.";
            return false;
        }
        groupIds = [];
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var gid))
            {
                error = "Every item in \"group_ids\" must be a valid GUID string.";
                return false;
            }
            groupIds.Add(gid);
        }
        return true;
    }

    private static bool TryReadKnowledgeCollections(JsonElement root, out bool provided, out List<string> identifiers, out string? error)
    {
        error = null;
        if (!root.TryGetProperty("knowledge_collections", out var el))
        {
            provided = false;
            identifiers = [];
            return true;
        }
        provided = true;
        if (el.ValueKind == JsonValueKind.Null)
        {
            identifiers = [];
            return true;
        }
        if (el.ValueKind != JsonValueKind.Array)
        {
            identifiers = [];
            error = "Parameter \"knowledge_collections\" must be an array of collection slugs or GUIDs.";
            return false;
        }
        identifiers = [];
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                error = "Every item in \"knowledge_collections\" must be a non-empty collection slug or GUID.";
                return false;
            }
            identifiers.Add(item.GetString()!.Trim());
        }
        return true;
    }
}
