using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Connections;
using Meshstead.Decisions;
using Meshstead.Devices;
using Meshstead.ImageGen;
using Meshstead.Knowledge;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Tools.Mcp;
using Meshstead.Voice;
using Meshstead.WorkspaceBindings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools.Admin;

/// <summary>
/// <c>admin_inspect_harness</c>: returns a secret-free snapshot of the organization's Meshstead configuration
/// (people, groups, rooms, agents, knowledge collections, providers, capabilities, external memory, and MCP servers)
/// for active org admins.
/// </summary>
public sealed class AdminInspectHarnessTool : ITool
{
    public const string Name = "admin_inspect_harness";
    public const string Group = AdminManageAgentTool.Group;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string Schema = """
        {
          "type": "object",
          "properties": {}
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Inspect the organization's Meshstead configuration (people, groups, rooms, agents, knowledge, providers, capabilities, channels, plugins, boards, OAuth apps, external memory, MCP servers, external governance, workspace hosts, LAN bridges, and SSH servers) without secrets. Admin-only.",
        Schema,
        ToolEffect.Read,
        ToolLimits.Ordinary,
        Group: Group);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Workspaces.For(ctx).Scope);
        if (!AdminToolHelpers.TryParseObject(call.ArgumentsJson, out _, out var parseErr))
            return ToolResult.Fail(parseErr!, vis);

        var db = services.GetRequiredService<IDocumentStore>();
        await using var q = db.QuerySession();

        var (_, authError) = await AdminToolHelpers.AuthorizeActiveAdminAsync(ctx, q, "inspect harness configuration", ct);
        if (authError is not null)
            return ToolResult.Fail(authError, vis);

        var orgId = ctx.Org.Value;
        var batch = q.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(orgId);
        var peopleRead = batch.Query<Person>().Where(p => p.OrgId == orgId).ToList();
        var groupsRead = batch.Query<OrgGroup>().Where(g => g.OrgId == orgId).ToList();
        var roomsRead = batch.Query<Room>().Where(r => r.OrgId == orgId && r.DeletingAt == null).ToList();
        var agentsRead = batch.Query<AgentDefinition>().Where(a => a.OrgId == orgId).ToList();
        var searchRead = batch.Load<SearchSetting>(orgId);
        var voiceRead = batch.Load<VoiceSettings>(VoiceSettings.IdFor(orgId));
        var imageGenRead = batch.Load<ImageGenSetting>(orgId);
        var decisionRead = batch.Load<DecisionClassifierSetting>(orgId);
        var embeddingsRead = batch.Load<EmbeddingConfig>(orgId);
        var externalMemoryRead = batch.Load<ExternalMemoryConfig>(orgId);
        var channelsRead = batch.Query<ChannelConfig>().Where(c => c.OrgId == orgId).ToList();
        var boardsRead = batch.Query<WorkBoard>().Where(b => b.OrgId == orgId).ToList();
        var oauthRead = batch.Load<OAuthClientsConfig>(orgId);
        var workspaceHostsRead = UserDeviceStore.ListActiveWorkspaceHostsForOrg(batch, orgId);
        var lanBridgesRead = UserDeviceStore.ListActiveLanBridgesForOrg(batch, orgId);
        await batch.Execute(ct);

        var people = (await peopleRead)
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(p => new
            {
                id = p.Id,
                displayName = p.DisplayName,
                role = p.Role.ToString(),
                deactivated = p.DisabledAt is not null,
            })
            .ToList();

        var groups = (await groupsRead)
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                id = g.Id,
                name = g.Name,
                description = g.Description,
                members = g.Members,
                managers = g.Managers,
            })
            .ToList();

        var rooms = (await roomsRead)
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(r => new
            {
                id = r.Id,
                name = r.Name,
                kind = r.Kind.ToString(),
                openToOrg = r.OpenToOrg,
                groupId = r.GroupId,
                openToGroup = r.OpenToGroup,
                people = r.People,
                agents = r.Agents,
                archived = r.Archived,
            })
            .ToList();

        var agents = (await agentsRead)
            .Where(a => a.OwnerPersonId is null || a.OwnerPersonId == ctx.Speaker.Value)
            .OrderBy(a => a.Id, StringComparer.Ordinal)
            .Select(a => new
            {
                id = a.Id,
                displayName = a.DisplayName,
                runtime = a.Runtime.ToString(),
                archived = a.ArchivedAt is not null,
                isPersonalExternal = a.IsPersonalExternal,
                provider = a.Provider,
                model = a.Model,
                fallbacks = a.Fallbacks.Select(f => new { provider = f.Provider, model = f.Model }).ToList(),
                escalationModel = a.EscalationModel is { } esc ? new { provider = esc.Provider, model = esc.Model } : null,
                modelRouting = a.ModelRouting,
                memoryScope = a.MemoryScope.ToString(),
                excludePrivateWritesFromShared = a.ExcludePrivateChatsFromSharedMemory,
                groupIds = a.GroupIds,
                knowledgeCollectionIds = a.KnowledgeCollectionIds,
                externalAcp = a.External is { } ext
                    ? new
                    {
                        deviceId = ext.DeviceId,
                        slug = ext.AcpAgentSlug,
                        preset = ext.PresetKind,
                        enableLoopbackMcp = ext.EnableLoopbackMcp,
                    }
                    : null,
                a2a = a.A2a is { } a2a
                    ? new
                    {
                        baseUrl = a2a.BaseUrl,
                        streamingSupported = a2a.CachedStreamingSupported,
                        allowInternalNetwork = a2a.AllowInternalNetwork,
                        allowSelfHost = a2a.AllowSelfHost,
                        hasAuthToken = a2a.SecretBlobId is not null,
                        skillCount = a2a.CachedSkills.Count,
                    }
                    : null,
            })
            .ToList();

        var knowledgeStore = services.GetRequiredService<KnowledgeStore>();
        var knowledgeCollections = (await knowledgeStore.ListAllCollectionsInOrgAsync(orgId, ct))
            .OrderBy(c => c.Slug, StringComparer.Ordinal)
            .Select(c => new
            {
                id = c.Id,
                slug = c.Slug,
                name = c.Name,
                scopeKind = c.ScopeKind.ToString(),
                groupIds = c.GroupIds,
                sourceKind = c.Source.Kind.ToString(),
                documentCount = c.DocumentCount,
                chunkCount = c.ChunkCount,
            })
            .ToList();

        var providerCatalog = services.GetRequiredService<IAgentProviderCatalog>();
        var providers = (await providerCatalog.ListProvidersAsync(ct))
            .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .Select(p => new
            {
                id = p.Id,
                kind = p.Kind,
                baseUrl = p.BaseUrl,
            })
            .ToList();

        var search = await searchRead;
        var voice = await voiceRead;
        var imageGen = await imageGenRead;
        var decisionClassifier = await decisionRead;
        var embeddings = await embeddingsRead;

        var capabilities = new
        {
            search = search is null ? null : new
            {
                kind = search.Kind,
                url = search.Url,
            },
            voice = voice is null ? null : new
            {
                sttKind = voice.SttKind,
                ttsKind = voice.TtsKind,
            },
            imageGen = imageGen is null ? null : new
            {
                kind = imageGen.Kind,
                provider = imageGen.ProviderName,
                model = imageGen.Model,
            },
            decisionClassifier = decisionClassifier is null ? null : new
            {
                kind = decisionClassifier.Kind,
                provider = decisionClassifier.ProviderName,
                model = decisionClassifier.Model,
                timeoutMs = decisionClassifier.TimeoutMs,
                confidenceThreshold = decisionClassifier.ConfidenceThreshold,
                triageOptionalTurns = decisionClassifier.TriageOptionalTurns,
                routeModelComplexity = decisionClassifier.RouteModelComplexity,
                autoAdjustReasoningEffort = decisionClassifier.AutoAdjustReasoningEffort,
                gateBackgroundLearners = decisionClassifier.GateBackgroundLearners,
            },
            embeddings = embeddings is null ? null : new
            {
                disabled = embeddings.Disabled,
                provider = embeddings.Provider,
                model = embeddings.Model,
            },
        };

        var extMem = await externalMemoryRead;
        var externalMemory = extMem is null ? null : new
        {
            providerKind = extMem.ProviderKind.ToString(),
            mode = extMem.Mode.ToString(),
            isolatePrivateByAgent = extMem.IsolatePrivateByAgent,
            mcpServerSlug = extMem.McpServerSlug,
            mcpRecallTool = extMem.McpRecallTool,
            mcpRetainTool = extMem.McpRetainTool,
            bankMappingsCount = extMem.BankMappings.Count,
        };

        var mcpStore = services.GetRequiredService<McpServerStore>();
        var mcpServers = (await mcpStore.ListAsync(ctx.Org, ct))
            .OrderBy(m => m.Slug, StringComparer.Ordinal)
            .Select(m => new
            {
                slug = m.Slug,
                name = m.Name,
                transport = m.Transport.ToString(),
                enabled = m.Enabled,
                tools = m.Tools.Select(t => t.RemoteName).ToList(),
            })
            .ToList();

        var destinationsStore = services.GetRequiredService<InternalDestinations>();
        var networkDestinations = (await destinationsStore.ListAsync(ctx.Org, ct))
            .OrderBy(d => d.Host, StringComparer.Ordinal)
            .ThenBy(d => d.Port)
            .Select(d => new
            {
                id = d.Id,
                host = d.Host,
                port = d.Port,
                addresses = d.Addresses,
                alias = d.Alias,
                sshUser = d.SshUser,
                notes = d.Notes,
                allowSelfHost = d.AllowSelfHost,
            })
            .ToList();

        var org = await orgRead;
        var channels = (await channelsRead)
            .OrderBy(c => c.ChannelId, StringComparer.Ordinal)
            .ThenBy(c => c.AgentId ?? "", StringComparer.Ordinal)
            .Select(c => new
            {
                channelId = c.ChannelId,
                agentId = c.AgentId,
                enabled = c.Enabled,
                botHandle = c.BotHandle,
            })
            .ToList();

        var pluginCatalog = services.GetService<IPluginCatalog>();
        var plugins = (pluginCatalog?.All ?? [])
            .OrderBy(p => p.Id, StringComparer.Ordinal)
            .Select(p => new
            {
                id = p.Id,
                name = p.Name,
                category = p.Category,
                enabled = org?.IsPluginEnabled(p.Id) ?? p.DefaultEnabled,
            })
            .ToList();

        var boards = (await boardsRead)
            .OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .Select(b => new
            {
                id = b.Id,
                name = b.Name,
                scope = b.Scope,
                roomId = b.RoomId,
                archived = b.Archived,
                autoDispatch = b.AutoDispatch,
                coordinatorAgentId = b.CoordinatorAgentId,
                reviewerAgentId = b.ReviewerAgentId,
                workflowRoomId = b.WorkflowRoomId,
                allowCodeShip = b.AllowCodeShip,
            })
            .ToList();

        var oauthConfig = await oauthRead;
        var oauthCatalog = services.GetService<IOAuthAppCatalog>();
        var oauthFallback = services.GetService<IOptions<OAuthClientFallbackOptions>>()?.Value;
        var oauthApps = (oauthCatalog?.All ?? [])
            .Where(d => org is null || org.IsPluginEnabled(d.PluginId))
            .OrderBy(d => d.Id, StringComparer.Ordinal)
            .Select(d =>
            {
                var entry = oauthConfig?.EntryOf(d.Id);
                if (entry is not null)
                {
                    var hasSecret = !string.IsNullOrEmpty(entry.EncryptedClientSecret);
                    var configured = entry.Enabled && !string.IsNullOrWhiteSpace(entry.ClientId) && hasSecret;
                    return new
                    {
                        id = d.Id,
                        displayName = d.DisplayName,
                        configured,
                        enabled = entry.Enabled,
                        source = "org",
                        callbackPath = d.CallbackPath,
                    };
                }

                var fb = oauthFallback?.EntryOf(d.Id);
                if (fb is not null && !string.IsNullOrWhiteSpace(fb.ClientId) && !string.IsNullOrWhiteSpace(fb.ClientSecret))
                {
                    return new
                    {
                        id = d.Id,
                        displayName = d.DisplayName,
                        configured = true,
                        enabled = true,
                        source = "env",
                        callbackPath = d.CallbackPath,
                    };
                }

                return new
                {
                    id = d.Id,
                    displayName = d.DisplayName,
                    configured = false,
                    enabled = false,
                    source = "none",
                    callbackPath = d.CallbackPath,
                };
            })
            .ToList();

        var externalGovernance = new
        {
            allowPersonalDevices = org?.AllowPersonalDevices ?? true,
            allowDirectNodeWorkspaces = org?.AllowDirectNodeWorkspaces ?? true,
            allowExternalNodeAgents = org?.AllowExternalNodeAgents ?? true,
            allowWorkspaceHosts = org?.AllowWorkspaceHosts ?? true,
            allowLanBridges = org?.AllowLanBridges ?? true,
            allowSshWorkspaces = org?.AllowSshWorkspaces ?? true,
            allowPersonalSshWorkspaces = org?.AllowPersonalSshWorkspaces ?? true,
        };

        var workspaceHosts = (await workspaceHostsRead)
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new
            {
                id = d.Id,
                name = d.Name,
                os = d.Os,
                arch = d.Arch,
                clientVersion = d.ClientVersion,
                lastSeenAt = d.LastSeenAt,
                scope = d.HostScope,
            })
            .ToList();

        var lanBridges = (await lanBridgesRead)
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new
            {
                id = d.Id,
                name = d.Name,
                os = d.Os,
                arch = d.Arch,
                clientVersion = d.ClientVersion,
                lastSeenAt = d.LastSeenAt,
                scope = d.BridgeScope,
            })
            .ToList();

        var sshStore = services.GetService<SshWorkspaceTargetStore>();
        var sshTargets = sshStore is null
            ? []
            : (await sshStore.ListOrgSharedAsync(orgId, ct))
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .Select(t => new
                {
                    id = t.Id,
                    name = t.Name,
                    host = t.Host,
                    port = t.Port,
                    username = t.Username,
                    rootPath = t.RootPath,
                    pinnedHostKeyFingerprint = t.PinnedHostKeyFingerprint,
                    isInternalHost = t.IsInternalHost,
                    allowSelfHost = t.AllowSelfHost,
                    lastVerifiedAt = t.LastVerifiedAt,
                    scope = t.HostScope,
                })
                .ToList();

        var payload = new
        {
            people,
            groups,
            rooms,
            agents,
            knowledgeCollections,
            providers,
            capabilities,
            channels,
            plugins,
            boards,
            oauthApps,
            externalMemory,
            mcpServers,
            networkDestinations,
            externalGovernance,
            workspaceHosts,
            lanBridges,
            sshTargets,
        };

        return ToolResult.Ok(JsonSerializer.Serialize(payload, JsonOptions), vis);
    }
}
