using System.Globalization;
using Meshstead.Jobs;
using Meshstead.Mcp;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Turns;

/// <summary>Result of unified built-in specialty + MCP tool folding behind <c>tool_search</c>.</summary>
public sealed record UnifiedFoldResult(
    bool Folded,
    IReadOnlyList<ToolDefinition> OfferedTools,
    int DeferredBuiltInCount,
    int DeferredMcpCount,
    string? TailNote)
{
    public int TotalDeferredCount => DeferredBuiltInCount + DeferredMcpCount;
}

/// <summary>
/// Unified tool folding for both specialty built-in tool groups and MCP tool catalogs.
/// When total offered tools exceed threshold (or MCP folding triggers), specialty built-in groups
/// (<c>Admin</c>, <c>Boards</c>, <c>Lists</c>, <c>Vault</c>, <c>Jobs</c>, <c>Home Assistant</c>, and <c>Knowledge</c>
/// unless pinned for the turn) and MCP tools fold behind <see cref="McpToolSearch.ToolName"/> (<c>tool_search</c>),
/// while core chat/workspace/memory/skills/web/device tools remain eagerly offered in cache-stable order.
/// Discovered or previously called tools unfold in first-discovery order.
/// </summary>
public static class UnifiedToolFolding
{
    /// <summary>Built-in tool groups eligible to defer behind <c>tool_search</c> when total offered tools exceed threshold.</summary>
    public static readonly IReadOnlySet<string> SpecialtyBuiltInGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Admin",
        ToolGroups.Boards,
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
        if (string.Equals(tool.Name, McpToolSearch.ToolName, StringComparison.Ordinal))
            return false;
        if (pinBoards && string.Equals(tool.Group, ToolGroups.Boards, StringComparison.OrdinalIgnoreCase))
            return false;
        if (pinKnowledge && string.Equals(tool.Group, ToolGroups.Knowledge, StringComparison.OrdinalIgnoreCase))
            return false;
        if (pinJobCheck && string.Equals(tool.Name, JobTools.Check, StringComparison.Ordinal))
            return false;
        return SpecialtyBuiltInGroups.Contains(tool.Group);
    }

    public static bool ShouldFold(
        IReadOnlyList<ToolDefinition> baseTools,
        IReadOnlyList<ToolDefinition> mcpTicked,
        IReadOnlyList<ToolDefinition> foldableBuiltIn,
        int windowTokens,
        CompactionSettings settings)
    {
        if (!settings.EnableMcpToolFolding)
            return false;
        if (foldableBuiltIn.Count == 0 && mcpTicked.Count == 0)
            return false;

        if (McpToolFolding.ShouldFold(mcpTicked, windowTokens, settings))
            return true;

        var totalOffered = baseTools.Count + mcpTicked.Count;
        if (settings.UnifiedFoldMinTools > 0 && totalOffered >= settings.UnifiedFoldMinTools)
            return true;

        if (settings.McpFoldContextShare > 0 && windowTokens > 0)
        {
            var foldableChars = McpToolFolding.EstimateListingChars(foldableBuiltIn.Concat(mcpTicked));
            var thresholdChars = windowTokens * 4.0 * settings.McpFoldContextShare;
            if (foldableChars >= thresholdChars)
                return true;
        }

        return false;
    }

    public static UnifiedFoldResult Fold(
        IReadOnlyList<ToolDefinition> baseTools,
        IReadOnlyList<McpServer> mcpServers,
        IReadOnlyList<ToolDefinition> mcpTicked,
        IReadOnlyList<TurnStepRecord> steps,
        int windowTokens,
        CompactionSettings settings,
        ToolDefinition? toolSearchTool = null,
        bool pinBoards = false,
        bool pinKnowledge = false,
        bool pinJobCheck = false)
    {
        var eagerBuiltIn = new List<ToolDefinition>(baseTools.Count);
        var foldableBuiltIn = new List<ToolDefinition>();

        foreach (var tool in baseTools)
        {
            if (IsFoldableBuiltIn(tool, pinBoards, pinKnowledge, pinJobCheck))
                foldableBuiltIn.Add(tool);
            else
                eagerBuiltIn.Add(tool);
        }

        if (!ShouldFold(baseTools, mcpTicked, foldableBuiltIn, windowTokens, settings))
        {
            var all = new List<ToolDefinition>(baseTools.Count + mcpTicked.Count);
            all.AddRange(baseTools);
            all.AddRange(mcpTicked);
            return new UnifiedFoldResult(false, all, 0, 0, null);
        }

        // Delegate to McpToolFolding when only MCP tools are foldable so MCP-only behavior stays identical.
        if (foldableBuiltIn.Count == 0)
        {
            var mcpFold = McpToolFolding.Fold(mcpServers, mcpTicked, steps, windowTokens, settings);
            if (!mcpFold.Folded)
                return new UnifiedFoldResult(false, [.. baseTools, .. mcpTicked], 0, 0, null);

            var mcpOffered = new List<ToolDefinition>(eagerBuiltIn);
            if (toolSearchTool is not null && !mcpOffered.Any(t => string.Equals(t.Name, McpToolSearch.ToolName, StringComparison.Ordinal)))
                mcpOffered.Add(toolSearchTool);
            mcpOffered.AddRange(mcpFold.OfferedMcpTools);
            return new UnifiedFoldResult(true, mcpOffered, 0, mcpFold.DeferredCount, mcpFold.TailNote);
        }

        var foldableByName = new Dictionary<string, (ToolDefinition Def, bool IsMcp)>(StringComparer.Ordinal);
        foreach (var tool in foldableBuiltIn)
            foldableByName.TryAdd(tool.Name, (tool, false));
        foreach (var tool in mcpTicked)
            foldableByName.TryAdd(tool.Name, (tool, true));

        var discoveredNames = McpToolSearch.ExtractDiscoveredToolNames(steps);
        var unfolded = new List<ToolDefinition>();
        var unfoldedSet = new HashSet<string>(StringComparer.Ordinal);
        var unfoldedBuiltInCount = 0;
        var unfoldedMcpCount = 0;

        foreach (var name in discoveredNames)
        {
            if (foldableByName.TryGetValue(name, out var entry) && unfoldedSet.Add(name))
            {
                unfolded.Add(entry.Def);
                if (entry.IsMcp) unfoldedMcpCount++;
                else unfoldedBuiltInCount++;
            }
        }

        var offered = new List<ToolDefinition>(eagerBuiltIn.Count + 1 + unfolded.Count);
        offered.AddRange(eagerBuiltIn);
        if (toolSearchTool is not null && !offered.Any(t => string.Equals(t.Name, McpToolSearch.ToolName, StringComparison.Ordinal)))
            offered.Add(toolSearchTool);
        offered.AddRange(unfolded);

        var deferredBuiltInCount = foldableBuiltIn.Count - unfoldedBuiltInCount;
        var deferredMcpCount = mcpTicked.Count - unfoldedMcpCount;
        var totalDeferred = deferredBuiltInCount + deferredMcpCount;

        string? tailNote = null;
        if (totalDeferred > 0)
        {
            var sections = new List<string>(2);
            if (deferredBuiltInCount > 0)
            {
                var groupSummaries = foldableBuiltIn
                    .Where(t => !unfoldedSet.Contains(t.Name))
                    .GroupBy(t => t.Group, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new ToolGroupSummary(g.First().Group, g.Count()))
                    .ToList();
                sections.Add($"built-in groups: {McpToolSearch.FormatGroupCounts(groupSummaries)}");
            }
            if (deferredMcpCount > 0)
            {
                var mcpByName = mcpTicked.ToDictionary(t => t.Name, StringComparer.Ordinal);
                var serverSummaries = mcpServers
                    .Where(s => s.Enabled)
                    .Select(s => new McpServerSummary(
                        s.Slug,
                        s.Name,
                        (s.Tools ?? []).Count(spec => mcpByName.ContainsKey(spec.ToolName) && !unfoldedSet.Contains(spec.ToolName))))
                    .Where(s => s.ToolCount > 0)
                    .OrderBy(s => s.Slug, StringComparer.Ordinal)
                    .ToList();
                if (serverSummaries.Count > 0)
                    sections.Add($"MCP servers: {McpToolSearch.FormatServerCounts(serverSummaries)}");
            }

            var detail = sections.Count > 0 ? $" ({string.Join("; ", sections)})" : "";
            tailNote = string.Create(CultureInfo.InvariantCulture,
                $"## Deferred tools\n{totalDeferred} tool schema(s) are deferred to keep context lean{detail}. " +
                $"Call `{McpToolSearch.ToolName}` with keywords, a group name, or a server name to inspect and unlock their schemas.");
        }

        return new UnifiedFoldResult(true, offered, deferredBuiltInCount, deferredMcpCount, tailNote);
    }
}
