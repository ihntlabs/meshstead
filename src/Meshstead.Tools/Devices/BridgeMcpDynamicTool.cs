using System.Globalization;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Channels;
using Meshstead.Connections;
using Meshstead.Devices;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Devices;

/// <summary>
/// Runtime <see cref="ITool"/> adapter projecting a LAN bridge MCP tool as <c>bridge_mcp_&lt;serverSlug&gt;_&lt;tool&gt;</c>.
/// Enforces Wall-1 <see cref="LanBridgeScope"/>, standard server-side Read/Write/Destructive <see cref="ApprovalNeed"/>,
/// and image attachment (<see cref="FileOutput"/> with <see cref="PromptImageOutput"/> fallback).
/// </summary>
public sealed class BridgeMcpDynamicTool(
    LanBridgeDevice bridge,
    NodeBridgeMcpServerInfo server,
    NodeBridgeMcpToolInfo remoteTool) : ITool
{
    public const string Prefix = BridgeMcpCatalog.Prefix;
    private const int MaxImageBytes = 10 * 1024 * 1024;

    public static string BuildToolName(string serverSlug, string remoteToolName) =>
        BridgeMcpCatalog.BuildToolName(serverSlug, remoteToolName);

    public ToolDefinition Definition { get; } = BridgeMcpCatalog.ToToolDefinition(bridge, server, remoteTool);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (bridge.Paused)
            return ApprovalNeed.Fails($"LAN bridge '{bridge.Name}' is currently paused.");

        if (!server.Healthy || string.Equals(server.Posture, "Off", StringComparison.OrdinalIgnoreCase))
            return ApprovalNeed.Fails($"LAN MCP server '{server.Name}' on bridge '{bridge.Name}' is unavailable.");

        var callScope = services.GetService<ToolCallScope>();
        var eligible = await IsBridgeEligibleForTurnAsync(
            bridge.DeviceId,
            ctx,
            services,
            callScope?.ParentSubagentRunId,
            callScope?.DelegationDepth ?? 0,
            ct).ConfigureAwait(false);
        if (!eligible.Ok)
            return ApprovalNeed.Fails(eligible.Error!);

        var effect = Definition.Effect;
        if (effect == ToolEffect.Read)
            return null;

        var scope = ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker)
            ? Scope.Person(ctx.Speaker)
            : Scope.Room(ctx.Room);
        var own = scope.Kind == ScopeKind.Person;
        var preview = call.ArgumentsJson.Length <= 800 ? call.ArgumentsJson : call.ArgumentsJson[..800] + "…";
        var reason = $"LAN Bridge {bridge.Name} ({server.Name}) — {remoteTool.RemoteName}\n\n{preview}";

        if (effect == ToolEffect.Destructive)
            return new ApprovalNeed(reason, scope);

        var key = $"bridge_mcp:{bridge.DeviceId:N}:{server.Slug}:{remoteTool.RemoteName}";
        return new ApprovalNeed(reason, scope)
        {
            TurnKey = key,
            TurnLabel = $"Call {server.Name} ({remoteTool.RemoteName}) on {bridge.Name} for this reply",
            StandingKey = own ? key : null,
            StandingLabel = own ? $"Call {server.Name} ({remoteTool.RemoteName}) on {bridge.Name} in your private chats" : null,
        };
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var visibility = ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker)
            ? Visibility.Of(Scope.Person(ctx.Speaker))
            : Visibility.Of(Scope.Room(ctx.Room));

        if (services.GetService<INodeBridge>() is not { } nodeBridge)
            return ToolResult.Fail("LAN bridge host is not configured.", visibility);

        var callScope = services.GetService<ToolCallScope>();
        var callKey = $"{ctx.Turn.Value:N}:{call.CallId}";
        var req = new LanBridgeCallRequest(
            bridge.DeviceId,
            ctx,
            callKey,
            Definition.Name,
            call.ArgumentsJson,
            ctx.ActingAgent?.Value ?? ctx.Agent.Value,
            60,
            callScope?.ParentSubagentRunId,
            callScope?.DelegationDepth ?? 0);

        var result = await nodeBridge.InvokeLanBridgeAsync(req, onStatus: null, ct).ConfigureAwait(false);
        if (!result.Ok)
            return ToolResult.Fail(result.ErrorMessage ?? "LAN bridge MCP tool call failed.", visibility);

        if (result.BinaryData is not { Length: > 0 } imageBytes)
            return ToolResult.Ok(result.Content, visibility);

        var files = services.GetService<IArtifactFileStore>();
        var artifactSettings = services.GetService<ArtifactSettings>() ?? new ArtifactSettings();
        if (files is null)
            return ToolResult.Ok(result.Content, visibility);

        var mediaType = string.IsNullOrWhiteSpace(result.BinaryMediaType) ? "image/png" : result.BinaryMediaType;
        var ext = mediaType switch
        {
            "image/jpeg" => "jpg",
            "image/webp" => "webp",
            "image/gif" => "gif",
            _ => "png",
        };
        var fileName = $"{server.Slug}-{remoteTool.RemoteName}.{ext}";

        var maxAllowed = Math.Min(MaxImageBytes, artifactSettings.MaxFileBytes);
        if (imageBytes.Length > maxAllowed)
            return ToolResult.Ok(result.Content, visibility);

        await using (var verifyStream = new MemoryStream(imageBytes, writable: false))
        {
            var (validated, validationError) = await ChatAttachmentPolicy.ValidateAsync(
                verifyStream,
                mediaType,
                fileName,
                imageBytes.Length,
                ct).ConfigureAwait(false);
            if (validationError is not null || validated is null)
                return ToolResult.Fail(validationError ?? "Returned image failed validation.", visibility);
        }

        var id = ArtifactIds.New();
        try
        {
            await using var writeStream = new MemoryStream(imageBytes, writable: false);
            var stored = await files.WriteAsync(ctx.Thread.Value, id, writeStream, maxAllowed, ct).ConfigureAwait(false);
            if (stored is null)
                return ToolResult.Ok(result.Content, visibility);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            services.GetService<ILogger<BridgeMcpDynamicTool>>()?.LogWarning(
                "bridge_mcp call {CallId} could not persist image for thread {ThreadId}: {Error}",
                call.CallId, ctx.Thread.Value, ex.GetType().Name);
            return ToolResult.Ok(result.Content, visibility);
        }

        var canAttachFile = !server.VisionOnly;

        ToolOutput output = canAttachFile
            ? new FileOutput(id, fileName, ext)
            : new PromptImageOutput(id, fileName, mediaType);

        var text = string.IsNullOrWhiteSpace(result.Content)
            ? string.Create(CultureInfo.InvariantCulture, $"Attached {fileName} ({FileSizes.Text(imageBytes.Length)}, {mediaType}) from {bridge.Name}.")
            : result.Content;

        return ToolResult.Ok(text, visibility) with { Outputs = [output] };
    }

    public static async Task<(bool Ok, string? Error)> IsBridgeEligibleForTurnAsync(
        Guid bridgeId,
        TurnContext ctx,
        IServiceProvider services,
        Guid? parentSubagentRunId,
        int delegationDepth,
        CancellationToken ct)
    {
        if (services.GetService<IDocumentStore>() is not { } store)
            return (true, null);

        await using var q = store.QuerySession();
        var batch = q.CreateBatchQuery();
        var roomRead = batch.Load<Room>(ctx.Room.Value);
        var orgRead = batch.Load<Organization>(ctx.Org.Value);
        var bridgeRead = UserDeviceStore.FindById(batch, bridgeId);
        var extChannelRead = batch.Query<ChannelMessageLink>()
            .Where(l => l.ThreadId == ctx.Thread.Value && l.Direction == ChannelMessageDirection.Inbound)
            .Any();
        await batch.Execute(ct).ConfigureAwait(false);

        var room = await roomRead.ConfigureAwait(false);
        var org = await orgRead.ConfigureAwait(false);
        var bridgeDoc = UserDeviceStore.FilterLanBridge(await bridgeRead.ConfigureAwait(false), ctx.Org.Value);
        var isExt = await extChannelRead.ConfigureAwait(false);

        if (org is not null && !org.AllowLanBridges)
            return (false, NodeAccess.LanBridgeDisabledRefusal);
        if (bridgeDoc is null)
            return (false, "The LAN bridge was not found or has been revoked.");
        if (!NodeAccess.IsLanBridgeEligibleTurn(ctx, room, org, bridgeDoc, parentSubagentRunId, delegationDepth, isExt))
            return (false, $"LAN bridge '{bridgeDoc.Name}' is not permitted for this room, job, channel, or subagent context.");

        return (true, null);
    }

    /// <summary>
    /// Collects all eligible <see cref="BridgeMcpDynamicTool"/> instances for <paramref name="ctx"/>
    /// across online, unpaused org LAN bridges whose persisted <see cref="LanBridgeScope"/> permits the turn.
    /// </summary>
    public static async Task<IReadOnlyList<BridgeMcpDynamicTool>> CollectEligibleToolsAsync(
        TurnContext ctx,
        INodeBridge? nodeBridge,
        IQuerySession session,
        Guid? parentSubagentRunId = null,
        int delegationDepth = 0,
        CancellationToken ct = default)
    {
        var entries = await BridgeMcpCatalog.CollectEligibleAsync(
            ctx, nodeBridge, session, parentSubagentRunId, delegationDepth, ct).ConfigureAwait(false);
        return entries.Select(e => new BridgeMcpDynamicTool(e.Bridge, e.Server, e.RemoteTool)).ToList();
    }

    public static async Task<BridgeMcpDynamicTool?> FindToolAsync(
        string toolName,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        if (!toolName.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var nodeBridge = services.GetService<INodeBridge>();
        var store = services.GetService<IDocumentStore>();
        if (nodeBridge is null || store is null) return null;

        var callScope = services.GetService<ToolCallScope>();
        await using var q = store.QuerySession();
        var eligible = await CollectEligibleToolsAsync(
            ctx,
            nodeBridge,
            q,
            callScope?.ParentSubagentRunId,
            callScope?.DelegationDepth ?? 0,
            ct).ConfigureAwait(false);
        return eligible.FirstOrDefault(t => string.Equals(t.Definition.Name, toolName, StringComparison.Ordinal));
    }
}
