using System.Globalization;
using Meshstead.Mcp;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Turns;

/// <summary>Result of deciding whether to fold large MCP tool catalogs behind <c>tool_search</c>.</summary>
public sealed record McpFoldResult(
    bool Folded,
    IReadOnlyList<ToolDefinition> OfferedMcpTools,
    int DeferredCount,
    string? TailNote);

/// <summary>
/// Folds large MCP tool catalogs behind <see cref="McpToolSearch.ToolName"/> (<c>tool_search</c>) so dozens of unused
/// MCP JSON schemas do not bloat the prompt context. Tools discovered via <c>tool_search</c> or already called in the
/// conversation are unfolded cleanly in discovery order.
/// </summary>
public static class McpToolFolding
{
    public static bool ShouldFold(
        IReadOnlyList<ToolDefinition> mcpTicked,
        int windowTokens,
        CompactionSettings settings)
    {
        if (!settings.EnableMcpToolFolding || mcpTicked.Count == 0)
            return false;

        if (settings.McpFoldMinTools > 0 && mcpTicked.Count >= settings.McpFoldMinTools)
            return true;

        if (settings.McpFoldContextShare > 0 && windowTokens > 0)
        {
            var schemaChars = EstimateListingChars(mcpTicked);
            var thresholdChars = windowTokens * 4.0 * settings.McpFoldContextShare;
            if (schemaChars >= thresholdChars)
                return true;
        }

        return false;
    }

    public static long EstimateListingChars(IEnumerable<ToolDefinition> tools) =>
        tools.Sum(t => (long)t.Name.Length + t.Description.Length + t.ParametersSchema.Length + 32);

    public static McpFoldResult Fold(
        IReadOnlyList<McpServer> mcpServers,
        IReadOnlyList<ToolDefinition> mcpTicked,
        IReadOnlyList<TurnStepRecord> steps,
        int windowTokens,
        CompactionSettings settings,
        IReadOnlyList<McpServerSummary>? extraMcpServerSummaries = null)
    {
        if (!ShouldFold(mcpTicked, windowTokens, settings))
            return new McpFoldResult(false, mcpTicked, 0, null);

        var byName = mcpTicked.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var discoveredNames = McpToolSearch.ExtractDiscoveredToolNames(steps);
        var unfolded = new List<ToolDefinition>();
        var unfoldedSet = new HashSet<string>(StringComparer.Ordinal);

        foreach (var name in discoveredNames)
        {
            if (byName.TryGetValue(name, out var def) && unfoldedSet.Add(name))
                unfolded.Add(def);
        }

        var deferredCount = mcpTicked.Count - unfolded.Count;
        string? tailNote = null;
        if (deferredCount > 0)
        {
            var serverSummaries = mcpServers
                .Where(s => s.Enabled)
                .Select(s => new McpServerSummary(
                    s.Slug,
                    s.Name,
                    (s.Tools ?? []).Count(spec => byName.ContainsKey(spec.ToolName) && !unfoldedSet.Contains(spec.ToolName))))
                .Concat(extraMcpServerSummaries ?? [])
                .Where(s => s.ToolCount > 0)
                .OrderBy(s => s.Slug, StringComparer.Ordinal)
                .ToList();

            var serverList = serverSummaries.Count > 0
                ? $" across: {McpToolSearch.FormatServerCounts(serverSummaries)}"
                : "";
            tailNote = string.Create(CultureInfo.InvariantCulture,
                $"## Deferred MCP tools\n{deferredCount} MCP tool schema(s) are deferred to keep context lean{serverList}. " +
                $"Call `{McpToolSearch.ToolName}` with keywords or a server name to inspect and unlock their schemas.");
        }

        return new McpFoldResult(true, unfolded, deferredCount, tailNote);
    }
}
