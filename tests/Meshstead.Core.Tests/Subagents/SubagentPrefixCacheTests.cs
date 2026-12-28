using Meshstead.Agents;
using Meshstead.Agent.Subagents;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Meshstead.Core.Tests.Subagents;

public class SubagentPrefixCacheTests
{
    [Fact]
    public void BuildCleanPrompt_produces_byte_identical_system_head_and_shared_context_before_task_across_siblings()
    {
        var agent = new AgentDefinition
        {
            Id = "reviewer",
            DisplayName = "Reviewer",
            Soul = "Be thorough and concise.",
        };

        var offered = new[]
        {
            new ToolDefinition("read_file", "Read a file", """{"type":"object"}""", ToolEffect.Read, TimeSpan.FromSeconds(10)),
            new ToolDefinition("search_files", "Search files", """{"type":"object"}""", ToolEffect.Read, TimeSpan.FromSeconds(10)),
        };

        var sibling0 = new SubagentRun
        {
            Id = Guid.NewGuid(),
            ParentAgentId = "lead",
            TargetAgentId = "reviewer",
            Depth = 1,
            MaxDepth = 2,
            MaxSteps = 10,
            AllowedTools = ["search_files", "read_file"],
            ContextSummary = "Shared PR #42 diff summary",
            TaskPrompt = "Review file A.cs",
            WorkspaceKeyOverride = "ws-lead",
            SiblingIndex = 0,
        };

        var sibling1 = new SubagentRun
        {
            Id = Guid.NewGuid(),
            ParentAgentId = "lead",
            TargetAgentId = "reviewer",
            Depth = 2,
            MaxDepth = 3,
            MaxSteps = 20,
            AllowedTools = ["read_file", "search_files"],
            ContextSummary = "Shared PR #42 diff summary",
            TaskPrompt = "Review file B.cs",
            WorkspaceKeyOverride = null,
            SiblingIndex = 1,
        };

        var prompt0 = RunSubagentStepHandler.BuildCleanPrompt(sibling0, [], agent, "Acme", offered, atLimit: false, microVmContainers: false);
        var prompt1 = RunSubagentStepHandler.BuildCleanPrompt(sibling1, [], agent, "Acme", offered, atLimit: false, microVmContainers: false);

        // System prompt head must be 100% byte-identical across siblings.
        prompt0[0].Role.ShouldBe(ChatRole.System);
        prompt1[0].Role.ShouldBe(ChatRole.System);
        prompt0[0].Text.ShouldBe(prompt1[0].Text);

        // Shared context must be emitted BEFORE ## Delegated task as its own TextContent with ExplicitBreakpointProperty = true.
        var user0 = prompt0[1];
        var user1 = prompt1[1];
        user0.Role.ShouldBe(ChatRole.User);
        user1.Role.ShouldBe(ChatRole.User);

        var texts0 = user0.Contents.OfType<TextContent>().ToList();
        var texts1 = user1.Contents.OfType<TextContent>().ToList();
        texts0.Count.ShouldBe(2);
        texts1.Count.ShouldBe(2);

        texts0[0].Text.ShouldBe(texts1[0].Text);
        texts0[0].Text.ShouldContain("## Provided context");
        texts0[0].Text.ShouldContain("Shared PR #42 diff summary");
        texts0[0].AdditionalProperties.ShouldNotBeNull();
        texts0[0].AdditionalProperties![PromptCacheHints.ExplicitBreakpointProperty].ShouldBe(true);
        texts1[0].AdditionalProperties![PromptCacheHints.ExplicitBreakpointProperty].ShouldBe(true);

        // Per-run dynamic fields (depth, max_steps, workspace mode, task) live in the second TextContent.
        texts0[1].Text.ShouldContain("## Delegated task");
        texts0[1].Text.ShouldContain("depth 1/2, step budget 10");
        texts0[1].Text.ShouldContain("shared task workspace");
        texts0[1].Text.ShouldContain("Review file A.cs");

        texts1[1].Text.ShouldContain("## Delegated task");
        texts1[1].Text.ShouldContain("depth 2/3, step budget 20");
        texts1[1].Text.ShouldNotContain("shared task workspace");
        texts1[1].Text.ShouldContain("Review file B.cs");
    }

    [Fact]
    public void ComputeSharedPrefixGroupId_is_deterministic_sha256_and_order_independent_for_tools()
    {
        var turnId = Guid.Parse("11111111-2222-3333-4444-555555555555");

        var g1 = SubagentDelegationPolicy.ComputeSharedPrefixGroupId(
            turnId,
            "reviewer",
            ["search_files", "read_file", "artifact_read"],
            "Shared context");

        var g2 = SubagentDelegationPolicy.ComputeSharedPrefixGroupId(
            turnId,
            "reviewer",
            ["artifact_read", "read_file", "search_files"],
            "Shared context");

        g1.Length.ShouldBe(64);
        g1.ShouldBe(g2);

        var diffContext = SubagentDelegationPolicy.ComputeSharedPrefixGroupId(
            turnId,
            "reviewer",
            ["artifact_read", "read_file", "search_files"],
            "Different context");
        diffContext.ShouldNotBe(g1);

        var diffAgent = SubagentDelegationPolicy.ComputeSharedPrefixGroupId(
            turnId,
            "coder",
            ["artifact_read", "read_file", "search_files"],
            "Shared context");
        diffAgent.ShouldNotBe(g1);

        var diffTurn = SubagentDelegationPolicy.ComputeSharedPrefixGroupId(
            Guid.NewGuid(),
            "reviewer",
            ["artifact_read", "read_file", "search_files"],
            "Shared context");
        diffTurn.ShouldNotBe(g1);

        var explicitPrimary = SubagentDelegationPolicy.ComputeSharedPrefixGroupId(
            turnId,
            "reviewer",
            ["artifact_read", "read_file", "search_files"],
            "Shared context",
            SubagentModelTier.Primary);
        explicitPrimary.ShouldBe(g1);

        var escalationTier = SubagentDelegationPolicy.ComputeSharedPrefixGroupId(
            turnId,
            "reviewer",
            ["artifact_read", "read_file", "search_files"],
            "Shared context",
            SubagentModelTier.Escalation);
        escalationTier.Length.ShouldBe(64);
        escalationTier.ShouldNotBe(g1);
    }

    [Fact]
    public void ComputeStaggerDelay_scales_with_sibling_index_and_caps_at_6_seconds()
    {
        var defaults = new SubagentSettings();
        SubagentDelegationPolicy.ComputeStaggerDelay(0, defaults).ShouldBe(TimeSpan.Zero);
        SubagentDelegationPolicy.ComputeStaggerDelay(1, defaults).ShouldBe(TimeSpan.FromMilliseconds(1500));
        SubagentDelegationPolicy.ComputeStaggerDelay(2, defaults).ShouldBe(TimeSpan.FromMilliseconds(3000));
        SubagentDelegationPolicy.ComputeStaggerDelay(3, defaults).ShouldBe(TimeSpan.FromMilliseconds(4500));
        SubagentDelegationPolicy.ComputeStaggerDelay(4, defaults).ShouldBe(TimeSpan.FromMilliseconds(6000));
        SubagentDelegationPolicy.ComputeStaggerDelay(7, defaults).ShouldBe(TimeSpan.FromMilliseconds(6000));

        var disabled = new SubagentSettings { SiblingCacheStaggerDelay = TimeSpan.Zero };
        SubagentDelegationPolicy.ComputeStaggerDelay(2, disabled).ShouldBe(TimeSpan.Zero);

        var large = new SubagentSettings { SiblingCacheStaggerDelay = TimeSpan.FromSeconds(5) };
        SubagentDelegationPolicy.ComputeStaggerDelay(2, large).ShouldBe(TimeSpan.FromSeconds(6));
    }

    [Fact]
    public void SubagentSettings_validates_negative_stagger_delay()
    {
        new SubagentSettings { SiblingCacheStaggerDelay = TimeSpan.Zero }.Problem().ShouldBeNull();
        new SubagentSettings { SiblingCacheStaggerDelay = TimeSpan.FromMilliseconds(-1) }.Problem().ShouldNotBeNull();
    }
}
