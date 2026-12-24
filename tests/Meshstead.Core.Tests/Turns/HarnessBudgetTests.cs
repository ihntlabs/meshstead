using System.Text;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Mcp;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Turns;
using Meshstead.UiCards;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests.Turns;

public sealed class HarnessBudgetTests
{
    private static readonly string[] PlatformPromptToolSet =
    [
        "terminal", "execute_code", "read_file", "write_file", "edit_file", "list_files", "search_files",
        "share_file", "browser", SkillTools.View, SkillTools.Manage, SkillTools.RunScript,
    ];

    private static List<ToolDefinition> StarterEagerTools()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Meshstead:Sandbox:Url"] = "http://localhost:8080" })
            .Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .AddMeshsteadTools(config);
        // Strip host-backed IKnownSecrets (require IDocumentStore) and register a stub ISecretProtector so IToolCatalog builds DB-free.
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(Meshstead.Secrets.IKnownSecrets))
                services.RemoveAt(i);
        }
        services.AddSingleton<Meshstead.Secrets.ISecretProtector, UnusedProtector>();
        var sp = services.BuildServiceProvider();
        var catalog = sp.GetRequiredService<IToolCatalog>();

        string[] names =
        [
            "current_time", RenderCardTool.Name, "web_search", "web_fetch",
            "memory_save", "memory_search", "memory_forget",
            SkillTools.View, SkillTools.Manage, SkillTools.RunScript,
            "session_search", "read_file", "write_file", "edit_file", "list_files", "search_files",
            "terminal", "execute_code", "share_file", "browser", "scratchpad", "generate_image",
            "artifact_read", McpToolSearch.ToolName,
            McpSearchRegistryTool.Name, McpRegisterServerTool.Name, McpEnableToolsTool.Name,
        ];
        return [.. catalog.For(names)];
    }

    private sealed class UnusedProtector : Meshstead.Secrets.ISecretProtector
    {
        public string Protect(string plaintext) => throw new NotSupportedException();
        public bool TryUnprotect(string protectedText, out string plaintext) => throw new NotSupportedException();
    }

    [Fact]
    public void platform_prompt_microvm_with_skills_stays_within_1500_estimated_tokens()
    {
        var blocks = PlatformPrompt.For(PlatformPromptToolSet, toolsOffered: true, microVmContainers: true)
            .Append(PlatformPrompt.Skills(PlatformPromptToolSet, [])!)
            .ToList();

        var joined = string.Join("\n\n", blocks.Select(b => b.Text));
        var tokens = HarnessBudget.EstimateTokens(joined);

        tokens.ShouldBeLessThanOrEqualTo(HarnessBudget.PlatformPromptTokenCap,
            $"PlatformPrompt (MicroVM + skills) was {joined.Length} chars (~{tokens} tokens), cap is {HarnessBudget.PlatformPromptTokenCap}.");

        // All Wall 1-3 security constants remain intact.
        var workspace = blocks.Single(b => b.Key == PlatformPrompt.WorkspaceKey).Text;
        workspace.ShouldContain(PlatformPrompt.ContainersMicroVm);
        var skills = blocks.Single(b => b.Key == PlatformPrompt.SkillsKey).Text;
        skills.ShouldContain(PlatformPrompt.SkillsAskFirst);
    }

    [Fact]
    public void starter_agent_baseline_stays_within_4500_estimated_tokens()
    {
        var blocks = PlatformPrompt.For(PlatformPromptToolSet, toolsOffered: true, microVmContainers: true)
            .Append(PlatformPrompt.Skills(PlatformPromptToolSet, [])!)
            .ToList();

        var agent = new AgentDefinition
        {
            Id = "starter",
            DisplayName = "Assistant",
            Soul = "Be helpful and concise.",
            Provider = "fake",
            Model = "m",
            Tools = [.. PlatformPromptToolSet],
        };
        var nameLine = PromptBuilder.NameLine(agent, "My Org");
        var speaker = new PersonId(Guid.NewGuid());
        var ctx = new TurnContext(
            new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()),
            speaker, new HashSet<PersonId> { speaker }, new AgentId("starter"), null,
            [Initiators.Person(speaker)], new TurnId(Guid.NewGuid()));
        var tail = PromptBuilder.Build(ctx, agent, new Dictionary<PersonId, string> { [speaker] = "Jeff" }, [], toolsOffered: true)[^1].Text;

        var eagerTools = StarterEagerTools();
        var budget = HarnessBudget.Compute(nameLine, blocks, eagerTools, foldedToolCount: 25);
        var totalWithTail = budget.TotalBaselineTokens + HarnessBudget.EstimateTokens(agent.Soul) + HarnessBudget.EstimateTokens(tail);

        budget.EagerToolCount.ShouldBe(eagerTools.Count);
        budget.FoldedToolCount.ShouldBe(25);
        budget.TotalBaselineTokens.ShouldBe(budget.SystemPromptTokens + budget.SkillsIndexTokens + budget.EagerToolSchemaTokens);
        budget.Blocks.Select(b => b.Key).ShouldBe(blocks.Select(b => b.Key));

        totalWithTail.ShouldBeLessThanOrEqualTo(HarnessBudget.StarterBaselineTokenCap,
            $"Starter baseline was ~{totalWithTail} tokens (sys={budget.SystemPromptTokens}, skills={budget.SkillsIndexTokens}, tools={budget.EagerToolSchemaTokens}, tail={HarnessBudget.EstimateTokens(tail)}), cap is {HarnessBudget.StarterBaselineTokenCap}.");
    }

    [Fact]
    public void specialty_builtins_fold_by_default_without_waiting_for_20_tools()
    {
        var baseTools = new List<ToolDefinition>
        {
            new TerminalTool().Definition,
            new ReadFileTool().Definition,
            new("list_read", "Read list", """{"type":"object","properties":{}}""", ToolEffect.Read, TimeSpan.FromSeconds(5), Group: ToolGroups.Lists),
            new("admin_inspect_harness", "Inspect", """{"type":"object","properties":{}}""", ToolEffect.Read, TimeSpan.FromSeconds(5), Group: "Admin"),
        };

        var fold = UnifiedToolFolding.Fold(
            baseTools, [], [], [], windowTokens: 128_000, new CompactionSettings(),
            toolSearchTool: new ToolSearchTool().Definition);

        fold.Folded.ShouldBeTrue();
        fold.DeferredBuiltInCount.ShouldBe(2);
        fold.OfferedTools.Select(t => t.Name).ShouldBe(["terminal", "read_file", McpToolSearch.ToolName]);

        // Turning EnableMcpToolFolding off disables default specialty folding.
        var disabled = UnifiedToolFolding.Fold(
            baseTools, [], [], [], windowTokens: 128_000, new CompactionSettings { EnableMcpToolFolding = false },
            toolSearchTool: new ToolSearchTool().Definition);
        disabled.Folded.ShouldBeFalse();
        disabled.OfferedTools.Count.ShouldBe(baseTools.Count);
    }

    [Fact]
    public void ui_card_key_is_validated_sanitized_serialized_and_scrubbed()
    {
        UiCardPartData.MaxCardKeyChars.ShouldBe(64);

        // Valid cardKey is trimmed, sanitized of invisible Unicode, and serialized as camelCase "cardKey".
        var json = """{"cardKey":"  deploy\u200B-status-1  ","title":"Deploy","blocks":[{"type":"callout","text":"ok"}]}""";
        UiCardPartData.TryParse(json, out var card, out var error).ShouldBeTrue(error);
        card!.CardKey.ShouldBe("deploy-status-1");
        card.ToJson().ShouldContain("\"cardKey\":\"deploy-status-1\"");

        // Blank/whitespace cardKey normalizes to null and is omitted from JSON.
        UiCardPartData.TryParse("""{"cardKey":"   ","title":"Deploy","blocks":[{"type":"callout","text":"ok"}]}""", out var blank, out error).ShouldBeTrue(error);
        blank!.CardKey.ShouldBeNull();
        blank.ToJson().ShouldNotContain("cardKey");

        // Overlong cardKey (> 64 chars) is rejected.
        var longKey = new string('k', UiCardPartData.MaxCardKeyChars + 1);
        UiCardPartData.TryParse($$"""{"cardKey":"{{longKey}}","title":"Deploy","blocks":[{"type":"callout","text":"ok"}]}""", out _, out var lenErr).ShouldBeFalse();
        lenErr.ShouldNotBeNull().ShouldContain("cardKey");

        // Scrubbing redacts secrets accidentally placed in cardKey.
        UiCardPartData.TryCreate("Deploy", [new UiCardCalloutBlock("ok")], out var withSecret, out error, cardKey: "tok-secret-999").ShouldBeTrue(error);
        var scrubbed = withSecret!.Scrub(s => s.Replace("tok-secret-999", "[redacted]", StringComparison.Ordinal));
        scrubbed.CardKey.ShouldBe("[redacted]");

        // RenderCardTool schema advertises cardKey and stays under 1536 bytes.
        var tool = new RenderCardTool();
        Encoding.UTF8.GetByteCount(tool.Definition.ParametersSchema).ShouldBeLessThan(1_536);
        using var schema = JsonDocument.Parse(tool.Definition.ParametersSchema);
        schema.RootElement.GetProperty("properties").TryGetProperty("cardKey", out var cardKeyProp).ShouldBeTrue();
        cardKeyProp.GetProperty("maxLength").GetInt32().ShouldBe(64);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("a", 1)]
    [InlineData("abcd", 1)]
    [InlineData("abcde", 2)]
    public void estimate_tokens_uses_ceil_quarter_formula(string? input, int expected)
    {
        HarnessBudget.EstimateTokens(input).ShouldBe(expected);
    }
}
