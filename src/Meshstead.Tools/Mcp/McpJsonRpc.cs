using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshstead.Mcp;

namespace Meshstead.Tools.Mcp;

/// <summary>Shared JSON-RPC MCP tool discovery schema parsing and call result extraction for HTTP and stdio transports.</summary>
internal static class McpJsonRpc
{
    public const string UiCardMimeType = "application/vnd.meshstead.card+json";
    private const int MaxCspJsonBytes = 16_384;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public sealed record CallPayload(
        string Text,
        IReadOnlyList<McpImageContent> Images,
        string? StructuredContentJson,
        IReadOnlyList<string> CardJsons);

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

        string? uiResourceUri = null;
        var modelVisible = true;
        var appVisible = true;
        if (item.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            string? rawUiUri = null;
            if (meta.TryGetProperty("ui", out var uiMeta) && uiMeta.ValueKind == JsonValueKind.Object)
            {
                if (uiMeta.TryGetProperty("resourceUri", out var uriProp) && uriProp.ValueKind == JsonValueKind.String)
                    rawUiUri = uriProp.GetString();

                if (uiMeta.TryGetProperty("visibility", out var visProp) && visProp.ValueKind == JsonValueKind.Array)
                {
                    modelVisible = false;
                    appVisible = false;
                    foreach (var entry in visProp.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.String) continue;
                        var v = entry.GetString()?.Trim();
                        if (string.Equals(v, "model", StringComparison.OrdinalIgnoreCase))
                            modelVisible = true;
                        else if (string.Equals(v, "app", StringComparison.OrdinalIgnoreCase))
                            appVisible = true;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(rawUiUri)
                && meta.TryGetProperty("ui/resourceUri", out var legacyUriProp)
                && legacyUriProp.ValueKind == JsonValueKind.String)
            {
                rawUiUri = legacyUriProp.GetString();
            }

            if (McpRules.TryNormalizeUiResourceUri(rawUiUri, out var normalizedUri))
                uiResourceUri = normalizedUri;
        }

        return new McpToolSpec(
            remoteName,
            toolName,
            desc,
            schemaJson,
            effect,
            readOnlyHint,
            destructiveHint,
            uiResourceUri,
            modelVisible,
            appVisible);
    }

    public static string ExtractContentText(JsonElement result) => ExtractContent(result).Text;

    public static (string Text, IReadOnlyList<McpImageContent> Images) ExtractContent(JsonElement result)
    {
        var payload = ExtractCallPayload(result);
        return (payload.Text, payload.Images);
    }

    public static CallPayload ExtractCallPayload(JsonElement result)
    {
        string? structuredContentJson = null;
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("structuredContent", out var sc)
            && sc.ValueKind == JsonValueKind.Object)
        {
            var rawSc = sc.GetRawText();
            if (Encoding.UTF8.GetByteCount(rawSc) <= McpAppPartData.MaxStructuredContentBytes)
                structuredContentJson = rawSc;
        }

        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Array)
        {
            return new CallPayload(McpTextSanitizer.Sanitize(result.GetRawText()), [], structuredContentJson, []);
        }

        var parts = new List<string>();
        var images = new List<McpImageContent>();
        var cards = new List<string>();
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
                var resMime = res.TryGetProperty("mimeType", out var resMimeProp) && resMimeProp.ValueKind == JsonValueKind.String
                    ? resMimeProp.GetString()?.Split(';', 2)[0].Trim()
                    : null;
                var isCard = string.Equals(resMime, UiCardMimeType, StringComparison.OrdinalIgnoreCase);

                if (res.TryGetProperty("text", out var rtxt) && rtxt.ValueKind == JsonValueKind.String)
                {
                    var rawText = rtxt.GetString();
                    if (isCard && !string.IsNullOrWhiteSpace(rawText))
                        cards.Add(rawText);
                    parts.Add(McpTextSanitizer.Sanitize(rawText));
                }
                else if (isCard && res.TryGetProperty("blob", out var rblob) && rblob.ValueKind == JsonValueKind.String
                    && TryDecodeUtf8Base64(rblob.GetString(), McpAppPartData.MaxStructuredContentBytes, out var decodedCard))
                {
                    if (!string.IsNullOrWhiteSpace(decodedCard))
                    {
                        cards.Add(decodedCard);
                        parts.Add(McpTextSanitizer.Sanitize(decodedCard));
                    }
                }
                else if (res.TryGetProperty("uri", out var ruri) && ruri.ValueKind == JsonValueKind.String)
                {
                    parts.Add($"[resource: {McpTextSanitizer.Sanitize(ruri.GetString())}]");
                }
            }
            else
                parts.Add(McpTextSanitizer.Sanitize(item.GetRawText()));
        }

        return new CallPayload(
            parts.Count > 0 ? string.Join("\n", parts) : "(empty MCP result)",
            images,
            structuredContentJson,
            cards);
    }

    public static McpResourceResult? TryParseResourceResult(JsonElement result, string expectedUri)
    {
        if (!McpRules.TryNormalizeUiResourceUri(expectedUri, out var normExpectedUri))
            return null;
        if (result.ValueKind != JsonValueKind.Object)
            return null;
        if (!result.TryGetProperty("contents", out var contents) || contents.ValueKind != JsonValueKind.Array)
            return null;

        JsonElement? exactMatch = null;
        string? exactUri = null;
        JsonElement? fallbackMatch = null;
        string? fallbackUri = null;

        foreach (var entry in contents.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var hasPayload = (entry.TryGetProperty("text", out var tp) && tp.ValueKind == JsonValueKind.String)
                || (entry.TryGetProperty("blob", out var bp) && bp.ValueKind == JsonValueKind.String);
            if (!hasPayload) continue;

            if (entry.TryGetProperty("uri", out var uriProp) && uriProp.ValueKind == JsonValueKind.String)
            {
                if (!McpRules.TryNormalizeUiResourceUri(uriProp.GetString(), out var normEntryUri))
                    continue;
                if (string.Equals(normEntryUri, normExpectedUri, StringComparison.Ordinal))
                {
                    exactMatch = entry;
                    exactUri = normEntryUri;
                    break;
                }
                if (fallbackMatch is null)
                {
                    fallbackMatch = entry;
                    fallbackUri = normEntryUri;
                }
            }
            else if (fallbackMatch is null)
            {
                fallbackMatch = entry;
                fallbackUri = normExpectedUri;
            }
        }

        var selected = exactMatch ?? fallbackMatch;
        var resolvedUri = exactUri ?? fallbackUri;
        if (selected is not { } item || resolvedUri is null)
            return null;

        var mimeType = McpAppPartData.DefaultMimeType;
        if (item.TryGetProperty("mimeType", out var mimeProp) && mimeProp.ValueKind == JsonValueKind.String)
        {
            var rawMime = McpTextSanitizer.Sanitize(mimeProp.GetString()).Trim();
            if (rawMime.Length > 0)
            {
                if (rawMime.Length > McpAppPartData.MaxMimeTypeChars
                    || !rawMime.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)
                    || rawMime.Any(char.IsControl))
                {
                    return null;
                }
                mimeType = rawMime;
            }
        }

        string? html = null;
        if (item.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
        {
            var rawText = textProp.GetString() ?? "";
            var byteCount = Encoding.UTF8.GetByteCount(rawText);
            if (byteCount is < 1 or > McpRules.MaxAppResourceBytes)
                return null;
            html = rawText;
        }
        else if (item.TryGetProperty("blob", out var blobProp) && blobProp.ValueKind == JsonValueKind.String)
        {
            if (!TryDecodeUtf8Base64(blobProp.GetString(), McpRules.MaxAppResourceBytes, out var decoded)
                || Encoding.UTF8.GetByteCount(decoded) is < 1 or > McpRules.MaxAppResourceBytes)
            {
                return null;
            }
            html = decoded;
        }

        if (html is null)
            return null;

        string? cspJson = null;
        var clipboardWrite = false;
        var prefersBorder = true;

        var uiMeta = TryGetUiMeta(item) ?? TryGetUiMeta(result);
        if (uiMeta is { } ui)
        {
            if (ui.TryGetProperty("csp", out var cspProp) && cspProp.ValueKind == JsonValueKind.Object)
            {
                var rawCsp = cspProp.GetRawText();
                if (Encoding.UTF8.GetByteCount(rawCsp) <= MaxCspJsonBytes)
                    cspJson = rawCsp;
            }

            if (ui.TryGetProperty("permissions", out var perms) && perms.ValueKind == JsonValueKind.Object
                && perms.TryGetProperty("clipboardWrite", out var cw)
                && cw.ValueKind is JsonValueKind.Object or JsonValueKind.True)
            {
                clipboardWrite = true;
            }

            if (ui.TryGetProperty("prefersBorder", out var pb))
            {
                if (pb.ValueKind == JsonValueKind.False)
                    prefersBorder = false;
                else if (pb.ValueKind == JsonValueKind.True)
                    prefersBorder = true;
            }
        }

        return new McpResourceResult(resolvedUri, mimeType, html, cspJson, clipboardWrite, prefersBorder);
    }

    private static JsonElement? TryGetUiMeta(JsonElement parent)
    {
        if (parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty("_meta", out var meta)
            && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("ui", out var ui)
            && ui.ValueKind == JsonValueKind.Object)
        {
            return ui;
        }
        return null;
    }

    private static bool TryDecodeUtf8Base64(string? base64, int maxDecodedBytes, out string text)
    {
        text = "";
        if (string.IsNullOrWhiteSpace(base64)) return false;

        // Upper bound check before allocating: every 4 non-whitespace chars decode to at most 3 bytes.
        var maxEncodedChars = ((maxDecodedBytes / 3) + 2) * 4 + (maxDecodedBytes / 64);
        if (base64.Length > maxEncodedChars * 2) return false;

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return false;
        }

        if (bytes.Length < 1 || bytes.Length > maxDecodedBytes) return false;

        try
        {
            text = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
