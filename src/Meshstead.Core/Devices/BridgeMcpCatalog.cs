using System.Text.RegularExpressions;
using Marten;
using Meshstead.Channels;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Devices;

public sealed record BridgeMcpEntry(
    LanBridgeDevice Bridge,
    NodeBridgeMcpServerInfo Server,
    NodeBridgeMcpToolInfo RemoteTool,
    ToolDefinition Definition);

/// <summary>
/// Shared projection and Wall-1 <see cref="LanBridgeScope"/> filtering for <c>bridge_mcp_&lt;serverSlug&gt;_&lt;tool&gt;</c>
/// tools, usable by both <c>Meshstead.Agent</c> (prompt offering) and <c>Meshstead.Tools</c> (tool search &amp; execution).
/// </summary>
public static partial class BridgeMcpCatalog
{
    public const string Prefix = "bridge_mcp_";
    private const int MaxToolNameLength = 64;

    [GeneratedRegex("[^a-zA-Z0-9_]")]
    private static partial Regex NonIdentChar();

    public static string BuildToolName(string serverSlug, string remoteToolName)
    {
        var s = NonIdentChar().Replace(serverSlug, "_").Trim('_').ToLowerInvariant();
        var t = NonIdentChar().Replace(remoteToolName, "_").Trim('_').ToLowerInvariant();
        var combined = $"{Prefix}{s}_{t}";
        return combined.Length <= MaxToolNameLength ? combined : combined[..MaxToolNameLength];
    }

    public static ToolEffect EffectiveEffect(NodeBridgeMcpToolInfo tool)
    {
        if (tool.DestructiveHint == true) return ToolEffect.Destructive;
        if (tool.ReadOnlyHint == true) return ToolEffect.Read;
        return ToolEffect.Write;
    }

    public static ToolDefinition ToToolDefinition(
        LanBridgeDevice bridge,
        NodeBridgeMcpServerInfo server,
        NodeBridgeMcpToolInfo remoteTool) => new(
        BuildToolName(server.Slug, remoteTool.RemoteName),
        $"[LAN Bridge: {bridge.Name} / {server.Name}] {(string.IsNullOrWhiteSpace(remoteTool.Description) ? remoteTool.RemoteName : remoteTool.Description)}",
        string.IsNullOrWhiteSpace(remoteTool.InputSchemaJson)
            ? """{"type":"object","properties":{}}"""
            : remoteTool.InputSchemaJson,
        EffectiveEffect(remoteTool),
        TimeSpan.FromSeconds(60),
        Group: $"LAN Bridge: {server.Name}");

    public static async Task<IReadOnlyList<BridgeMcpEntry>> CollectEligibleAsync(
        TurnContext ctx,
        INodeBridge? nodeBridge,
        IQuerySession session,
        Guid? parentSubagentRunId = null,
        int delegationDepth = 0,
        CancellationToken ct = default)
    {
        if (nodeBridge is null) return [];
        var liveBridges = nodeBridge.GetAvailableLanBridges(ctx.Org.Value);
        if (liveBridges.Count == 0) return [];

        var batch = session.CreateBatchQuery();
        var roomRead = batch.Load<Room>(ctx.Room.Value);
        var orgRead = batch.Load<Organization>(ctx.Org.Value);
        var docsRead = UserDeviceStore.ListActiveLanBridgesForOrg(batch, ctx.Org.Value);
        var extChannelRead = batch.Query<ChannelMessageLink>()
            .Where(l => l.ThreadId == ctx.Thread.Value && l.Direction == ChannelMessageDirection.Inbound)
            .Any();
        await batch.Execute(ct).ConfigureAwait(false);

        var room = await roomRead.ConfigureAwait(false);
        var org = await orgRead.ConfigureAwait(false);
        var docsById = (await docsRead.ConfigureAwait(false)).ToDictionary(d => d.Id);
        var isExt = await extChannelRead.ConfigureAwait(false);

        if (org is not null && !org.AllowLanBridges) return [];

        var result = new List<BridgeMcpEntry>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var live in liveBridges)
        {
            if (live.Paused || (!live.Online && !live.InGraceWindow)) continue;
            if (!docsById.TryGetValue(live.DeviceId, out var doc)) continue;
            if (!NodeAccess.IsLanBridgeEligibleTurn(ctx, room, org, doc, parentSubagentRunId, delegationDepth, isExt)) continue;
            if (live.McpServers is not { Count: > 0 }) continue;

            foreach (var srv in live.McpServers)
            {
                if (!srv.Healthy || string.Equals(srv.Posture, "Off", StringComparison.OrdinalIgnoreCase)) continue;
                if (srv.Tools is not { Count: > 0 }) continue;
                foreach (var tool in srv.Tools)
                {
                    var def = ToToolDefinition(live, srv, tool);
                    if (seenNames.Add(def.Name))
                        result.Add(new BridgeMcpEntry(live, srv, tool, def));
                }
            }
        }
        return result;
    }
}
