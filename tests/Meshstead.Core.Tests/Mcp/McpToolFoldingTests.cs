using System.Text.Json;
using Meshstead.Mcp;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Turns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests.Mcp;

public class McpToolFoldingTests
{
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
                """{"type":"object","properties":{"url":{"type":"string"}}}""",
                ToolEffect.Read,
                ReadOnlyHint: true,
                DestructiveHint: false)),
        ],
    };

    [Fact]
    public void small_mcp_catalog_is_not_folded()
    {
        var server = ServerWith("pw", "Playwright", ("navigate", "Navigate to URL"), ("click", "Click element"));
        var defs = server.Tools.Select(t => McpRules.ToToolDefinition(server, t)).ToList();

        var fold = McpToolFolding.Fold([server], defs, [], windowTokens: 128_000, new CompactionSettings());

        fold.Folded.ShouldBeFalse();
        fold.DeferredCount.ShouldBe(0);
        fold.OfferedMcpTools.Count.ShouldBe(2);
        fold.TailNote.ShouldBeNull();
    }

    [Fact]
    public void large_mcp_catalog_folds_until_discovered_by_tool_search_or_called()
    {
        var toolSpecs = Enumerable.Range(1, 14)
            .Select(i => ($"action_{i}", $"Perform action {i}"))
            .ToArray();
        var server = ServerWith("pw", "Playwright", toolSpecs);
        var defs = server.Tools.Select(t => McpRules.ToToolDefinition(server, t)).ToList();

        // Step 1: nothing discovered yet -> all 14 MCP tools folded behind tool_search.
        var initial = McpToolFolding.Fold([server], defs, [], windowTokens: 128_000, new CompactionSettings());
        initial.Folded.ShouldBeTrue();
        initial.DeferredCount.ShouldBe(14);
        initial.OfferedMcpTools.ShouldBeEmpty();
        initial.TailNote.ShouldNotBeNull().ShouldContain("pw (14)");
        initial.TailNote.ShouldContain("tool_search");

        // Step 2: tool_search returned two matched tools -> only those two unfold in discovery order.
        var searchJson = McpToolSearch.FormatResult(
            [.. server.Tools.Select(t => new McpToolSearchCandidate(server, t))],
            [new McpToolSearchCandidate(server, server.Tools[5]), new McpToolSearchCandidate(server, server.Tools[2])],
            "action");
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
                        ArgumentsJson = """{"query":"action"}""",
                        State = StepCallState.Done,
                        Outcome = ToolOutcome.Succeeded,
                        Content = searchJson,
                    },
                ],
            },
        };

        var afterSearch = McpToolFolding.Fold([server], defs, steps, windowTokens: 128_000, new CompactionSettings());
        afterSearch.Folded.ShouldBeTrue();
        afterSearch.DeferredCount.ShouldBe(12);
        afterSearch.OfferedMcpTools.Select(t => t.Name).ShouldBe(["mcp_pw_action_6", "mcp_pw_action_3"]);
    }

    [Fact]
    public void context_share_threshold_folds_few_tools_with_huge_schemas()
    {
        var server = ServerWith("big", "BigSchema", ("one", new string('d', 900)), ("two", new string('d', 900)));
        var defs = server.Tools.Select(t => McpRules.ToToolDefinition(server, t)).ToList();

        // Window 4,000 tokens = 16,000 chars; 5% = 800 chars -> 2 tools exceed 800 chars and fold.
        McpToolFolding.ShouldFold(defs, windowTokens: 4_000, new CompactionSettings { McpFoldMinTools = 20, McpFoldContextShare = 0.05 })
            .ShouldBeTrue();
        McpToolFolding.ShouldFold(defs, windowTokens: 4_000, new CompactionSettings { EnableMcpToolFolding = false })
            .ShouldBeFalse();
    }

    [Fact]
    public void search_ranks_name_matches_above_description_matches_and_filters_by_server()
    {
        var pw = ServerWith("playwright", "Playwright",
            ("browser_navigate", "Open a URL in the browser"),
            ("browser_click", "Click an element on the page"));
        var gh = ServerWith("github", "GitHub",
            ("create_issue", "Create an issue; mention browser URL if relevant"));

        var candidates = new[] { pw, gh }
            .SelectMany(s => s.Tools.Select(t => new McpToolSearchCandidate(s, t)))
            .ToList();

        var nav = McpToolSearch.Search(candidates, "navigate");
        nav.Select(c => c.Spec.ToolName).ShouldBe(["mcp_playwright_browser_navigate"]);

        var urlMatches = McpToolSearch.Search(candidates, "browser");
        urlMatches.Count.ShouldBe(3);
        // Tool names containing "browser" rank ahead of description-only match on github.
        urlMatches[2].Server.Slug.ShouldBe("github");

        var ghOnly = McpToolSearch.Search(candidates, "browser", serverFilter: "github");
        ghOnly.Select(c => c.Spec.ToolName).ShouldBe(["mcp_github_create_issue"]);

        var browse = McpToolSearch.Search(candidates, "*", limit: 2);
        browse.Count.ShouldBe(2);
    }

    [Fact]
    public void tool_search_tool_is_registered_in_tools_services_with_valid_schema()
    {
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(config).AddMeshsteadTools(config);
        services.Any(d => d.ServiceType == typeof(ITool) && d.ImplementationType == typeof(ToolSearchTool)).ShouldBeTrue();

        var tool = new ToolSearchTool();
        tool.Definition.Name.ShouldBe(McpToolSearch.ToolName);
        tool.Definition.Effect.ShouldBe(ToolEffect.Read);
        using var doc = JsonDocument.Parse(tool.Definition.ParametersSchema);
        doc.RootElement.GetProperty("type").GetString().ShouldBe("object");
    }
}
