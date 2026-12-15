using System.Text;
using System.Text.Json;

namespace Meshstead.NodeProtocol;

/// <summary>
/// Enforces <see cref="NodeLimits"/> caps on advertised MCP servers/tools and total <see cref="NodeHello"/>
/// payload size so a verbose local MCP server can never exceed SignalR WebSocket frame limits.
/// </summary>
public static class NodeMcpPayloadCapper
{
    public static IReadOnlyList<NodeAdvertisedMcpServer>? CapServers(IReadOnlyList<NodeAdvertisedMcpServer>? servers)
    {
        if (servers is null) return null;
        if (servers.Count == 0) return [];

        var cappedServers = new List<NodeAdvertisedMcpServer>(Math.Min(servers.Count, NodeLimits.MaxMcpServersPerNode));
        foreach (var server in servers)
        {
            if (cappedServers.Count >= NodeLimits.MaxMcpServersPerNode)
                break;

            List<NodeAdvertisedMcpTool>? cappedTools = null;
            if (server.Tools is not null)
            {
                cappedTools = new List<NodeAdvertisedMcpTool>(Math.Min(server.Tools.Count, NodeLimits.MaxMcpToolsPerServer));
                foreach (var tool in server.Tools)
                {
                    if (cappedTools.Count >= NodeLimits.MaxMcpToolsPerServer)
                        break;

                    var desc = tool.Description;
                    if (desc is not null && desc.Length > NodeLimits.MaxMcpDescriptionLength)
                        desc = desc[..NodeLimits.MaxMcpDescriptionLength];

                    var schema = tool.InputSchemaJson;
                    if (schema is not null && Encoding.UTF8.GetByteCount(schema) > NodeLimits.MaxMcpToolSchemaBytes)
                        schema = null;

                    cappedTools.Add(tool with { Description = desc, InputSchemaJson = schema });
                }
            }

            cappedServers.Add(server with { Tools = cappedTools });
        }

        return cappedServers;
    }

    public static NodeHello CapHello(NodeHello hello)
    {
        ArgumentNullException.ThrowIfNull(hello);
        var current = hello with { McpServers = CapServers(hello.McpServers) };
        if (MeasureHelloBytes(current) <= NodeLimits.MaxMcpHelloPayloadBytes)
            return current;

        if (current.McpServers is not { Count: > 0 } servers)
            return current;

        // Pass 1: drop InputSchemaJson from tools until under the byte budget.
        var mutable = servers.Select(s => s with { Tools = s.Tools?.ToList() }).ToList();
        for (var si = mutable.Count - 1; si >= 0; si--)
        {
            var tools = mutable[si].Tools as List<NodeAdvertisedMcpTool>;
            if (tools is null) continue;
            for (var ti = tools.Count - 1; ti >= 0; ti--)
            {
                if (tools[ti].InputSchemaJson is not null)
                {
                    tools[ti] = tools[ti] with { InputSchemaJson = null };
                    var candidate = current with { McpServers = mutable };
                    if (MeasureHelloBytes(candidate) <= NodeLimits.MaxMcpHelloPayloadBytes)
                        return candidate;
                }
            }
        }

        // Pass 2: drop Description from tools.
        for (var si = mutable.Count - 1; si >= 0; si--)
        {
            var tools = mutable[si].Tools as List<NodeAdvertisedMcpTool>;
            if (tools is null) continue;
            for (var ti = tools.Count - 1; ti >= 0; ti--)
            {
                if (tools[ti].Description is not null)
                {
                    tools[ti] = tools[ti] with { Description = null };
                    var candidate = current with { McpServers = mutable };
                    if (MeasureHelloBytes(candidate) <= NodeLimits.MaxMcpHelloPayloadBytes)
                        return candidate;
                }
            }
        }

        // Pass 3: trim trailing tools and servers.
        for (var si = mutable.Count - 1; si >= 0; si--)
        {
            if (mutable[si].Tools is List<NodeAdvertisedMcpTool> tools)
            {
                while (tools.Count > 0)
                {
                    tools.RemoveAt(tools.Count - 1);
                    var candidate = current with { McpServers = mutable };
                    if (MeasureHelloBytes(candidate) <= NodeLimits.MaxMcpHelloPayloadBytes)
                        return candidate;
                }
            }

            mutable.RemoveAt(si);
            var trimmed = current with { McpServers = mutable };
            if (MeasureHelloBytes(trimmed) <= NodeLimits.MaxMcpHelloPayloadBytes)
                return trimmed;
        }

        return current with { McpServers = [] };
    }

    private static int MeasureHelloBytes(NodeHello hello) =>
        JsonSerializer.SerializeToUtf8Bytes(hello, NodeProtocolJsonContext.Default.NodeHello).Length;
}
