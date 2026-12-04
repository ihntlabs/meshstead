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

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!server.Enabled)
            return Task.FromResult<ApprovalNeed?>(ApprovalNeed.Fails($"MCP server \"{server.Name}\" is currently disabled."));

        if (spec.Effect == ToolEffect.Read)
            return Task.FromResult<ApprovalNeed?>(null);

        var scope = Workspaces.For(ctx).Scope;
        var own = scope.Kind == ScopeKind.Person;
        var preview = call.ArgumentsJson.Length <= 800 ? call.ArgumentsJson : call.ArgumentsJson[..800] + "…";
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

    internal async Task<ToolResult> ToToolResultAsync(
        McpCallResult result,
        TurnContext ctx,
        IServiceProvider services,
        Visibility visibility,
        CancellationToken ct)
    {
        if (result.IsError)
            return ToolResult.Fail(result.Content, visibility);

        if (result.Images is not { Count: > 0 })
            return ToolResult.Ok(result.Content, visibility);

        var files = services.GetService<IArtifactFileStore>();
        if (files is null)
            return ToolResult.Ok(result.Content, visibility);

        var settings = services.GetService<ArtifactSettings>() ?? new ArtifactSettings();
        var chatArtifacts = services.GetService<ChatArtifactStore>();
        var logger = services.GetService<ILogger<McpDynamicTool>>();
        var (sharedThisTurn, used) = chatArtifacts is not null
            ? await chatArtifacts.UsageAsync(ctx.Thread.Value, ctx.Turn.Value, ct)
            : (0, 0L);
        var remainingFiles = Math.Max(0, settings.MaxFilesPerTurn - sharedThisTurn);
        var remainingBytes = Math.Max(0, settings.MaxThreadBytes - used);

        var outputs = new List<ToolOutput>();
        for (var i = 0; i < result.Images.Count && remainingFiles > 0 && remainingBytes > 0; i++)
        {
            var img = result.Images[i];
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(img.Base64Data);
            }
            catch (FormatException)
            {
                continue;
            }

            var maxAllowed = Math.Min(settings.MaxFileBytes, remainingBytes);
            if (bytes.Length == 0 || bytes.Length > maxAllowed)
                continue;

            var ext = ExtensionForMime(img.MimeType);
            var id = ArtifactIds.New();
            try
            {
                await using var ms = new MemoryStream(bytes, writable: false);
                var stored = await files.WriteAsync(ctx.Thread.Value, id, ms, maxAllowed, ct);
                if (stored is null) continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning("Could not persist MCP image output for thread {ThreadId}: {Error}", ctx.Thread.Value, ex.GetType().Name);
                continue;
            }

            var baseName = spec.RemoteName.Contains("screenshot", StringComparison.OrdinalIgnoreCase)
                ? "screenshot"
                : spec.RemoteName;
            var title = ArtifactTitles.Clean(null, i == 0 ? $"{baseName}{ext}" : $"{baseName}-{i + 1}{ext}");
            outputs.Add(new FileOutput(id, title, ext));
            remainingFiles--;
            remainingBytes -= bytes.Length;
        }

        if (outputs.Count == 0)
            return ToolResult.Ok(result.Content, visibility);

        var content = $"{result.Content}\n[Attached {outputs.Count} image(s) in chat — they render automatically; do not link them.]";
        return ToolResult.Ok(content, visibility) with { Outputs = outputs };
    }

    private static string ExtensionForMime(string mime) =>
        mime.Split(';', 2)[0].Trim().ToLowerInvariant() switch
        {
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            _ => ".png",
        };
}
