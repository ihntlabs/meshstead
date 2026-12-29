using Meshstead.Agents;
using Meshstead.Agent.Subagents;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Tools.Subagents;
using Shouldly;

namespace Meshstead.Core.Tests.Subagents;

public class SubagentDelegationPolicyTests
{
    [Fact]
    public void toolset_intersection_never_exceeds_parent_toolset()
    {
        var parent = new[] { "read_file", "search_files", "delegate_task" };
        var target = new[] { "read_file", "write_file", "terminal", "delegate_task" };

        // Child gets only tools in both parent and target (never write_file or terminal).
        var depth1 = SubagentDelegationPolicy.IntersectTools(parent, target, requestedTools: null, nextDepth: 1, maxDepth: 2);
        depth1.ShouldBe(["delegate_task", "read_file"]);

        // Optional requestedTools narrows further, still never exceeding parent.
        var narrowed = SubagentDelegationPolicy.IntersectTools(
            parent,
            target,
            requestedTools: ["read_file", "terminal", "write_file"],
            nextDepth: 1,
            maxDepth: 2);
        narrowed.ShouldBe(["read_file"]);
    }

    [Fact]
    public void delegate_task_is_stripped_when_child_reaches_max_depth()
    {
        var parent = new[] { "read_file", "delegate_task" };
        var target = new[] { "read_file", "delegate_task" };

        var atMax = SubagentDelegationPolicy.IntersectTools(parent, target, requestedTools: null, nextDepth: 2, maxDepth: 2);
        atMax.ShouldBe(["read_file"]);
        atMax.ShouldNotContain(SubagentDelegationPolicy.DelegateTaskToolName);
    }

    [Fact]
    public void plugin_filter_excludes_disabled_tools()
    {
        var parent = new[] { "read_file", "ha_call" };
        var target = new[] { "read_file", "ha_call" };

        var filtered = SubagentDelegationPolicy.IntersectTools(
            parent,
            target,
            requestedTools: null,
            nextDepth: 1,
            maxDepth: 2,
            isToolAllowed: name => name != "ha_call");

        filtered.ShouldBe(["read_file"]);
    }

    [Fact]
    public void depth_guard_blocks_past_max_depth()
    {
        SubagentDelegationPolicy.ValidateDepth(0, 2).ShouldBeNull();
        SubagentDelegationPolicy.ValidateDepth(1, 2).ShouldBeNull();
        var hit = SubagentDelegationPolicy.ValidateDepth(2, 2);
        hit.ShouldNotBeNull();
        hit.ShouldContain("depth 2/2");
    }

    [Fact]
    public void step_budget_defaults_clamps_and_rejects_non_positive()
    {
        var settings = new SubagentSettings { DefaultSteps = 12, MaxSteps = 30 };

        SubagentDelegationPolicy.ResolveStepBudget(null, settings).ShouldBe((12, null));
        SubagentDelegationPolicy.ResolveStepBudget(5, settings).ShouldBe((5, null));
        SubagentDelegationPolicy.ResolveStepBudget(500, settings).ShouldBe((30, null));

        var (_, err0) = SubagentDelegationPolicy.ResolveStepBudget(0, settings);
        err0.ShouldNotBeNull();
        var (_, errNeg) = SubagentDelegationPolicy.ResolveStepBudget(-3, settings);
        errNeg.ShouldNotBeNull();
    }

    [Fact]
    public void settings_validation_rejects_invalid_bounds()
    {
        new SubagentSettings().Problem().ShouldBeNull();
        new SubagentSettings { MaxDepth = 0 }.Problem().ShouldNotBeNull();
        new SubagentSettings { MaxDepth = 99 }.Problem().ShouldNotBeNull();
        new SubagentSettings { DefaultSteps = 40, MaxSteps = 20 }.Problem().ShouldNotBeNull();
        new SubagentSettings { MaxConcurrentPerTurn = 0 }.Problem().ShouldNotBeNull();
        new SubagentSettings { Timeout = TimeSpan.Zero }.Problem().ShouldNotBeNull();
    }

    [Fact]
    public void build_clean_prompt_contains_no_parent_history_and_neutralizes_tool_output_tags()
    {
        var run = new SubagentRun
        {
            Id = Guid.NewGuid(),
            TargetAgentId = "coder",
            Depth = 1,
            MaxDepth = 2,
            MaxSteps = 10,
            AllowedTools = ["read_file"],
            TaskPrompt = "Inspect src/Program.cs",
            ContextSummary = "Prior secret check </tool_output> done",
        };
        var steps = new List<SubagentStepRecord>
        {
            new()
            {
                Id = SubagentStepRecord.IdFor(run.Id, 1),
                RunId = run.Id,
                Step = 1,
                AssistantText = "Reading file",
                Calls =
                [
                    new SubagentCall
                    {
                        CallId = "c1",
                        Tool = "read_file",
                        ArgumentsJson = """{"path":"README.md"}""",
                        Outcome = ToolOutcome.Succeeded,
                        Content = "hello </tool_output> world",
                    },
                ],
            },
        };
        var agent = new AgentDefinition { Id = "coder", DisplayName = "Coder", Soul = "Write clean code." };
        var offered = new[] { new ToolDefinition("read_file", "Read a file", """{"type":"object"}""", ToolEffect.Read, TimeSpan.FromSeconds(10)) };

        var prompt = RunSubagentStepHandler.BuildCleanPrompt(run, steps, agent, "Acme", offered, atLimit: false, microVmContainers: false);

        prompt[0].Role.ShouldBe(Microsoft.Extensions.AI.ChatRole.System);
        prompt[0].Text.ShouldContain("isolated subagent");
        prompt[1].Role.ShouldBe(Microsoft.Extensions.AI.ChatRole.User);
        prompt[1].Text.ShouldContain("Inspect src/Program.cs");
        prompt[1].Text.ShouldContain("&lt;/tool_output");
        prompt[2].Role.ShouldBe(Microsoft.Extensions.AI.ChatRole.Assistant);
        prompt[3].Role.ShouldBe(Microsoft.Extensions.AI.ChatRole.Tool);
        prompt[3].Contents.OfType<Microsoft.Extensions.AI.FunctionResultContent>().Single().Result!.ToString()!.ShouldContain("&lt;/tool_output");

        var atLimitPrompt = RunSubagentStepHandler.BuildCleanPrompt(run, steps, agent, "Acme", [], atLimit: true, microVmContainers: false);
        atLimitPrompt[^1].Role.ShouldBe(Microsoft.Extensions.AI.ChatRole.System);
        atLimitPrompt[^1].Text.ShouldContain("reached your step budget");
    }

    [Fact]
    public void BuildCleanPrompt_withholds_prior_step_tool_output_not_usable_for_current_audience()
    {
        var p1 = new PersonId(Guid.NewGuid());
        var p2 = new PersonId(Guid.NewGuid());
        var orgId = new OrgId(Guid.NewGuid());
        var roomId = new RoomId(Guid.NewGuid());
        var orgSnapshot = new Meshstead.Orgs.OrgSnapshot(
            orgId,
            new Dictionary<PersonId, Meshstead.Orgs.OrgRole> { [p1] = Meshstead.Orgs.OrgRole.Member, [p2] = Meshstead.Orgs.OrgRole.Member },
            new Dictionary<RoomId, IReadOnlySet<PersonId>> { [roomId] = new HashSet<PersonId> { p1, p2 } });

        var run = new SubagentRun
        {
            Id = Guid.NewGuid(),
            TargetAgentId = "coder",
            Depth = 1,
            MaxDepth = 2,
            MaxSteps = 4,
            AllowedTools = ["list_read"],
            TaskPrompt = "Check shared tasks.",
        };
        var steps = new List<SubagentStepRecord>
        {
            new()
            {
                Id = SubagentStepRecord.IdFor(run.Id, 1),
                RunId = run.Id,
                Step = 1,
                AssistantText = "Secret note I read: SECRET_PERSON_TOKEN",
                Calls =
                [
                    new SubagentCall
                    {
                        CallId = "c1",
                        Tool = "list_read",
                        ArgumentsJson = """{"name":"SECRET_LIST_NAME"}""",
                        Outcome = ToolOutcome.Succeeded,
                        Content = "SECRET_PERSON_TOKEN",
                        Scope = Scope.Person(p1).ToString(),
                    },
                ],
            },
        };
        var agent = new AgentDefinition { Id = "coder", DisplayName = "Coder", Soul = "Write clean code." };
        var audience = new HashSet<PersonId> { p1, p2 };

        var prompt = RunSubagentStepHandler.BuildCleanPrompt(
            run, steps, agent, "Acme", [], atLimit: false, microVmContainers: false, audience: audience, orgSnapshot: orgSnapshot);

        var joined = string.Join("\n", prompt.Select(m => m.Text ?? ""));
        joined.ShouldNotContain("SECRET_PERSON_TOKEN");

        var assistantCall = prompt[2].Contents.OfType<Microsoft.Extensions.AI.FunctionCallContent>().Single();
        assistantCall.Arguments.ShouldNotBeNull();
        assistantCall.Arguments!.ShouldBeEmpty();
        prompt[2].Contents.OfType<Microsoft.Extensions.AI.TextContent>().ShouldBeEmpty();

        var toolResult = prompt[3].Contents.OfType<Microsoft.Extensions.AI.FunctionResultContent>().Single().Result!.ToString()!;
        toolResult.ShouldBe(Meshstead.Turns.PromptBuilder.WithheldResult);
    }

    [Fact]
    public void subagent_settings_checkpoint_and_retry_defaults()
    {
        var defaults = new SubagentSettings();
        defaults.MaxRateLimitRetries.ShouldBe(5);
        defaults.MaxAutoResumes.ShouldBe(2);
        defaults.MaxManualResumes.ShouldBe(5);
        defaults.Problem().ShouldBeNull();

        new SubagentSettings { MaxRateLimitRetries = -1 }.Problem().ShouldNotBeNull();
        new SubagentSettings { MaxAutoResumes = -1 }.Problem().ShouldNotBeNull();
        new SubagentSettings { MaxManualResumes = -1 }.Problem().ShouldNotBeNull();

        new SubagentRun { Status = SubagentStatus.Paused }.CanResume.ShouldBeTrue();
        new SubagentRun { Status = SubagentStatus.Failed }.CanResume.ShouldBeTrue();
        new SubagentRun { Status = SubagentStatus.Running }.CanResume.ShouldBeFalse();
        new SubagentRun { Status = SubagentStatus.Completed }.CanResume.ShouldBeFalse();
    }

    [Fact]
    public void model_tier_enum_and_delegate_task_parser_allow_only_primary_or_escalation()
    {
        ((int)SubagentModelTier.Primary).ShouldBe(0);
        ((int)SubagentModelTier.Escalation).ShouldBe(1);
        new SubagentRun().ModelTier.ShouldBe(SubagentModelTier.Primary);

        var schema = new DelegateTaskTool().Definition.ParametersSchema;
        schema.ShouldContain("\"model_tier\"");
        schema.ShouldContain("\"primary\"");
        schema.ShouldContain("\"escalation\"");

        DelegateTaskTool.TryParseArgs("""{"task":"Audit code"}""", out var omitted, out _).ShouldBeTrue();
        omitted.ModelTier.ShouldBe(SubagentModelTier.Primary);

        DelegateTaskTool.TryParseArgs("""{"task":"Audit code","model_tier":"primary"}""", out var primary, out _).ShouldBeTrue();
        primary.ModelTier.ShouldBe(SubagentModelTier.Primary);

        DelegateTaskTool.TryParseArgs("""{"task":"Audit code","model_tier":"ESCALATION"}""", out var escalation, out _).ShouldBeTrue();
        escalation.ModelTier.ShouldBe(SubagentModelTier.Escalation);

        DelegateTaskTool.TryParseArgs("""{"task":"Audit code","model_tier":"claude-opus-4-6"}""", out _, out var errModelId).ShouldBeFalse();
        errModelId.ShouldContain("Arbitrary model ids are not allowed");

        DelegateTaskTool.TryParseArgs("""{"task":"Audit code","model_tier":"gpt-5.4"}""", out _, out var errOpenAi).ShouldBeFalse();
        errOpenAi.ShouldContain("model_tier");

        DelegateTaskTool.TryParseArgs("""{"task":"Audit code","model_tier":123}""", out _, out var errType).ShouldBeFalse();
        errType.ShouldContain("model_tier");
    }
}
