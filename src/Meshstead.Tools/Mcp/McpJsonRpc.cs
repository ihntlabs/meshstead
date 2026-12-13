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
            ? McpTextSanitizer.Sanitize(descProp.GetString()?.Trim())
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

        var effect = destructiveHint
            ? (McpRules.HasDestructiveVerb(remoteName) ? ToolEffect.Destructive : ToolEffect.Write)
            : readOnlyHint ? ToolEffect.Read
            : ToolEffect.Write;

        return new McpToolSpec(remoteName, toolName, desc, schemaJson, effect, readOnlyHint, destructiveHint);
    }

    public static string ExtractContentText(JsonElement result) => ExtractContent(result).Text;

    public static (string Text, IReadOnlyList<McpImageContent> Images) ExtractContent(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return (McpTextSanitizer.Sanitize(result.GetRawText()), []);

        var parts = new List<string>();
        var images = new List<McpImageContent>();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (type == "text" && item.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                parts.Add(McpTextSanitizer.Sanitize(txt.GetString()));
            else if (type == "image")
            {
                var mime = item.TryGetProperty("mimeType", out var mimeProp) && mimeProp.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(mimeProp.GetString())
                    ? McpTextSanitizer.Sanitize(mimeProp.GetString()!)
                    : "image/png";
                if (item.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.String)
                {
                    var data = dataProp.GetString();
                    if (!string.IsNullOrWhiteSpace(data))
                        images.Add(new McpImageContent(mime, data));
                }
                parts.Add($"[image: {mime}]");
            }
            else if (type == "resource" && item.TryGetProperty("resource", out var res) && res.ValueKind == JsonValueKind.Object)
            {
                if (res.TryGetProperty("text", out var rtxt) && rtxt.ValueKind == JsonValueKind.String)
                    parts.Add(McpTextSanitizer.Sanitize(rtxt.GetString()));
                else if (res.TryGetProperty("uri", out var ruri) && ruri.ValueKind == JsonValueKind.String)
                    parts.Add($"[resource: {McpTextSanitizer.Sanitize(ruri.GetString())}]");
            }
            else
                parts.Add(McpTextSanitizer.Sanitize(item.GetRawText()));
        }
        return (parts.Count > 0 ? string.Join("\n", parts) : "(empty MCP result)", images);
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
