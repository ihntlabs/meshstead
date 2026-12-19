using System.Text;
using Meshstead.Artifacts;
using Meshstead.Connections;
using Meshstead.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
        var isInteractiveMainTurn = callScope?.ParentSubagentRunId is null && callScope?.IsCodeMode != true && McpRules.IsInteractiveTurn(ctx);
        var allowElicitation = server.Trust != McpTrustLevel.Untrusted && isInteractiveMainTurn;
        IMcpElicitationHandler? elicitationHandler = allowElicitation
            && services.GetService<IMcpElicitationCoordinator>() is { } coordinator
            ? new CoordinatorElicitationAdapter(coordinator, server, spec, ctx, callScope)
            : null;
        string? uiResourceUri = null;
        var hasAppResource = isInteractiveMainTurn
            && McpRules.TryNormalizeUiResourceUri(spec.UiResourceUri, out uiResourceUri)
            && services.GetService<IArtifactFileStore>() is not null;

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
            McpCallResult result;
            try
            {
                result = await stdioClient.CallToolAsync(ctx.Org, ctx.Room, server, env, spec.RemoteName, call.ArgumentsJson, ct, server.PlainEnv, elicitationHandler: elicitationHandler);
            }
            catch (McpClientException ex)
            {
                return ToolResult.Fail(ex.Message, visibility);
            }

            var appResource = await TryReadAppResourceAsync(
                result,
                hasAppResource,
                services,
                innerCt => stdioClient.ReadResourceAsync(ctx.Org, ctx.Room, server, env, uiResourceUri!, innerCt, server.PlainEnv),
                ct);
            return await ToToolResultAsync(result, ctx, services, visibility, ct, call.ArgumentsJson, appResource);
        }

        if (!McpRules.TryNormalizeUrl(server.Url, out var endpoint, out var urlError))
            return ToolResult.Fail(urlError!, visibility);

        IReadOnlyList<ApprovedDestination> destinations = [];
        if (services.GetService<InternalDestinations>() is { } destStore
            && await destStore.FindAsync(ctx.Org, endpoint.Host, endpoint.Port, ct) is { Addresses.Count: > 0 } approved)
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

            var activeToken = resolved.AccessToken;
            var alreadyRefreshed = false;
            McpCallResult result;
            try
            {
                result = await client.CallToolAsync(server, activeToken, destinations, spec.RemoteName, call.ArgumentsJson, ct, elicitationHandler);
            }
            catch (McpClientException ex) when (ex.StatusCode == 401)
            {
                var refreshed = await tokenManager.GetAccessTokenAsync(ctx.Org, ctx.Speaker, server, forceRefresh: true, ct);
                if (refreshed.AccessToken is null)
                    return ToolResult.Fail(refreshed.Failure ?? ex.Message, visibility);
                activeToken = refreshed.AccessToken;
                alreadyRefreshed = true;
                try
                {
                    result = await client.CallToolAsync(server, activeToken, destinations, spec.RemoteName, call.ArgumentsJson, ct, elicitationHandler);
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

            var appResource = await TryReadAppResourceAsync(
                result,
                hasAppResource,
                services,
                async innerCt =>
                {
                    try
                    {
                        return await client.ReadResourceAsync(server, activeToken, destinations, uiResourceUri!, innerCt);
                    }
                    catch (McpClientException ex) when (ex.StatusCode == 401 && !alreadyRefreshed)
                    {
                        var refreshed = await tokenManager.GetAccessTokenAsync(ctx.Org, ctx.Speaker, server, forceRefresh: true, innerCt);
                        if (refreshed.AccessToken is null) return null;
                        return await client.ReadResourceAsync(server, refreshed.AccessToken, destinations, uiResourceUri!, innerCt);
                    }
                },
                ct);
            return await ToToolResultAsync(result, ctx, services, visibility, ct, call.ArgumentsJson, appResource);
        }

        var secret = await store.OpenSecretAsync(server, ct);
        if (server.AuthKind != McpAuthKind.None && secret is null)
            return ToolResult.Fail($"The auth secret for MCP server \"{server.Name}\" could not be read.", visibility);

        McpCallResult callResult;
        try
        {
            callResult = await client.CallToolAsync(server, secret, destinations, spec.RemoteName, call.ArgumentsJson, ct, elicitationHandler);
        }
        catch (McpClientException ex)
        {
            return ToolResult.Fail(ex.Message, visibility);
        }

        var httpAppResource = await TryReadAppResourceAsync(
            callResult,
            hasAppResource,
            services,
            innerCt => client.ReadResourceAsync(server, secret, destinations, uiResourceUri!, innerCt),
            ct);
        return await ToToolResultAsync(callResult, ctx, services, visibility, ct, call.ArgumentsJson, httpAppResource);
    }

    private async Task<McpResourceResult?> TryReadAppResourceAsync(
        McpCallResult callResult,
        bool enabled,
        IServiceProvider services,
        Func<CancellationToken, Task<McpResourceResult?>> fetch,
        CancellationToken ct)
    {
        if (!enabled || callResult.IsError)
            return null;

        try
        {
            return await fetch(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Meshstead.Tools.Mcp.DynamicTool");
            logger?.LogWarning(
                "Could not read MCP App resource for server {Slug} tool {Tool} ({Error}); continuing with text result.",
                server.Slug,
                spec.RemoteName,
                ex.GetType().Name);
            return null;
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

    internal async Task<ToolResult> ToToolResultAsync(
        McpCallResult result,
        TurnContext ctx,
        IServiceProvider services,
        Visibility visibility,
        CancellationToken ct,
        string? argumentsJson = null,
        McpResourceResult? appResource = null)
    {
        var toolResult = await McpImageAttacher.ToToolResultAsync(result, spec.RemoteName, ctx, services, visibility, ct);
        if (toolResult.Outcome != ToolOutcome.Succeeded)
            return toolResult;

        List<ToolOutput>? extraOutputs = null;

        if (result.CardJsons is { Count: > 0 })
        {
            extraOutputs ??= [];
            var untrusted = server.Trust == McpTrustLevel.Untrusted;
            foreach (var cardJson in result.CardJsons)
                extraOutputs.Add(new UiCardOutput(cardJson, Untrusted: untrusted));
        }

        if (appResource is not null && !string.IsNullOrEmpty(appResource.Html))
        {
            var files = services.GetService<IArtifactFileStore>();
            if (files is not null)
            {
                var htmlBytes = Encoding.UTF8.GetBytes(appResource.Html);
                if (htmlBytes.Length is >= 1 and <= McpRules.MaxAppResourceBytes)
                {
                    var artifactId = ArtifactIds.New();
                    try
                    {
                        await using var ms = new MemoryStream(htmlBytes, writable: false);
                        var stored = await files.WriteAsync(ctx.Thread.Value, artifactId, ms, McpRules.MaxAppResourceBytes, ct);
                        if (stored is not null)
                        {
                            extraOutputs ??= [];
                            var untrusted = server.Trust == McpTrustLevel.Untrusted;
                            extraOutputs.Add(new McpAppOutput(
                                ServerId: server.Id,
                                ServerSlug: server.Slug,
                                ServerName: server.Name,
                                RemoteToolName: spec.RemoteName,
                                ResourceUri: appResource.Uri,
                                Title: spec.RemoteName,
                                ArtifactId: artifactId,
                                MimeType: appResource.MimeType,
                                CspJson: appResource.CspJson,
                                ClipboardWrite: appResource.ClipboardWrite && !untrusted,
                                PrefersBorder: appResource.PrefersBorder,
                                ToolInputJson: argumentsJson,
                                ToolResultText: result.Content,
                                StructuredContentJson: result.StructuredContentJson,
                                IsError: result.IsError,
                                Untrusted: untrusted,
                                Source: McpAppPartData.DefaultSource));
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Meshstead.Tools.Mcp.DynamicTool");
                        logger?.LogWarning(
                            "Could not persist MCP App HTML snapshot for server {Slug} tool {Tool} ({Error}); continuing with text result.",
                            server.Slug,
                            spec.RemoteName,
                            ex.GetType().Name);
                    }
                }
            }
        }

        if (extraOutputs is not { Count: > 0 })
            return toolResult;

        var combined = toolResult.Outputs.Count > 0
            ? [.. toolResult.Outputs, .. extraOutputs]
            : (IReadOnlyList<ToolOutput>)extraOutputs;
        return toolResult with { Outputs = combined };
    }
}
