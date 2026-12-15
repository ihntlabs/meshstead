using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshstead.Tools;

namespace Meshstead.Devices;

/// <summary>
/// Deterministic <c>device_mcp_&lt;serverSlug&gt;_&lt;normalizedTool&gt;</c> naming and schema helpers
/// shared across <c>Meshstead.Agent</c>, <c>Meshstead.Tools</c>, and <c>Meshstead.Web</c>.
/// </summary>
public static class DeviceMcpNaming
{
    public const string Prefix = "device_mcp_";
    public const int MaxToolNameLength = 64;

    public static bool IsDeviceMcpToolName(string? toolName) =>
        !string.IsNullOrEmpty(toolName)
        && toolName.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>
    /// Normalizes a server slug or remote tool name segment to lowercase ASCII <c>[a-z0-9_]</c>,
    /// collapsing consecutive underscores and trimming leading/trailing underscores.
    /// </summary>
    public static string NormalizeSegment(string? raw, string fallback = "tool")
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var sb = new StringBuilder(raw.Length);
        var lastUnderscore = false;
        foreach (var ch in raw.Trim())
        {
            var mapped = ch is >= 'a' and <= 'z' ? ch
                : ch is >= 'A' and <= 'Z' ? (char)(ch + 32)
                : ch is >= '0' and <= '9' ? ch
                : '_';
            if (mapped == '_')
            {
                if (sb.Length == 0 || lastUnderscore) continue;
                lastUnderscore = true;
                sb.Append('_');
            }
            else
            {
                lastUnderscore = false;
                sb.Append(mapped);
            }
        }

        var result = sb.ToString().TrimEnd('_');
        return result.Length > 0 ? result : fallback;
    }

    /// <summary>
    /// Formats a deterministic tool name <c>device_mcp_&lt;serverSlug&gt;_&lt;normalizedTool&gt;</c>
    /// capped at 64 characters (appending a 6-hex-char SHA-256 suffix when truncated).
    /// </summary>
    public static string BuildToolName(string serverSlug, string remoteToolName)
    {
        var slugPart = NormalizeSegment(serverSlug, "app");
        var toolPart = NormalizeSegment(remoteToolName, "tool");
        var full = $"{Prefix}{slugPart}_{toolPart}";
        if (full.Length <= MaxToolNameLength)
            return full;

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{serverSlug}:{remoteToolName}"));
        var shortHash = Convert.ToHexStringLower(hashBytes.AsSpan(0, 3)); // 6 hex chars
        var maxStem = MaxToolNameLength - 7; // "_" + 6 hex chars
        var stem = full[..Math.Min(full.Length, maxStem)].TrimEnd('_');
        return $"{stem}_{shortHash}";
    }

    /// <summary>
    /// Normalizes an advertised MCP tool's <c>InputSchemaJson</c> to a valid JSON object schema,
    /// optionally injecting an optional <c>"device"</c> string property when multiple online
    /// devices expose the same MCP server slug.
    /// </summary>
    public static string BuildParametersSchema(string? inputSchemaJson, bool includeDeviceSelector)
    {
        const string fallbackSchema = """{"type":"object","properties":{}}""";
        JsonObject? root = null;
        if (!string.IsNullOrWhiteSpace(inputSchemaJson))
        {
            try
            {
                root = JsonNode.Parse(inputSchemaJson) as JsonObject;
            }
            catch (JsonException)
            {
                root = null;
            }
        }

        root ??= JsonNode.Parse(fallbackSchema)!.AsObject();
        if (root["type"] is null)
            root["type"] = "object";

        if (includeDeviceSelector)
        {
            var props = root["properties"] as JsonObject;
            if (props is null)
            {
                props = new JsonObject();
                root["properties"] = props;
            }

            if (props["device"] is null)
            {
                props["device"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Optional paired device slug, name, or ID when multiple online devices expose this app.",
                };
            }
        }

        return root.ToJsonString();
    }

    /// <summary>
    /// Builds a <see cref="ToolDefinition"/> for a local app MCP tool advertised on a personal
    /// <c>meshstead-node</c>. Shared by <c>DeviceMcpDynamicTool</c>, <c>DecideNextHandler</c>,
    /// and <c>ToolSearchTool</c>.
    /// </summary>
    public static ToolDefinition BuildToolDefinition(
        NodeBridgeMcpServerInfo server,
        NodeBridgeMcpToolInfo spec,
        bool includeDeviceSelector = false)
    {
        var toolName = BuildToolName(server.Slug, spec.RemoteName);
        var description = string.IsNullOrWhiteSpace(spec.Description)
            ? $"Run {spec.RemoteName} on local {server.Name} MCP server."
            : spec.Description.Trim();
        var schema = BuildParametersSchema(spec.InputSchemaJson, includeDeviceSelector);

        var isAllow = string.Equals(server.Posture, "Allow", StringComparison.OrdinalIgnoreCase);
        var effect = isAllow && spec.DestructiveHint == true
            ? ToolEffect.Destructive
            : spec.ReadOnlyHint == true
                ? ToolEffect.Read
                : ToolEffect.Write;

        return new ToolDefinition(
            toolName,
            description,
            schema,
            effect,
            TimeSpan.FromSeconds(60),
            Group: $"Local App: {server.Name}");
    }
}
