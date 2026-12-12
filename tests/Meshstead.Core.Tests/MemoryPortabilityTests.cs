using System.Text.Json;
using Meshstead.Memories;

namespace Meshstead.Core.Tests;

public class MemoryPortabilityTests
{
    [Fact]
    public void memory_store_limits_match_portability_contract()
    {
        MemoryStore.MaxPerScope.ShouldBe(1000);
        MemoryStore.MaxInPrompt.ShouldBe(30);
        MemoryStore.MaxPromptChars.ShouldBe(4000);
    }

    [Fact]
    public void parser_reads_meshstead_json_string_arrays_object_arrays_and_hindsight_dumps()
    {
        var meshsteadJson = """
            {
              "version": 1,
              "memories": [
                { "text": "Jeff drives a blue Tacoma", "agent": "scout", "allAgents": false },
                { "text": "Prefers   concise\nanswers", "allAgents": true }
              ]
            }
            """;
        var meshstead = MemoryImportParser.Parse(meshsteadJson, "auto");
        meshstead.Count.ShouldBe(2);
        meshstead[0].Text.ShouldBe("Jeff drives a blue Tacoma");
        meshstead[0].Agent.ShouldBe("scout");
        meshstead[0].AllAgents.ShouldBe(false);
        meshstead[1].Text.ShouldBe("Prefers concise answers");
        meshstead[1].AllAgents.ShouldBe(true);

        var stringArray = MemoryImportParser.Parse("""["Likes espresso", "  ", "Uses Podman"]""", "json");
        stringArray.Select(c => c.Text).ShouldBe(["Likes espresso", "Uses Podman"]);

        var objectArray = MemoryImportParser.Parse("""
            [
              { "text": "Fact one" },
              { "content": "Fact two" },
              { "fact": "Fact three", "agent": "helper" }
            ]
            """, "auto");
        objectArray.Select(c => c.Text).ShouldBe(["Fact one", "Fact two", "Fact three"]);
        objectArray[2].Agent.ShouldBe("helper");

        var hindsightItems = MemoryImportParser.Parse("""{ "items": [ { "content": "Hindsight item 1" }, "Hindsight item 2" ] }""", "json");
        hindsightItems.Select(c => c.Text).ShouldBe(["Hindsight item 1", "Hindsight item 2"]);
    }

    [Fact]
    public void parser_strips_markdown_bullets_checkboxes_headings_fences_and_rules()
    {
        var md = """
            # Personal Memories

            ---
            - Prefers dark mode
            * Drinks black coffee
            • Lives in Portland
            1. Works on Meshstead
            - [ ] Try new espresso beans
            - [x] Renewed passport
            ```markdown
            - Ignore fenced bullet
            ```
            ~~~
            - Ignore tilde fenced bullet
            ~~~
            Plain   line   with   spaces
            """;

        var parsed = MemoryImportParser.Parse(md, "auto");
        parsed.Select(c => c.Text).ShouldBe([
            "Prefers dark mode",
            "Drinks black coffee",
            "Lives in Portland",
            "Works on Meshstead",
            "Try new espresso beans",
            "Renewed passport",
            "Plain line with spaces",
        ]);
    }

    [Fact]
    public void parser_rejects_invalid_explicit_json_and_unknown_formats()
    {
        Should.Throw<JsonException>(() => MemoryImportParser.Parse("{not json", "json"));
        Should.Throw<FormatException>(() => MemoryImportParser.Parse("hello", "yaml"));
    }

    [Fact]
    public void planner_classifies_add_duplicate_too_long_and_over_limit()
    {
        var existing = new List<Memory>
        {
            new() { Id = Guid.NewGuid(), Text = "Already known" },
        };
        var tooLong = new string('x', MemoryStore.MaxChars + 1);
        var candidates = new List<MemoryImportCandidate>
        {
            new("already known"),
            new("New fact one"),
            new("New Fact One"), // intra-batch duplicate
            new(tooLong),
            new("New fact two"),
            new("Over capacity fact"),
        };

        var plan = MemoryImportPlanner.Plan(candidates, existing, allAgents: false, agentId: "scout", maxPerScope: 3);

        plan.TotalCount.ShouldBe(6);
        plan.AddCount.ShouldBe(2);
        plan.DuplicateCount.ShouldBe(2);
        plan.TooLongCount.ShouldBe(1);
        plan.OverLimitCount.ShouldBe(1);
        plan.RemainingCapacity.ShouldBe(2);
        plan.ToAdd.Select(i => i.Text).ShouldBe(["New fact one", "New fact two"]);
        plan.ToAdd.ShouldAllBe(i => !i.AllAgents && i.Agent == "scout");
        plan.Items.Select(i => i.Status).ShouldBe([
            MemoryImportStatus.Duplicate,
            MemoryImportStatus.Add,
            MemoryImportStatus.Duplicate,
            MemoryImportStatus.TooLong,
            MemoryImportStatus.Add,
            MemoryImportStatus.OverLimit,
        ]);
    }

    [Fact]
    public void exporter_formats_json_and_grouped_markdown_that_round_trips()
    {
        var at = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var memories = new List<Memory>
        {
            new() { Id = Guid.NewGuid(), Text = "Shared fact", Agent = "scout", AllAgents = true, At = at },
            new() { Id = Guid.NewGuid(), Text = "Scout-only fact", Agent = "scout", AllAgents = false, At = at },
        };
        var learned = new List<LearnedMemory>
        {
            new() { Id = Guid.NewGuid(), Text = "Learned fact", Agent = "scout", At = at, Home = "person:1", ThreadId = Guid.NewGuid() },
        };

        var json = MemoryExporter.ToJson(memories, at, learned);
        using (var doc = JsonDocument.Parse(json))
        {
            doc.RootElement.GetProperty("version").GetInt32().ShouldBe(1);
            doc.RootElement.GetProperty("memories").GetArrayLength().ShouldBe(2);
            doc.RootElement.GetProperty("learnedMemories").GetArrayLength().ShouldBe(1);
        }
        MemoryImportParser.Parse(json, "json").Select(c => c.Text).ShouldBe(["Shared fact", "Scout-only fact", "Learned fact"]);
        MemoryImportParser.Parse(json, "json", includeLearned: false).Select(c => c.Text).ShouldBe(["Shared fact", "Scout-only fact"]);

        var md = MemoryExporter.ToMarkdown(memories, at, learned, new Dictionary<string, string> { ["scout"] = "Scout" });
        md.ShouldContain("## All Agents");
        md.ShouldContain("## Scout");
        md.ShouldContain("## Learned Memories");
        MemoryImportParser.Parse(md, "markdown").Select(c => c.Text).ShouldBe(["Shared fact", "Scout-only fact", "Learned fact"]);
    }
}
