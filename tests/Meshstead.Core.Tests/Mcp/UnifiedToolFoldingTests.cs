using System.Text.Json;
using Meshstead.Jobs;
using Meshstead.Mcp;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Mcp;

public class UnifiedToolFoldingTests
{
    private const string EmptySchema = """{"type":"object","properties":{}}""";

    private static ToolDefinition Tool(string name, string group, string desc = "Do work") =>
        new(name, desc, EmptySchema, ToolEffect.Read, TimeSpan.FromSeconds(10), Group: group);

    private static McpServer ServerWith(string slug, string name, params (string Remote, string Desc)[] tools) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = Guid.NewGuid(),
        Slug = slug,
        Name = name,
        Enabled = true,
        Tools =
        [
            .. tools.Select(t => new McpToolSpec(
                t.Remote,
                $"mcp_{slug}_{t.Remote}",
                t.Desc,
                """{"type":"object","properties":{"id":{"type":"string"}}}""",
                ToolEffect.Read,
                ReadOnlyHint: true,
                DestructiveHint: false)),
        ],
    };

    private static List<ToolDefinition> CoreTools() =>
    [
        Tool("artifact_read", ToolGroups.Basics),
        Tool("current_time", ToolGroups.Basics),
        Tool("scratchpad", ToolGroups.Basics),
        Tool("terminal", ToolGroups.Workspace),
        Tool("read_file", ToolGroups.Workspace),
        Tool("write_file", ToolGroups.Workspace),
        Tool("edit_file", ToolGroups.Workspace),
        Tool("memory_search", ToolGroups.Memory),
        Tool("skill_view", ToolGroups.Skills),
        Tool("web_search", ToolGroups.Web),
        Tool("device_status", ToolGroups.Device),
    ];

    private static List<ToolDefinition> SpecialtyTools() =>
    [
        Tool("admin_inspect_harness", "Admin", "Inspect org configuration"),
        Tool("admin_manage_room", "Admin", "Manage rooms"),
        Tool("board_list", ToolGroups.Boards, "List Kanban boards"),
        Tool("card_create", ToolGroups.Boards, "Create Kanban card"),
        Tool("list_read", ToolGroups.Lists, "Read a list"),
        Tool("list_add", ToolGroups.Lists, "Add item to a list"),
        Tool("vault_fill", ToolGroups.Vault, "Fill vault credential"),
        Tool("job_manage", ToolGroups.Jobs, "Manage scheduled jobs"),
        Tool(JobTools.Check, ToolGroups.Jobs, "Run gated job check"),
        Tool("ha_list_entities", "Home Assistant", "List Home Assistant entities"),
        Tool("knowledge_search", ToolGroups.Knowledge, "Search knowledge collections"),
    ];

    [Fact]
    public void small_catalog_below_threshold_is_not_folded()
    {
        var baseTools = CoreTools().Take(4).Concat(SpecialtyTools().Take(3)).ToList();
        var toolSearch = new ToolSearchTool().Definition;

        var fold = UnifiedToolFolding.Fold(
            baseTools, [], [], [], windowTokens: 128_000, new CompactionSettings { UnifiedFoldMinTools = 20 },
            toolSearchTool: toolSearch);

        fold.Folded.ShouldBeFalse();
        fold.DeferredBuiltInCount.ShouldBe(0);
        fold.DeferredMcpCount.ShouldBe(0);
        fold.OfferedTools.Count.ShouldBe(baseTools.Count);
        fold.TailNote.ShouldBeNull();
    }

    [Fact]
    public void large_catalog_folds_specialty_builtin_and_mcp_while_keeping_core_eager_in_cache_stable_order()
    {
        var core = CoreTools();
        var specialty = SpecialtyTools();
        var baseTools = core.Concat(specialty).ToList();
        var server = ServerWith("gh", "GitHub", ("list_prs", "List pull requests"), ("create_issue", "Create GitHub issue"));
        var mcpDefs = server.Tools.Select(t => McpRules.ToToolDefinition(server, t)).ToList();
        var toolSearch = new ToolSearchTool().Definition;

        var fold = UnifiedToolFolding.Fold(
            baseTools, [server], mcpDefs, [], windowTokens: 128_000, new CompactionSettings { UnifiedFoldMinTools = 20 },
            toolSearchTool: toolSearch);

        fold.Folded.ShouldBeTrue();
        fold.DeferredBuiltInCount.ShouldBe(specialty.Count);
        fold.DeferredMcpCount.ShouldBe(2);

        // Core tools stay eagerly offered in exact original order, followed by tool_search.
        fold.OfferedTools.Select(t => t.Name).ShouldBe([.. core.Select(t => t.Name), McpToolSearch.ToolName]);
        fold.TailNote.ShouldNotBeNull();
        fold.TailNote.ShouldContain("built-in groups:");
        fold.TailNote.ShouldContain("Admin (2)");
        fold.TailNote.ShouldContain("Boards (2)");
        fold.TailNote.ShouldContain("Home Assistant (1)");
        fold.TailNote.ShouldContain("MCP servers: gh (2)");
    }

    [Fact]
    public void pinned_boards_knowledge_and_job_check_stay_eager_when_requested()
    {
        var baseTools = CoreTools().Concat(SpecialtyTools()).ToList();
        var toolSearch = new ToolSearchTool().Definition;

        var fold = UnifiedToolFolding.Fold(
            baseTools, [], [], [], windowTokens: 128_000, new CompactionSettings { UnifiedFoldMinTools = 20 },
            toolSearchTool: toolSearch,
            pinBoards: true,
            pinKnowledge: true,
            pinJobCheck: true);

        fold.Folded.ShouldBeTrue();
        var names = fold.OfferedTools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        names.ShouldContain("board_list");
        names.ShouldContain("card_create");
        names.ShouldContain("knowledge_search");
        names.ShouldContain(JobTools.Check);
        // Unpinned specialty groups still fold.
        names.ShouldNotContain("admin_inspect_harness");
        names.ShouldNotContain("list_read");
        names.ShouldNotContain("ha_list_entities");
        names.ShouldNotContain("job_manage");
    }

    [Fact]
    public void unified_tool_search_finds_both_builtin_and_mcp_tools_and_unfolds_them_on_next_step()
    {
        var core = CoreTools();
        var specialty = SpecialtyTools();
        var baseTools = core.Concat(specialty).ToList();
        var server = ServerWith("gh", "GitHub", ("list_prs", "List GitHub pull requests"), ("create_issue", "Create GitHub issue"));
        var mcpDefs = server.Tools.Select(t => McpRules.ToToolDefinition(server, t)).ToList();
        var toolSearch = new ToolSearchTool().Definition;

        var candidates = specialty.Select(UnifiedToolSearchCandidate.FromBuiltIn)
            .Concat(server.Tools.Select(t => UnifiedToolSearchCandidate.FromMcp(server, t)))
            .ToList();

        // Search across both built-in and MCP tools.
        var matches = McpToolSearch.SearchUnified(candidates, "list");
        var matchedNames = matches.Select(m => m.ToolName).ToList();
        matchedNames.ShouldContain("list_read");
        matchedNames.ShouldContain("ha_list_entities");
        matchedNames.ShouldContain("mcp_gh_list_prs");

        // Group filter narrows cleanly to Home Assistant.
        var haOnly = McpToolSearch.SearchUnified(candidates, "*", filter: "Home Assistant");
        haOnly.Select(m => m.ToolName).ShouldBe(["ha_list_entities"]);

        // Feed tool_search result into step history and verify both built-in and MCP matches unfold cleanly.
        var searchResultJson = McpToolSearch.FormatUnifiedResult(
            candidates,
            [
                candidates.Single(c => c.ToolName == "ha_list_entities"),
                candidates.Single(c => c.ToolName == "mcp_gh_list_prs"),
            ],
            "list");

        using (var doc = JsonDocument.Parse(searchResultJson))
        {
            doc.RootElement.GetProperty("matched_tool_names").EnumerateArray().Select(e => e.GetString())
                .ShouldBe(["ha_list_entities", "mcp_gh_list_prs"]);
        }

        var steps = new List<TurnStepRecord>
        {
            new()
            {
                Id = "t:1",
                Step = 1,
                Version = 1,
                Calls =
                [
                    new StepCall
                    {
                        CallId = "c1",
                        Tool = McpToolSearch.ToolName,
                        ArgumentsJson = """{"query":"list"}""",
                        State = StepCallState.Done,
                        Outcome = ToolOutcome.Succeeded,
                        Content = searchResultJson,
                    },
                ],
            },
        };

        var afterSearch = UnifiedToolFolding.Fold(
            baseTools, [server], mcpDefs, steps, windowTokens: 128_000, new CompactionSettings { UnifiedFoldMinTools = 20 },
            toolSearchTool: toolSearch);

        afterSearch.Folded.ShouldBeTrue();
        afterSearch.DeferredBuiltInCount.ShouldBe(specialty.Count - 1);
        afterSearch.DeferredMcpCount.ShouldBe(1);
        // Core tools + tool_search stay in identical prefix order, followed by discovered tools in discovery order.
        afterSearch.OfferedTools.Select(t => t.Name)
            .ShouldBe([.. core.Select(t => t.Name), McpToolSearch.ToolName, "ha_list_entities", "mcp_gh_list_prs"]);
    }
}
