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

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!server.Enabled)
            return Task.FromResult<ApprovalNeed?>(ApprovalNeed.Fails($"MCP server \"{server.Name}\" is currently disabled."));

        if (!server.IsToolEnabled(spec.RemoteName))
            return Task.FromResult<ApprovalNeed?>(ApprovalNeed.Fails($"MCP tool \"{spec.RemoteName}\" on \"{server.Name}\" is currently disabled."));

        var scope = Workspaces.For(ctx).Scope;
        var preview = call.ArgumentsJson.Length <= 800 ? call.ArgumentsJson : call.ArgumentsJson[..800] + "…";

        if (server.Trust == McpTrustLevel.Untrusted)
        {
            var untrustedReason = $"Untrusted MCP server {server.Name} — {spec.RemoteName}\n\n{preview}";
            return Task.FromResult<ApprovalNeed?>(new ApprovalNeed(untrustedReason, scope));
        }

        if (spec.Effect == ToolEffect.Read)
            return Task.FromResult<ApprovalNeed?>(null);

        var own = scope.Kind == ScopeKind.Person;
        var reason = $"MCP server {server.Name} — {spec.RemoteName}\n\n{preview}";

        if (spec.Effect == ToolEffect.Destructive)
            return Task.FromResult<ApprovalNeed?>(new ApprovalNeed(reason, scope));

        var key = $"mcp:{server.Slug}:{spec.RemoteName}";
        return Task.FromResult<ApprovalNeed?>(new ApprovalNeed(reason, scope)
        {
            TurnKey = key,
            TurnLabel = $"Call {server.Name} ({spec.RemoteName}) for the rest of this reply",
            StandingKey = own ? key : null,
            StandingLabel = own ? $"Call {server.Name} ({spec.RemoteName}) in your private chats" : null,
        });
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var visibility = Visibility.Of(Workspaces.For(ctx).Scope);
        if (!server.Enabled)
            return ToolResult.Fail($"MCP server \"{server.Name}\" is currently disabled.", visibility);
        if (!server.IsToolEnabled(spec.RemoteName))
            return ToolResult.Fail($"MCP tool \"{spec.RemoteName}\" on \"{server.Name}\" is currently disabled.", visibility);

        var store = services.GetRequiredService<McpServerStore>();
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
                var result = await stdioClient.CallToolAsync(ctx.Org, ctx.Room, server, env, spec.RemoteName, call.ArgumentsJson, ct, server.PlainEnv);
                return await ToToolResultAsync(result, ctx, services, visibility, ct);
            }
            catch (McpClientException ex)
            {
                return ToolResult.Fail(ex.Message, visibility);
            }
        }

        if (!McpRules.TryNormalizeUrl(server.Url, out var endpoint, out var urlError))
            return ToolResult.Fail(urlError!, visibility);

        var secret = await store.OpenSecretAsync(server, ct);
        if (server.AuthKind != McpAuthKind.None && secret is null)
            return ToolResult.Fail($"The auth secret for MCP server \"{server.Name}\" could not be read.", visibility);

        IReadOnlyList<ApprovedDestination> destinations = [];
        var destStore = services.GetRequiredService<InternalDestinations>();
        if (await destStore.FindAsync(ctx.Org, endpoint.Host, endpoint.Port, ct) is { Addresses.Count: > 0 } approved)
            destinations = [ApprovedDestination.Of(approved)];

        var client = services.GetRequiredService<IMcpClient>();
        try
        {
            var result = await client.CallToolAsync(server, secret, destinations, spec.RemoteName, call.ArgumentsJson, ct);
            return await ToToolResultAsync(result, ctx, services, visibility, ct);
        }
        catch (McpClientException ex)
        {
            return ToolResult.Fail(ex.Message, visibility);
        }
    }

    internal Task<ToolResult> ToToolResultAsync(
        McpCallResult result,
        TurnContext ctx,
        IServiceProvider services,
        Visibility visibility,
        CancellationToken ct) =>
        McpImageAttacher.ToToolResultAsync(result, spec.RemoteName, ctx, services, visibility, ct);
}
