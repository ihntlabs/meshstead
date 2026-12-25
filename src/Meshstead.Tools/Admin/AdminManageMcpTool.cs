using System.Text.Json;
using Marten;
using Meshstead.Config;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Tools.Admin;

/// <summary>
/// <c>admin_manage_mcp</c>: non-secret lifecycle management on registered org MCP servers
/// (<c>sync</c>, <c>set_enabled</c>, <c>set_trust</c>, <c>set_tool_policy</c>, <c>remove_agent_tools</c>, <c>delete</c>).
/// Strictly unkeyed (<c>TurnKey = null</c>) single-call admin approval.
/// </summary>
public sealed class AdminManageMcpTool : ITool
{
    public const string Name = "admin_manage_mcp";
    public const string Group = AdminManageAgentTool.Group;

    private const string Schema = """
        {
          "type": "object",
          "required": ["action", "slug"],
          "properties": {
            "action": {
              "type": "string",
              "enum": ["sync", "set_enabled", "set_trust", "set_tool_policy", "remove_agent_tools", "delete"],
              "description": "Lifecycle operation to perform on a registered MCP server."
            },
            "slug": {
              "type": "string",
              "description": "Slug of the registered MCP server."
            },
            "enabled": {
              "type": "boolean",
              "description": "For set_enabled or set_tool_policy: whether the server or specified tools are enabled."
            },
            "trust": {
              "type": "string",
              "enum": ["trusted", "untrusted"],
              "description": "For set_trust: server trust level."
            },
            "tool_names": {
              "type": "array",
              "items": { "type": "string" },
              "description": "For set_tool_policy (remote tool names) or remove_agent_tools (remote or full mcp_<slug>_* names)."
            },
            "all": {
              "type": "boolean",
              "description": "For set_tool_policy: apply enabled flag to all tools on this server."
            },
            "agent_id": {
              "type": "string",
              "description": "For remove_agent_tools: target agent id (defaults to current agent)."
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Manage registered org MCP servers (sync tools, enable/disable server, change trust level, enable/disable specific tools, remove tools from an agent, or delete a server). Requires explicit admin approval.",
        Schema,
        ToolEffect.Destructive,
        ToolLimits.Ordinary,
        Group: Group);

    private sealed record ValidatedPlan(
        string Action,
        Person Admin,
        McpServer Server,
        bool? Enabled = null,
        McpTrustLevel? Trust = null,
        bool AllTools = false,
        List<string>? ToolNames = null,
        AgentDefinition? Agent = null);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        // Strictly unkeyed (TurnKey = null, StandingKey = null).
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
        var mcpStore = services.GetRequiredService<McpServerStore>();
        var health = services.GetRequiredService<IMcpHealthTracker>();
        var stdioClient = services.GetRequiredService<IMcpStdioClient>();
        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();

        switch (p.Action)
        {
            case "sync":
                return await SyncServerAsync(p.Server, ctx, db, mcpStore, services, health, stdioClient, now, vis, ct);

            case "set_enabled":
            {
                await using var session = db.LightweightSession();
                var server = await mcpStore.FindBySlugAsync(ctx.Org, p.Server.Slug, ct);
                if (server is null) return ToolResult.Fail($"MCP server '{p.Server.Slug}' no longer exists.", vis);
                server.Enabled = p.Enabled!.Value;
                server.UpdatedAt = now;
                session.Store(server);
                await session.SaveChangesAsync(ct);

                health.ResetServer(ctx.Org, server.Slug);
                if (server.Transport == McpTransportKind.Stdio)
                    await stdioClient.EvictAsync(ctx.Org, server.Slug, ct);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    action = "set_enabled",
                    slug = server.Slug,
                    enabled = server.Enabled,
                }, AdminToolHelpers.JsonOptions), vis);
            }

            case "set_trust":
            {
                await using var session = db.LightweightSession();
                var server = await mcpStore.FindBySlugAsync(ctx.Org, p.Server.Slug, ct);
                if (server is null) return ToolResult.Fail($"MCP server '{p.Server.Slug}' no longer exists.", vis);
                server.Trust = p.Trust!.Value;
                server.UpdatedAt = now;
                session.Store(server);
                await session.SaveChangesAsync(ct);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    action = "set_trust",
                    slug = server.Slug,
                    trust = McpRules.ToWireTrustLevel(server.Trust),
                }, AdminToolHelpers.JsonOptions), vis);
            }

            case "set_tool_policy":
            {
                await using var session = db.LightweightSession();
                var server = await mcpStore.FindBySlugAsync(ctx.Org, p.Server.Slug, ct);
                if (server is null) return ToolResult.Fail($"MCP server '{p.Server.Slug}' no longer exists.", vis);

                var enabled = p.Enabled!.Value;
                if (p.AllTools)
                {
                    server.DisabledTools = enabled
                        ? []
                        : [.. (server.Tools ?? []).Select(t => t.RemoteName).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal)];
                }
                else
                {
                    var disabled = (server.DisabledTools ?? []).ToHashSet(StringComparer.Ordinal);
                    foreach (var remote in p.ToolNames!)
                    {
                        if (enabled) disabled.Remove(remote);
                        else disabled.Add(remote);
                    }
                    server.DisabledTools = [.. disabled.OrderBy(n => n, StringComparer.Ordinal)];
                }
                server.UpdatedAt = now;
                session.Store(server);
                await session.SaveChangesAsync(ct);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    action = "set_tool_policy",
                    slug = server.Slug,
                    disabled_tools = server.DisabledTools,
                    enabled_count = server.EnabledTools().Count(),
                }, AdminToolHelpers.JsonOptions), vis);
            }

            case "remove_agent_tools":
            {
                await using var session = db.LightweightSession();
                var agent = await session.LoadAsync<AgentDefinition>(p.Agent!.Id, ct);
                if (agent is null || agent.OrgId != ctx.Org.Value)
                    return ToolResult.Fail($"Agent '{p.Agent.Id}' was not found.", vis);

                var removeSet = p.ToolNames is { Count: > 0 }
                    ? p.ToolNames.ToHashSet(StringComparer.Ordinal)
                    : (p.Server.Tools ?? []).Select(t => t.ToolName).ToHashSet(StringComparer.Ordinal);
                var prefix = $"mcp_{p.Server.Slug}_";
                var removed = agent.Tools.Where(t => removeSet.Contains(t) || (p.ToolNames is null or { Count: 0 } && t.StartsWith(prefix, StringComparison.Ordinal))).ToList();
                if (removed.Count > 0)
                {
                    var removedSet = removed.ToHashSet(StringComparer.Ordinal);
                    agent.Tools = [.. agent.Tools.Where(t => !removedSet.Contains(t))];
                    session.Store(agent);
                    await session.SaveChangesAsync(ct);
                }

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    action = "remove_agent_tools",
                    slug = p.Server.Slug,
                    agent_id = agent.Id,
                    removed,
                    remaining_tools = agent.Tools.Count,
                }, AdminToolHelpers.JsonOptions), vis);
            }

            case "delete":
            {
                var tokenStore = services.GetRequiredService<McpOAuthTokenStore>();
                await using var session = db.LightweightSession();
                var server = await mcpStore.FindBySlugAsync(ctx.Org, p.Server.Slug, ct);
                if (server is null) return ToolResult.Fail($"MCP server '{p.Server.Slug}' no longer exists.", vis);

                var strippedAgents = await McpServerDeletion.StageAsync(session, tokenStore, server, ct);
                var removeMsg = server.Transport == McpTransportKind.Stdio
                    ? new RemoveWorkspace(WorkspaceKey.ForMcp(ctx.Org.Value, server.Slug))
                    : null;

                var outboxEnrolled = false;
                if (removeMsg is not null && services.GetService<IServiceScopeFactory>() is { } scopeFactory)
                {
                    await using var outboxScope = scopeFactory.CreateAsyncScope();
                    if (outboxScope.ServiceProvider.GetService<IMartenOutbox>() is { } outbox)
                    {
                        outbox.Enroll(session);
                        await outbox.PublishAsync(removeMsg);
                        await session.SaveChangesAsync(ct);
                        outboxEnrolled = true;
                    }
                }

                if (!outboxEnrolled)
                {
                    await session.SaveChangesAsync(ct);
                    if (removeMsg is not null && services.GetService<IMessageBus>() is { } bus)
                        await bus.PublishAsync(removeMsg);
                }

                health.ResetServer(ctx.Org, server.Slug);
                if (server.Transport == McpTransportKind.Stdio)
                    await stdioClient.EvictAsync(ctx.Org, server.Slug, ct);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    action = "delete",
                    slug = server.Slug,
                    deleted = true,
                    agents_updated = strippedAgents,
                }, AdminToolHelpers.JsonOptions), vis);
            }

            default:
                return ToolResult.Fail($"Unsupported action '{p.Action}'.", vis);
        }
    }

    private static async Task<ToolResult> SyncServerAsync(
        McpServer server,
        TurnContext ctx,
        IDocumentStore db,
        McpServerStore mcpStore,
        IServiceProvider services,
        IMcpHealthTracker health,
        IMcpStdioClient stdioClient,
        DateTimeOffset now,
        Visibility vis,
        CancellationToken ct)
    {
        McpSyncResult result;
        if (server.Transport == McpTransportKind.Stdio)
        {
            if (string.IsNullOrWhiteSpace(server.Command))
                return ToolResult.Fail("Saved MCP stdio server command is missing.", vis);
            IReadOnlyDictionary<string, string> env;
            try { env = await mcpStore.OpenEnvAsync(server, ct); }
            catch (InvalidOperationException ex) { return ToolResult.Fail(ex.Message, vis); }

            try
            {
                result = await stdioClient.DiscoverToolsAsync(ctx.Org, server.Slug, server.Command, server.Args ?? [], env, ct, server.PlainEnv);
            }
            catch (McpClientException ex)
            {
                return ToolResult.Fail($"Could not sync MCP server: {ex.Message}", vis);
            }
        }
        else
        {
            if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var uri)
                || !Origin.TryParse(uri.GetLeftPart(UriPartial.Authority), out var origin))
                return ToolResult.Fail("Saved MCP server URL is invalid.", vis);

            var destinations = services.GetRequiredService<InternalDestinations>();
            var listed = new List<ApprovedDestination>();
            if (await destinations.FindAsync(ctx.Org, origin.Host, origin.Port, ct) is { Addresses.Count: > 0 } entry)
                listed.Add(ApprovedDestination.Of(entry));

            string? secret = null;
            if (server.AuthKind == McpAuthKind.OAuth)
            {
                var oauthTokens = services.GetRequiredService<McpOAuthTokenManager>();
                var resolved = await oauthTokens.GetAccessTokenAsync(ctx.Org, ctx.Speaker, server, forceRefresh: false, ct);
                if (resolved.AccessToken is null)
                    return ToolResult.Fail(resolved.Failure ?? $"Connect your OAuth account for \"{server.Name}\" before syncing tools.", vis);
                secret = resolved.AccessToken;
            }
            else if (server.AuthKind != McpAuthKind.None)
            {
                secret = await mcpStore.OpenSecretAsync(server, ct);
                if (secret is null)
                    return ToolResult.Fail("The saved auth secret could not be opened; re-enter credentials via admin_request_config.", vis);
            }

            var mcpClient = services.GetRequiredService<IMcpClient>();
            try
            {
                result = await mcpClient.DiscoverToolsAsync(server.Slug, server.Name, uri, server.AuthKind, server.AuthHeaderName, secret, listed, ct);
            }
            catch (Exception ex) when (ex is McpClientException or HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                return ToolResult.Fail($"Could not sync MCP server: {ex.Message}", vis);
            }
        }

        await using var session = db.LightweightSession();
        server.Tools = [.. result.Tools];
        server.LastSyncedAt = now;
        server.LastSyncError = null;
        server.UpdatedAt = now;
        session.Store(server);
        await session.SaveChangesAsync(ct);

        health.ResetServer(ctx.Org, server.Slug);
        if (server.Transport == McpTransportKind.Stdio)
            await stdioClient.EvictAsync(ctx.Org, server.Slug, ct);

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            action = "sync",
            slug = server.Slug,
            tool_count = server.Tools.Count,
            tools = server.Tools.Select(t => t.RemoteName).ToList(),
        }, AdminToolHelpers.JsonOptions), vis);
    }

    private static async Task<(ValidatedPlan? Plan, string? Failure)> ValidateAsync(
        string rawJson, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!AdminToolHelpers.TryParseObject(rawJson, out var root, out var parseErr))
            return (null, parseErr);

        foreach (var prop in root.EnumerateObject())
        {
            if (AdminConfigRequestRules.ForbiddenSecretKeys.Contains(prop.Name))
                return (null, $"Secret parameter \"{prop.Name}\" is not allowed in admin_manage_mcp. Use admin_request_config for credentials.");
        }

        var db = services.GetRequiredService<IDocumentStore>();
        await using var q = db.QuerySession();

        var (admin, authErr) = await AdminToolHelpers.AuthorizeActiveAdminAsync(ctx, q, "manage MCP servers", ct);
        if (authErr is not null)
            return (null, authErr);

        if (!AdminToolHelpers.TryGetRequiredString(root, "action", out var action, out var actErr))
            return (null, actErr);
        if (!AdminToolHelpers.TryGetRequiredString(root, "slug", out var rawSlug, out var slugErr))
            return (null, slugErr);

        var mcpStore = services.GetRequiredService<McpServerStore>();
        var server = await mcpStore.FindBySlugAsync(ctx.Org, rawSlug.Trim().ToLowerInvariant(), ct);
        if (server is null)
            return (null, $"MCP server '{rawSlug}' does not exist in this organization.");

        switch (action)
        {
            case "sync":
            case "delete":
                return (new ValidatedPlan(action, admin!, server), null);

            case "set_enabled":
            {
                if (!AdminToolHelpers.TryGetOptionalBool(root, "enabled", out var hasEn, out var enabled, out var enErr))
                    return (null, enErr);
                if (!hasEn || enabled is null)
                    return (null, "Parameter \"enabled\" (boolean) is required for action \"set_enabled\".");
                return (new ValidatedPlan(action, admin!, server, Enabled: enabled.Value), null);
            }

            case "set_trust":
            {
                if (!AdminToolHelpers.TryGetRequiredString(root, "trust", out var rawTrust, out var trErr))
                    return (null, trErr);
                if (!McpRules.TryParseTrustLevel(rawTrust, out var trust))
                    return (null, "Parameter \"trust\" must be \"trusted\" or \"untrusted\".");
                return (new ValidatedPlan(action, admin!, server, Trust: trust), null);
            }

            case "set_tool_policy":
            {
                if (!AdminToolHelpers.TryGetOptionalBool(root, "enabled", out var hasEn, out var enabled, out var enErr))
                    return (null, enErr);
                if (!hasEn || enabled is null)
                    return (null, "Parameter \"enabled\" (boolean) is required for action \"set_tool_policy\".");
                if (!AdminToolHelpers.TryGetOptionalBool(root, "all", out _, out var all, out var allErr))
                    return (null, allErr);
                if (!AdminToolHelpers.TryGetOptionalStringList(root, "tool_names", out _, out var rawTools, out var toolsErr))
                    return (null, toolsErr);

                if (all == true)
                    return (new ValidatedPlan(action, admin!, server, Enabled: enabled.Value, AllTools: true), null);

                if (rawTools.Count == 0)
                    return (null, "Provide \"tool_names\" or set \"all\": true for action \"set_tool_policy\".");

                var byRemote = (server.Tools ?? []).ToDictionary(t => t.RemoteName, StringComparer.Ordinal);
                var byFull = (server.Tools ?? []).ToDictionary(t => t.ToolName, t => t.RemoteName, StringComparer.Ordinal);
                var resolved = new List<string>();
                foreach (var name in rawTools)
                {
                    if (byRemote.ContainsKey(name))
                        resolved.Add(name);
                    else if (byFull.TryGetValue(name, out var remote))
                        resolved.Add(remote);
                    else
                        return (null, $"Unknown tool '{name}' on MCP server '{server.Slug}'.");
                }
                return (new ValidatedPlan(action, admin!, server, Enabled: enabled.Value, ToolNames: resolved), null);
            }

            case "remove_agent_tools":
            {
                if (!AdminToolHelpers.TryGetOptionalString(root, "agent_id", out _, out var rawAgentId, out var agErr))
                    return (null, agErr);
                if (!AdminToolHelpers.TryGetOptionalStringList(root, "tool_names", out _, out var rawTools, out var toolsErr))
                    return (null, toolsErr);

                var agentId = string.IsNullOrWhiteSpace(rawAgentId) ? ctx.Agent.Value : rawAgentId.Trim();
                var agent = await q.LoadAsync<AgentDefinition>(agentId, ct);
                if (agent is null || agent.OrgId != ctx.Org.Value)
                    return (null, $"Agent '{agentId}' does not exist in this organization.");

                List<string>? resolvedFull = null;
                if (rawTools.Count > 0)
                {
                    var byRemote = (server.Tools ?? []).ToDictionary(t => t.RemoteName, t => t.ToolName, StringComparer.Ordinal);
                    resolvedFull = [];
                    foreach (var t in rawTools)
                        resolvedFull.Add(byRemote.TryGetValue(t, out var full) ? full : t);
                }

                return (new ValidatedPlan(action, admin!, server, ToolNames: resolvedFull, Agent: agent), null);
            }

            default:
                return (null, "Parameter \"action\" must be one of: sync, set_enabled, set_trust, set_tool_policy, remove_agent_tools, delete.");
        }
    }

    private static string BuildSummary(ValidatedPlan p) => p.Action switch
    {
        "sync" => $"Sync tools from MCP server \"{p.Server.Name}\" ({p.Server.Slug})",
        "set_enabled" => $"{(p.Enabled == true ? "Enable" : "Disable")} MCP server \"{p.Server.Name}\" ({p.Server.Slug})",
        "set_trust" => $"Set MCP server \"{p.Server.Name}\" ({p.Server.Slug}) trust to {McpRules.ToWireTrustLevel(p.Trust!.Value)}",
        "set_tool_policy" => $"{(p.Enabled == true ? "Enable" : "Disable")} {(p.AllTools ? "all tools" : string.Join(", ", p.ToolNames!))} on MCP server \"{p.Server.Name}\" ({p.Server.Slug})",
        "remove_agent_tools" => $"Remove MCP server \"{p.Server.Slug}\" tools from agent {p.Agent!.DisplayName} ({p.Agent.Id})",
        "delete" => $"Delete MCP server \"{p.Server.Name}\" ({p.Server.Slug}) and remove its tools from agents",
        _ => $"Manage MCP server \"{p.Server.Slug}\"",
    };
}
