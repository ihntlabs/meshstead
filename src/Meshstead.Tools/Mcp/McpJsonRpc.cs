using System.Text.Json;
using System.Text.Json.Nodes;
using Meshstead.Mcp;

namespace Meshstead.Tools.Mcp;

/// <summary>Shared JSON-RPC MCP tool discovery schema parsing and call result extraction for HTTP and stdio transports.</summary>
internal static class McpJsonRpc
{
    public static McpToolSpec? TryParseToolSpec(string slug, JsonElement item, ISet<string> usedNames)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        if (!item.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String) return null;
        var remoteName = nameProp.GetString()?.Trim();
        if (string.IsNullOrEmpty(remoteName)) return null;

        var toolName = McpRules.BuildToolName(slug, remoteName, usedNames);
        var desc = item.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String
            ? descProp.GetString()?.Trim() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(desc)) desc = $"Calls remote MCP tool '{remoteName}'.";
        desc = Truncate(desc, McpRules.MaxToolDescriptionLength);

        var schemaJson = """{"type":"object","properties":{}}""";
        if (item.TryGetProperty("inputSchema", out var schemaProp) && schemaProp.ValueKind == JsonValueKind.Object)
        {
            var node = JsonNode.Parse(schemaProp.GetRawText()) as JsonObject;
            if (node is not null)
            {
                node["type"] ??= "object";
                schemaJson = node.ToJsonString();
            }
        }

        var readOnlyHint = false;
        var destructiveHint = false;
        if (item.TryGetProperty("annotations", out var ann) && ann.ValueKind == JsonValueKind.Object)
        {
            readOnlyHint = ann.TryGetProperty("readOnlyHint", out var ro) && ro.ValueKind == JsonValueKind.True;
            destructiveHint = ann.TryGetProperty("destructiveHint", out var de) && de.ValueKind == JsonValueKind.True;
        }

        var effect = destructiveHint ? ToolEffect.Destructive
            : readOnlyHint ? ToolEffect.Read
            : ToolEffect.Write;

        return new McpToolSpec(remoteName, toolName, desc, schemaJson, effect, readOnlyHint, destructiveHint);
    }

    public static string ExtractContentText(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return result.GetRawText();

        var parts = new List<string>();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (type == "text" && item.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                parts.Add(txt.GetString() ?? "");
            else if (type == "image")
                parts.Add($"[image: {(item.TryGetProperty("mimeType", out var mime) && mime.ValueKind == JsonValueKind.String ? mime.GetString() : "binary")}]");
            else if (type == "resource" && item.TryGetProperty("resource", out var res) && res.ValueKind == JsonValueKind.Object)
            {
                if (res.TryGetProperty("text", out var rtxt) && rtxt.ValueKind == JsonValueKind.String)
                    parts.Add(rtxt.GetString() ?? "");
                else if (res.TryGetProperty("uri", out var ruri) && ruri.ValueKind == JsonValueKind.String)
                    parts.Add($"[resource: {ruri.GetString()}]");
            }
            else
                parts.Add(item.GetRawText());
        }
        return parts.Count > 0 ? string.Join("\n", parts) : "(empty MCP result)";
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
