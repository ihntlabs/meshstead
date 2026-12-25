using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.Jobs;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Mcp;

/// <summary>A candidate MCP tool available to an agent, pairing its server metadata and tool spec.</summary>
public sealed record McpToolSearchCandidate(McpServer Server, McpToolSpec Spec);

/// <summary>Summary of an MCP server with tools matching or deferred behind <c>tool_search</c>.</summary>
public sealed record McpServerSummary(
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("tool_count")] int ToolCount);

/// <summary>Summary of a built-in tool group with tools matching or deferred behind <c>tool_search</c>.</summary>
public sealed record ToolGroupSummary(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("tool_count")] int ToolCount);

/// <summary>
/// A searchable tool candidate for <c>tool_search</c>, representing either a built-in/plugin tool or an MCP tool.
/// </summary>
public sealed record UnifiedToolSearchCandidate(
    string ToolName,
    string Group,
    string Description,
    string ParametersSchema,
    ToolEffect Effect,
    bool IsMcp,
    string? ServerSlug = null,
    string? ServerName = null,
    string? RemoteName = null)
{
    public static UnifiedToolSearchCandidate FromBuiltIn(ToolDefinition tool) => new(
        tool.Name,
        tool.Group,
        tool.Description,
        tool.ParametersSchema,
        tool.Effect,
        IsMcp: false);

    public static UnifiedToolSearchCandidate FromMcp(McpServer server, McpToolSpec spec) => new(
        spec.ToolName,
        server.Slug,
        spec.Description,
        spec.ParametersSchema,
        spec.Effect,
        IsMcp: true,
        ServerSlug: server.Slug,
        ServerName: server.Name,
        RemoteName: spec.RemoteName);
}

/// <summary>
/// Shared search, formatting, and discovery-extraction helpers for deferred MCP tool folding (<c>tool_search</c>).
/// Used by both <c>ToolSearchTool</c> (in <c>Meshstead.Tools</c>) and <c>McpToolFolding</c> (in <c>Meshstead.Agent</c>).
/// </summary>
public static class McpToolSearch
{
    public const string ToolName = "tool_search";
    public const int DefaultMinToolsToFold = 12;
    public const int DefaultMinTotalToolsToFold = 20;
    public const double DefaultContextShareThreshold = 0.05;
    public const int DefaultLimit = 8;
    public const int MaxLimit = 15;

    /// <summary>
    /// Built-in tool groups eligible to defer behind <c>tool_search</c> when total offered tools exceed threshold.
    /// Single source of truth shared by <c>UnifiedToolFolding</c> and <c>ToolSearchTool</c> so dormant/core tools
    /// (such as Wall-1 <c>device_*</c> tools or unconfigured <c>web_search</c>/<c>generate_image</c>/<c>mail_*</c>)
    /// are never leaked through <c>tool_search</c>.
    /// </summary>
    public static readonly IReadOnlySet<string> SpecialtyBuiltInGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Admin",
        "MCP Management",
        ToolGroups.Boards,
        ToolGroups.Apps,
        ToolGroups.Lists,
        ToolGroups.Vault,
        ToolGroups.Jobs,
        "Home Assistant",
        "HomeAssistant",
        ToolGroups.Knowledge,
    };

    public static bool IsFoldableBuiltIn(
        ToolDefinition tool,
        bool pinBoards = false,
        bool pinKnowledge = false,
        bool pinJobCheck = false)
    {
        if (string.Equals(tool.Name, ToolName, StringComparison.Ordinal))
            return false;
        if (pinBoards && string.Equals(tool.Group, ToolGroups.Boards, StringComparison.OrdinalIgnoreCase))
            return false;
        if (pinKnowledge && string.Equals(tool.Group, ToolGroups.Knowledge, StringComparison.OrdinalIgnoreCase))
            return false;
        if (pinJobCheck && string.Equals(tool.Name, JobTools.Check, StringComparison.Ordinal))
            return false;
        return SpecialtyBuiltInGroups.Contains(tool.Group);
    }

    private static readonly char[] QuerySeparators = [' ', '\t', '\r', '\n', '_', '-', '.', '/', ':'];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static IReadOnlyList<McpToolSearchCandidate> Search(
        IReadOnlyList<McpToolSearchCandidate> candidates,
        string? query,
        string? serverFilter = null,
        int limit = DefaultLimit)
    {
        if (candidates.Count == 0) return [];

        var boundedLimit = Math.Clamp(limit, 1, MaxLimit);
        IEnumerable<McpToolSearchCandidate> filtered = candidates;
        if (!string.IsNullOrWhiteSpace(serverFilter))
        {
            var sf = serverFilter.Trim();
            filtered = filtered.Where(c =>
                string.Equals(c.Server.Slug, sf, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Server.Name, sf, StringComparison.OrdinalIgnoreCase)
                || c.Server.Slug.Contains(sf, StringComparison.OrdinalIgnoreCase)
                || c.Server.Name.Contains(sf, StringComparison.OrdinalIgnoreCase));
        }

        var list = filtered.ToList();
        if (list.Count == 0) return [];

        var trimmedQuery = query?.Trim() ?? "";
        if (trimmedQuery.Length == 0 || trimmedQuery == "*")
        {
            return [.. list
                .OrderBy(c => c.Server.Slug, StringComparer.Ordinal)
                .ThenBy(c => c.Spec.ToolName, StringComparer.Ordinal)
                .Take(boundedLimit)];
        }

        var terms = trimmedQuery.Split(QuerySeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var scored = new List<(McpToolSearchCandidate Candidate, int Score)>();

        foreach (var c in list)
        {
            var score = Score(c, trimmedQuery, terms);
            if (score > 0)
                scored.Add((c, score));
        }

        return [.. scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Candidate.Spec.ToolName, StringComparer.Ordinal)
            .Take(boundedLimit)
            .Select(x => x.Candidate)];
    }

    private static int Score(McpToolSearchCandidate candidate, string rawQuery, string[] terms)
    {
        var toolName = candidate.Spec.ToolName;
        var remoteName = candidate.Spec.RemoteName;
        var description = candidate.Spec.Description;
        var slug = candidate.Server.Slug;
        var serverName = candidate.Server.Name;

        var score = 0;
        if (string.Equals(toolName, rawQuery, StringComparison.OrdinalIgnoreCase)
            || string.Equals(remoteName, rawQuery, StringComparison.OrdinalIgnoreCase))
        {
            score += 120;
        }
        else if (toolName.Contains(rawQuery, StringComparison.OrdinalIgnoreCase)
            || remoteName.Contains(rawQuery, StringComparison.OrdinalIgnoreCase))
        {
            score += 40;
        }

        var matchedTerms = 0;
        foreach (var term in terms)
        {
            var termMatched = false;
            if (remoteName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || toolName.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 15;
                termMatched = true;
            }
            if (slug.Contains(term, StringComparison.OrdinalIgnoreCase)
                || serverName.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 10;
                termMatched = true;
            }
            if (description.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 5;
                termMatched = true;
            }
            if (termMatched) matchedTerms++;
        }

        if (terms.Length > 1 && matchedTerms == terms.Length)
            score += 25;

        return score;
    }

    public static string FormatResult(
        IReadOnlyList<McpToolSearchCandidate> allCandidates,
        IReadOnlyList<McpToolSearchCandidate> matches,
        string? query)
    {
        var servers = allCandidates
            .GroupBy(c => (c.Server.Slug, c.Server.Name))
            .OrderBy(g => g.Key.Slug, StringComparer.Ordinal)
            .Select(g => new McpServerSummary(g.Key.Slug, g.Key.Name, g.Count()))
            .ToList();

        var tools = new List<object>(matches.Count);
        foreach (var m in matches)
        {
            JsonElement schemaElement;
            try
            {
                using var doc = JsonDocument.Parse(m.Spec.ParametersSchema);
                schemaElement = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                using var doc = JsonDocument.Parse("""{"type":"object","properties":{}}""");
                schemaElement = doc.RootElement.Clone();
            }

            tools.Add(new
            {
                tool_name = m.Spec.ToolName,
                server = m.Server.Slug,
                remote_name = m.Spec.RemoteName,
                description = m.Spec.Description,
                effect = m.Spec.Effect.ToString().ToLowerInvariant(),
                parameters_schema = schemaElement,
            });
        }

        return JsonSerializer.Serialize(new
        {
            query = string.IsNullOrWhiteSpace(query) ? null : query.Trim(),
            total_available = allCandidates.Count,
            servers,
            matched_tool_names = matches.Select(m => m.Spec.ToolName).ToList(),
            tools,
        }, JsonOptions);
    }

    /// <summary>
    /// Extracts discovered MCP tool names (preserving first-discovery order) from completed <c>tool_search</c> results
    /// and any <c>mcp_*</c> tools already called in <paramref name="steps"/>.
    /// </summary>
    public static IReadOnlyList<string> ExtractDiscoveredToolNames(IEnumerable<TurnStepRecord> steps)
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string name)
        {
            if (!string.IsNullOrWhiteSpace(name) && seen.Add(name))
                ordered.Add(name);
        }

        foreach (var step in steps.OrderBy(s => s.Version).ThenBy(s => s.Step))
        {
            foreach (var call in step.Calls)
            {
                if (call.Withheld) continue;

                if (!string.Equals(call.Tool, ToolName, StringComparison.Ordinal))
                    Add(call.Tool);

                if (!string.Equals(call.Tool, ToolName, StringComparison.Ordinal)
                    || call.State != StepCallState.Done
                    || call.Outcome != ToolOutcome.Succeeded
                    || string.IsNullOrWhiteSpace(call.Content))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(call.Content);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object
                        && doc.RootElement.TryGetProperty("matched_tool_names", out var arr)
                        && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in arr.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name)
                                Add(name);
                        }
                    }
                }
                catch (JsonException)
                {
                    // Ignore malformed or pruned tool_search payloads.
                }
            }
        }

        return ordered;
    }

    /// <summary>Formats a concise summary of deferred MCP servers, e.g. "playwright (22), github (18)".</summary>
    public static string FormatServerCounts(IReadOnlyList<McpServerSummary> servers) =>
        string.Join(", ", servers.Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.Slug} ({s.ToolCount})")));

    /// <summary>Formats a concise summary of deferred built-in tool groups, e.g. "Admin (5), Boards (7)".</summary>
    public static string FormatGroupCounts(IReadOnlyList<ToolGroupSummary> groups) =>
        string.Join(", ", groups.Select(g => string.Create(CultureInfo.InvariantCulture, $"{g.Group} ({g.ToolCount})")));

    /// <summary>Searches both built-in specialty tools and MCP tools by keyword and optional server/group filter.</summary>
    public static IReadOnlyList<UnifiedToolSearchCandidate> SearchUnified(
        IReadOnlyList<UnifiedToolSearchCandidate> candidates,
        string? query,
        string? filter = null,
        int limit = DefaultLimit)
    {
        if (candidates.Count == 0) return [];

        var boundedLimit = Math.Clamp(limit, 1, MaxLimit);
        IEnumerable<UnifiedToolSearchCandidate> filtered = candidates;
        if (!string.IsNullOrWhiteSpace(filter))
        {
            var f = filter.Trim();
            filtered = filtered.Where(c =>
                string.Equals(c.Group, f, StringComparison.OrdinalIgnoreCase)
                || c.Group.Contains(f, StringComparison.OrdinalIgnoreCase)
                || (c.ServerSlug is not null && (string.Equals(c.ServerSlug, f, StringComparison.OrdinalIgnoreCase) || c.ServerSlug.Contains(f, StringComparison.OrdinalIgnoreCase)))
                || (c.ServerName is not null && (string.Equals(c.ServerName, f, StringComparison.OrdinalIgnoreCase) || c.ServerName.Contains(f, StringComparison.OrdinalIgnoreCase))));
        }

        var list = filtered.ToList();
        if (list.Count == 0) return [];

        var trimmedQuery = query?.Trim() ?? "";
        if (trimmedQuery.Length == 0 || trimmedQuery == "*")
        {
            return [.. list
                .OrderBy(c => c.IsMcp ? 1 : 0)
                .ThenBy(c => c.Group, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ToolName, StringComparer.Ordinal)
                .Take(boundedLimit)];
        }

        var terms = trimmedQuery.Split(QuerySeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var scored = new List<(UnifiedToolSearchCandidate Candidate, int Score)>();

        foreach (var c in list)
        {
            var score = ScoreUnified(c, trimmedQuery, terms);
            if (score > 0)
                scored.Add((c, score));
        }

        return [.. scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Candidate.ToolName, StringComparer.Ordinal)
            .Take(boundedLimit)
            .Select(x => x.Candidate)];
    }

    private static int ScoreUnified(UnifiedToolSearchCandidate candidate, string rawQuery, string[] terms)
    {
        var toolName = candidate.ToolName;
        var remoteName = candidate.RemoteName ?? "";
        var description = candidate.Description;
        var group = candidate.Group;
        var serverSlug = candidate.ServerSlug ?? "";
        var serverName = candidate.ServerName ?? "";

        var score = 0;
        if (string.Equals(toolName, rawQuery, StringComparison.OrdinalIgnoreCase)
            || (remoteName.Length > 0 && string.Equals(remoteName, rawQuery, StringComparison.OrdinalIgnoreCase)))
        {
            score += 120;
        }
        else if (toolName.Contains(rawQuery, StringComparison.OrdinalIgnoreCase)
            || (remoteName.Length > 0 && remoteName.Contains(rawQuery, StringComparison.OrdinalIgnoreCase)))
        {
            score += 40;
        }

        var matchedTerms = 0;
        foreach (var term in terms)
        {
            var termMatched = false;
            if (toolName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (remoteName.Length > 0 && remoteName.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                score += 15;
                termMatched = true;
            }
            if (group.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (serverSlug.Length > 0 && serverSlug.Contains(term, StringComparison.OrdinalIgnoreCase))
                || (serverName.Length > 0 && serverName.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                score += 10;
                termMatched = true;
            }
            if (description.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                score += 5;
                termMatched = true;
            }
            if (termMatched) matchedTerms++;
        }

        if (terms.Length > 1 && matchedTerms == terms.Length)
            score += 25;

        return score;
    }

    public static string FormatUnifiedResult(
        IReadOnlyList<UnifiedToolSearchCandidate> allCandidates,
        IReadOnlyList<UnifiedToolSearchCandidate> matches,
        string? query)
    {
        var servers = allCandidates
            .Where(c => c.IsMcp && c.ServerSlug is not null)
            .GroupBy(c => (Slug: c.ServerSlug!, Name: c.ServerName ?? c.ServerSlug!))
            .OrderBy(g => g.Key.Slug, StringComparer.Ordinal)
            .Select(g => new McpServerSummary(g.Key.Slug, g.Key.Name, g.Count()))
            .ToList();

        var groups = allCandidates
            .Where(c => !c.IsMcp)
            .GroupBy(c => c.Group, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ToolGroupSummary(g.First().Group, g.Count()))
            .ToList();

        var tools = new List<object>(matches.Count);
        foreach (var m in matches)
        {
            JsonElement schemaElement;
            try
            {
                using var doc = JsonDocument.Parse(m.ParametersSchema);
                schemaElement = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                using var doc = JsonDocument.Parse("""{"type":"object","properties":{}}""");
                schemaElement = doc.RootElement.Clone();
            }

            tools.Add(new
            {
                tool_name = m.ToolName,
                source = m.IsMcp ? "mcp" : "built-in",
                group = m.IsMcp ? null : m.Group,
                server = m.ServerSlug,
                remote_name = m.RemoteName,
                description = m.Description,
                effect = m.Effect.ToString().ToLowerInvariant(),
                parameters_schema = schemaElement,
            });
        }

        return JsonSerializer.Serialize(new
        {
            query = string.IsNullOrWhiteSpace(query) ? null : query.Trim(),
            scope = "deferred_only",
            total_available = allCandidates.Count,
            total_deferred = allCandidates.Count,
            note = "Only deferred specialty and MCP tools are searched here. Active tools already declared in your tool list (workspace, memory, skills, web, mail/calendar, and any online device_* tools) are NOT listed in tool_search — check your declared tool schemas directly.",
            groups = groups.Count > 0 ? groups : null,
            servers = servers.Count > 0 ? servers : null,
            matched_tool_names = matches.Select(m => m.ToolName).ToList(),
            tools,
        }, JsonOptions);
    }
}
