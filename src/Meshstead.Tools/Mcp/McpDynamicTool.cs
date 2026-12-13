using Meshstead.Connections;
using Meshstead.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Mcp;

/// <summary>
/// Runtime <see cref="ITool"/> adapter wrapping a discovered <see cref="McpServer"/> + <see cref="McpToolSpec"/>, routing execution
/// through <see cref="IMcpClient"/> with Meshstead's SSRF guard, sealed secret auth, and Read/Write/Destructive approval gating.
/// </summary>
public sealed class McpDynamicTool(McpServer server, McpToolSpec spec) : ITool
{
    public ToolDefinition Definition { get; } = McpRules.ToToolDefinition(server, spec);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!server.Enabled)
            return ApprovalNeed.Fails($"MCP server \"{server.Name}\" is currently disabled.");

        if (!server.IsToolEnabled(spec.RemoteName))
            return ApprovalNeed.Fails($"MCP tool \"{spec.RemoteName}\" on \"{server.Name}\" is currently disabled.");

        if (server.AuthKind == McpAuthKind.OAuth)
        {
            if (!McpRules.IsOwnPrivateTurn(ctx))
                return ApprovalNeed.Fails($"I can only use your {server.Name} connection in your private chat with me.");

            var tokenStore = services.GetRequiredService<McpOAuthTokenStore>();
            var token = await tokenStore.FindAsync(ctx.Org, ctx.Speaker, server.Id, ct);
            if (token is null)
                return ApprovalNeed.Fails($"You haven't connected your account to MCP server \"{server.Name}\". Connect it in Settings → Integrations → Connections.");
            if (token.NeedsReconnect)
                return ApprovalNeed.Fails($"Your \"{server.Name}\" connection expired or was revoked. Reconnect it in Settings → Integrations → Connections.");
        }

        var scope = Workspaces.For(ctx).Scope;
        var preview = call.ArgumentsJson.Length <= 800 ? call.ArgumentsJson : call.ArgumentsJson[..800] + "…";

        if (server.Trust == McpTrustLevel.Untrusted)
        {
            var untrustedReason = $"Untrusted MCP server {server.Name} — {spec.RemoteName}\n\n{preview}";
            return new ApprovalNeed(untrustedReason, scope);
        }

        var effectiveEffect = McpRules.EffectiveToolEffect(server, spec);
        if (effectiveEffect == ToolEffect.Read)
            return null;

        var own = scope.Kind == ScopeKind.Person;
        var reason = $"MCP server {server.Name} — {spec.RemoteName}\n\n{preview}";

        if (effectiveEffect == ToolEffect.Destructive)
            return new ApprovalNeed(reason, scope);

        var key = $"mcp:{server.Slug}:{spec.RemoteName}";
        return new ApprovalNeed(reason, scope)
        {
            TurnKey = key,
            TurnLabel = $"Call {server.Name} ({spec.RemoteName}) for the rest of this reply",
            StandingKey = own ? key : null,
            StandingLabel = own ? $"Call {server.Name} ({spec.RemoteName}) in your private chats" : null,
        };
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var visibility = Visibility.Of(Workspaces.For(ctx).Scope);
        if (!server.Enabled)
            return ToolResult.Fail($"MCP server \"{server.Name}\" is currently disabled.", visibility);
        if (!server.IsToolEnabled(spec.RemoteName))
            return ToolResult.Fail($"MCP tool \"{spec.RemoteName}\" on \"{server.Name}\" is currently disabled.", visibility);

        var store = services.GetRequiredService<McpServerStore>();
        var callScope = services.GetService<ToolCallScope>();
        var allowElicitation = server.Trust != McpTrustLevel.Untrusted
            && callScope?.ParentSubagentRunId is null
            && McpRules.IsInteractiveTurn(ctx);
        IMcpElicitationHandler? elicitationHandler = allowElicitation
            && services.GetService<IMcpElicitationCoordinator>() is { } coordinator
            ? new CoordinatorElicitationAdapter(coordinator, server, spec, ctx, callScope)
            : null;

        if (server.Transport == McpTransportKind.Stdio)
        {
            IReadOnlyDictionary<string, string> env;
            try
            {
                env = await store.OpenEnvAsync(server, ct);
            }
            catch (InvalidOperationException ex)
            {
                return ToolResult.Fail(ex.Message, visibility);
            }

            var stdioClient = services.GetRequiredService<IMcpStdioClient>();
            try
            {
                var result = await stdioClient.CallToolAsync(ctx.Org, ctx.Room, server, env, spec.RemoteName, call.ArgumentsJson, ct, server.PlainEnv, elicitationHandler: elicitationHandler);
                return await ToToolResultAsync(result, ctx, services, visibility, ct);
            }
            catch (McpClientException ex)
            {
                return ToolResult.Fail(ex.Message, visibility);
            }
        }

        if (!McpRules.TryNormalizeUrl(server.Url, out var endpoint, out var urlError))
            return ToolResult.Fail(urlError!, visibility);

        IReadOnlyList<ApprovedDestination> destinations = [];
        var destStore = services.GetRequiredService<InternalDestinations>();
        if (await destStore.FindAsync(ctx.Org, endpoint.Host, endpoint.Port, ct) is { Addresses.Count: > 0 } approved)
            destinations = [ApprovedDestination.Of(approved)];

        var client = services.GetRequiredService<IMcpClient>();

        if (server.AuthKind == McpAuthKind.OAuth)
        {
            if (!McpRules.IsOwnPrivateTurn(ctx))
                return ToolResult.Fail($"I can only use your {server.Name} connection in your private chat with me.", visibility);

            var tokenManager = services.GetRequiredService<McpOAuthTokenManager>();
            var resolved = await tokenManager.GetAccessTokenAsync(ctx.Org, ctx.Speaker, server, forceRefresh: false, ct);
            if (resolved.AccessToken is null)
                return ToolResult.Fail(resolved.Failure ?? $"You haven't connected your account to MCP server \"{server.Name}\".", visibility);

            try
            {
                var result = await client.CallToolAsync(server, resolved.AccessToken, destinations, spec.RemoteName, call.ArgumentsJson, ct, elicitationHandler);
                return await ToToolResultAsync(result, ctx, services, visibility, ct);
            }
            catch (McpClientException ex) when (ex.StatusCode == 401)
            {
                var refreshed = await tokenManager.GetAccessTokenAsync(ctx.Org, ctx.Speaker, server, forceRefresh: true, ct);
                if (refreshed.AccessToken is null)
                    return ToolResult.Fail(refreshed.Failure ?? ex.Message, visibility);
                try
                {
                    var retried = await client.CallToolAsync(server, refreshed.AccessToken, destinations, spec.RemoteName, call.ArgumentsJson, ct, elicitationHandler);
                    return await ToToolResultAsync(retried, ctx, services, visibility, ct);
                }
                catch (McpClientException retryEx)
                {
                    return ToolResult.Fail(retryEx.Message, visibility);
                }
            }
            catch (McpClientException ex)
            {
                return ToolResult.Fail(ex.Message, visibility);
            }
        }

        var secret = await store.OpenSecretAsync(server, ct);
        if (server.AuthKind != McpAuthKind.None && secret is null)
            return ToolResult.Fail($"The auth secret for MCP server \"{server.Name}\" could not be read.", visibility);

        try
        {
            var result = await client.CallToolAsync(server, secret, destinations, spec.RemoteName, call.ArgumentsJson, ct, elicitationHandler);
            return await ToToolResultAsync(result, ctx, services, visibility, ct);
        }
        catch (McpClientException ex)
        {
            return ToolResult.Fail(ex.Message, visibility);
        }
    }

    private sealed class CoordinatorElicitationAdapter(
        IMcpElicitationCoordinator coordinator,
        McpServer server,
        McpToolSpec spec,
        TurnContext ctx,
        ToolCallScope? scope) : IMcpElicitationHandler
    {
        public Task<McpElicitationResolution> RequestAsync(string message, McpElicitationSchema schema, CancellationToken ct) =>
            coordinator.RequestAsync(server, spec, ctx, scope, message, schema, ct);
    }

    internal Task<ToolResult> ToToolResultAsync(
        McpCallResult result,
        TurnContext ctx,
        IServiceProvider services,
        Visibility visibility,
        CancellationToken ct) =>
        McpImageAttacher.ToToolResultAsync(result, spec.RemoteName, ctx, services, visibility, ct);
}
