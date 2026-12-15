using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Meshstead.Artifacts;
using Meshstead.Tools;

namespace Meshstead.Mcp;

/// <summary>Sanitized Content-Security-Policy domain allowlist declared by an MCP App resource (<c>_meta.ui.csp</c>).</summary>
public sealed record McpAppCsp(
    IReadOnlyList<string> ConnectDomains,
    IReadOnlyList<string> ResourceDomains,
    IReadOnlyList<string> FrameDomains,
    IReadOnlyList<string> BaseUriDomains)
{
    public static McpAppCsp Empty { get; } = new([], [], [], []);

    [JsonIgnore]
    public bool IsEmpty =>
        ConnectDomains.Count == 0
        && ResourceDomains.Count == 0
        && FrameDomains.Count == 0
        && BaseUriDomains.Count == 0;
}

/// <summary>
/// Persisted part payload for an interactive sandboxed MCP App (<see cref="Meshstead.Rooms.TurnPartKinds.McpApp"/>, version 1).
/// Carries the validated <c>IArtifactFileStore</c> HTML bundle reference, sanitized CSP allowlist, permissions,
/// and secret-scrubbed tool input/output context needed to bootstrap the iframe bridge without live network calls on GET.
/// </summary>
public sealed record McpAppPartData(
    Guid ServerId,
    string ServerSlug,
    string ServerName,
    string RemoteToolName,
    string ResourceUri,
    string Title,
    string? ArtifactId,
    string MimeType,
    McpAppCsp? Csp,
    bool ClipboardWrite,
    bool PrefersBorder,
    string? ToolInputJson,
    string? ToolResultText,
    string? StructuredContentJson,
    bool IsError,
    bool Untrusted,
    string Source = McpAppPartData.DefaultSource)
{
    public const string DefaultMimeType = "text/html;profile=mcp-app";
    public const string DefaultSource = "org-mcp";
    public const int MaxTitleChars = 140;
    public const int MaxRemoteToolNameChars = 128;
    public const int MaxMimeTypeChars = 128;
    public const int MaxSourceChars = 64;
    public const int MaxToolInputBytes = 16_384;
    public const int MaxToolResultBytes = 32_768;
    public const int MaxStructuredContentBytes = 32_768;
    public const int MaxCspDomainsPerDirective = 32;
    private const int MaxSummaryChars = 500;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions);

    /// <summary>Parses a JSON CSP object (<c>{ connectDomains, resourceDomains, frameDomains, baseUriDomains }</c>) and sanitizes every origin.</summary>
    public static McpAppCsp? TryParseCspJson(string? json, bool allowLocalhost = false)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var root = doc.RootElement;
            var csp = new McpAppCsp(
                ReadSanitizedOrigins(root, "connectDomains", allowLocalhost),
                ReadSanitizedOrigins(root, "resourceDomains", allowLocalhost),
                ReadSanitizedOrigins(root, "frameDomains", allowLocalhost),
                ReadSanitizedOrigins(root, "baseUriDomains", allowLocalhost));
            return csp.IsEmpty ? null : csp;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Sanitizes an existing <see cref="McpAppCsp"/> instance via <see cref="McpRules.TrySanitizeCspOrigin"/>.</summary>
    public static McpAppCsp? SanitizeCsp(McpAppCsp? raw, bool allowLocalhost = false)
    {
        if (raw is null) return null;
        var csp = new McpAppCsp(
            SanitizeOriginList(raw.ConnectDomains, allowLocalhost),
            SanitizeOriginList(raw.ResourceDomains, allowLocalhost),
            SanitizeOriginList(raw.FrameDomains, allowLocalhost),
            SanitizeOriginList(raw.BaseUriDomains, allowLocalhost));
        return csp.IsEmpty ? null : csp;
    }

    /// <summary>Validates and normalizes all fields of an MCP App part. Returns null when required invariants fail.</summary>
    public static McpAppPartData? CreateValidated(
        Guid serverId,
        string? serverSlug,
        string? serverName,
        string? remoteToolName,
        string? resourceUri,
        string? title,
        string? artifactId,
        string? mimeType,
        McpAppCsp? csp,
        bool clipboardWrite,
        bool prefersBorder,
        string? toolInputJson,
        string? toolResultText,
        string? structuredContentJson,
        bool isError,
        bool untrusted,
        string? source = DefaultSource)
    {
        if (serverId == Guid.Empty) return null;

        var cleanSlug = SanitizeAndTrim(serverSlug);
        if (cleanSlug.Length is 0 or > 64) return null;

        var cleanToolName = SanitizeAndTrim(remoteToolName);
        if (cleanToolName.Length is 0 or > MaxRemoteToolNameChars) return null;

        if (!McpRules.TryNormalizeUiResourceUri(resourceUri, out var normUri))
            return null;

        string? cleanArtifactId = null;
        if (!string.IsNullOrEmpty(artifactId))
        {
            if (!ArtifactIds.IsValid(artifactId)) return null;
            cleanArtifactId = artifactId;
        }

        var cleanMime = NormalizeMimeType(mimeType);
        if (cleanMime is null) return null;

        var cleanServerName = SanitizeAndTrim(serverName);
        if (cleanServerName.Length == 0) cleanServerName = cleanSlug;
        cleanServerName = ClampChars(cleanServerName, McpRules.MaxNameLength);

        var cleanTitle = SanitizeAndTrim(title);
        if (cleanTitle.Length == 0) cleanTitle = cleanToolName;
        cleanTitle = ClampChars(cleanTitle, MaxTitleChars);

        var cleanSource = SanitizeAndTrim(source);
        if (cleanSource.Length == 0) cleanSource = DefaultSource;
        cleanSource = ClampChars(cleanSource, MaxSourceChars);

        var sanitizedCsp = SanitizeCsp(csp);
        var effectiveClipboardWrite = clipboardWrite && !untrusted;

        var cleanInputJson = NormalizeCappedJson(toolInputJson, MaxToolInputBytes);
        var cleanStructuredJson = NormalizeCappedJson(structuredContentJson, MaxStructuredContentBytes);
        var cleanResultText = NormalizeCappedText(toolResultText, MaxToolResultBytes);

        return new McpAppPartData(
            serverId,
            cleanSlug,
            cleanServerName,
            cleanToolName,
            normUri,
            cleanTitle,
            cleanArtifactId,
            cleanMime,
            sanitizedCsp,
            effectiveClipboardWrite,
            prefersBorder,
            cleanInputJson,
            cleanResultText,
            cleanStructuredJson,
            isError,
            untrusted,
            cleanSource);
    }

    /// <summary>Strictly parses and re-validates a persisted JSON <see cref="McpAppPartData"/> payload.</summary>
    public static McpAppPartData? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var raw = JsonSerializer.Deserialize<McpAppPartData>(json, SerializerOptions);
            if (raw is null) return null;

            // Enforce persisted byte caps strictly when parsing stored payloads.
            if (raw.ToolInputJson is not null && Encoding.UTF8.GetByteCount(raw.ToolInputJson) > MaxToolInputBytes)
                return null;
            if (raw.ToolResultText is not null && Encoding.UTF8.GetByteCount(raw.ToolResultText) > MaxToolResultBytes)
                return null;
            if (raw.StructuredContentJson is not null && Encoding.UTF8.GetByteCount(raw.StructuredContentJson) > MaxStructuredContentBytes)
                return null;

            return CreateValidated(
                raw.ServerId,
                raw.ServerSlug,
                raw.ServerName,
                raw.RemoteToolName,
                raw.ResourceUri,
                raw.Title,
                raw.ArtifactId,
                raw.MimeType,
                raw.Csp,
                raw.ClipboardWrite,
                raw.PrefersBorder,
                raw.ToolInputJson,
                raw.ToolResultText,
                raw.StructuredContentJson,
                raw.IsError,
                raw.Untrusted,
                raw.Source);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns a copy of this MCP App payload with text and JSON fields scrubbed through <paramref name="scrubber"/>
    /// so held secrets and key shapes are never persisted in <c>TurnPartAdded.DataJson</c> or <c>Summary</c>.
    /// </summary>
    public McpAppPartData Scrub(Func<string, string> scrubber)
    {
        ArgumentNullException.ThrowIfNull(scrubber);

        var scrubbedServerName = ClampChars(SanitizeAndTrim(scrubber(ServerName)), McpRules.MaxNameLength);
        if (scrubbedServerName.Length == 0) scrubbedServerName = ServerSlug;

        var scrubbedTitle = ClampChars(SanitizeAndTrim(scrubber(Title)), MaxTitleChars);
        if (scrubbedTitle.Length == 0) scrubbedTitle = RemoteToolName;

        var scrubbedInput = ScrubJson(ToolInputJson, MaxToolInputBytes, scrubber);
        var scrubbedStructured = ScrubJson(StructuredContentJson, MaxStructuredContentBytes, scrubber);
        var scrubbedResult = ToolResultText is null
            ? null
            : NormalizeCappedText(scrubber(ToolResultText), MaxToolResultBytes);

        return this with
        {
            ServerName = scrubbedServerName,
            Title = scrubbedTitle,
            ToolInputJson = scrubbedInput,
            ToolResultText = scrubbedResult,
            StructuredContentJson = scrubbedStructured,
        };
    }

    /// <summary>Deterministic plain-text summary for LLM recall and external channels.</summary>
    public string Summary()
    {
        var sb = new StringBuilder();
        sb.Append("MCP App: ").Append(Title).Append(" (").Append(ServerName).Append(" · ").Append(RemoteToolName).Append(')');
        if (!string.IsNullOrWhiteSpace(ToolResultText))
        {
            var single = ToolResultText.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (single.Length > 200)
                single = single[..TextCuts.End(single, 199)] + "…";
            sb.Append(": ").Append(single);
        }

        var result = sb.ToString();
        return result.Length <= MaxSummaryChars ? result : result[..TextCuts.End(result, MaxSummaryChars)];
    }

    private static string? NormalizeMimeType(string? raw)
    {
        var cleaned = SanitizeAndTrim(raw);
        if (cleaned.Length == 0) return DefaultMimeType;
        if (cleaned.Length > MaxMimeTypeChars) return null;
        if (!cleaned.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var ch in cleaned)
        {
            if (char.IsControl(ch)) return null;
        }
        return cleaned;
    }

    private static string? NormalizeCappedJson(string? raw, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (Encoding.UTF8.GetByteCount(trimmed) > maxBytes) return null;
        try
        {
            using var _ = JsonDocument.Parse(trimmed);
            return trimmed;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? NormalizeCappedText(string? raw, int maxBytes)
    {
        if (raw is null) return null;
        var sanitized = McpTextSanitizer.Sanitize(raw);
        if (sanitized.Length == 0) return null;
        return ClampUtf8Bytes(sanitized, maxBytes);
    }

    private static string? ScrubJson(string? json, int maxBytes, Func<string, string> scrubber)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (node is null) return null;
        var scrubbed = ScrubJsonNode(node, scrubber);
        var serialized = scrubbed?.ToJsonString();
        if (serialized is null || Encoding.UTF8.GetByteCount(serialized) > maxBytes)
            return null;
        return serialized;
    }

    private static JsonNode? ScrubJsonNode(JsonNode? node, Func<string, string> scrubber)
    {
        switch (node)
        {
            case JsonObject obj:
                var nextObj = new JsonObject();
                foreach (var (key, val) in obj)
                {
                    var scrubbedKey = McpTextSanitizer.Sanitize(scrubber(key));
                    if (!nextObj.ContainsKey(scrubbedKey))
                        nextObj[scrubbedKey] = ScrubJsonNode(val, scrubber);
                }
                return nextObj;

            case JsonArray arr:
                var nextArr = new JsonArray();
                foreach (var item in arr)
                    nextArr.Add(ScrubJsonNode(item, scrubber));
                return nextArr;

            case JsonValue val when val.TryGetValue<string>(out var str):
                return JsonValue.Create(McpTextSanitizer.Sanitize(scrubber(str)));

            default:
                return node?.DeepClone();
        }
    }

    private static IReadOnlyList<string> ReadSanitizedOrigins(JsonElement root, string prop, bool allowLocalhost)
    {
        if (!root.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                list.Add(item.GetString() ?? "");
        }
        return SanitizeOriginList(list, allowLocalhost);
    }

    private static IReadOnlyList<string> SanitizeOriginList(IReadOnlyList<string>? items, bool allowLocalhost)
    {
        if (items is not { Count: > 0 }) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(Math.Min(items.Count, MaxCspDomainsPerDirective));
        foreach (var raw in items)
        {
            if (result.Count >= MaxCspDomainsPerDirective) break;
            if (McpRules.TrySanitizeCspOrigin(raw, out var origin, allowLocalhost) && seen.Add(origin))
                result.Add(origin);
        }
        return result;
    }

    private static string SanitizeAndTrim(string? value) =>
        value is null ? "" : McpTextSanitizer.Sanitize(value).Trim();

    private static string ClampChars(string value, int max) =>
        value.Length <= max ? value : value[..TextCuts.End(value, max)];

    private static string ClampUtf8Bytes(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes) return value;

        // Binary search the longest UTF-16 prefix (respecting surrogate pairs) whose UTF-8 byte count <= maxBytes.
        var low = 0;
        var high = value.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            var safeEnd = TextCuts.End(value, mid);
            if (Encoding.UTF8.GetByteCount(value.AsSpan(0, safeEnd)) <= maxBytes)
                low = mid;
            else
                high = mid - 1;
        }
        return value[..TextCuts.End(value, low)];
    }
}
