using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests.Turns;

public class TurnScratchpadTests
{
    private static TurnStepRecord ScratchStep(int step, string argsJson, ToolOutcome outcome = ToolOutcome.Succeeded, bool withheld = false) => new()
    {
        Id = $"t:{step}",
        TurnId = Guid.NewGuid(),
        Step = step,
        Agent = "jules",
        Calls =
        [
            new StepCall
            {
                CallId = $"c{step}",
                Tool = TurnScratchpad.ToolName,
                ArgumentsJson = argsJson,
                State = StepCallState.Done,
                Outcome = outcome,
                Withheld = withheld,
                Content = "ok",
            },
        ],
    };

    [Fact]
    public void reconstructs_set_append_and_clear_across_steps()
    {
        var steps = new List<TurnStepRecord>
        {
            ScratchStep(1, """{"action":"set","notes":"1. Check files"}"""),
            ScratchStep(2, """{"action":"append","notes":"2. Run tests"}"""),
            ScratchStep(3, """{"action":"set","notes":"failed"}""", outcome: ToolOutcome.Failed),
            ScratchStep(4, """{"action":"set","notes":"secret"}""", withheld: true),
        };

        TurnScratchpad.FromSteps(steps).ShouldBe("1. Check files\n2. Run tests");

        steps.Add(ScratchStep(5, """{"action":"clear"}"""));
        TurnScratchpad.FromSteps(steps).ShouldBeNull();
    }

    [Fact]
    public void enforces_max_length_and_validates_actions()
    {
        var tooLong = new string('a', TurnScratchpad.MaxChars + 1);
        TurnScratchpad.Apply(null, "set", tooLong).Error.ShouldNotBeNull();
        TurnScratchpad.Apply(null, "set", "   ").Error.ShouldNotBeNull();
        TurnScratchpad.Apply(null, "bogus", "hi").Error.ShouldNotBeNull();
    }

    [Fact]
    public async Task scratchpad_tool_executes_set_clear_and_read()
    {
        var tool = new ScratchpadTool();
        var ctx = new TurnContext(
            new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()),
            new PersonId(Guid.NewGuid()), new HashSet<PersonId>(), new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));
        var services = new ServiceCollection().BuildServiceProvider();

        (await tool.ApprovalNeededAsync(new ToolCall("c1", ScratchpadTool.Name, "{}"), ctx, services, CancellationToken.None)).ShouldBeNull();

        var setRes = await tool.InvokeAsync(new ToolCall("c1", ScratchpadTool.Name, """{"notes":"step 1"}"""), ctx, services, CancellationToken.None);
        setRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        setRes.Content.ShouldContain("step 1");

        var clearRes = await tool.InvokeAsync(new ToolCall("c2", ScratchpadTool.Name, """{"action":"clear"}"""), ctx, services, CancellationToken.None);
        clearRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        clearRes.Content.ShouldBe("Scratchpad cleared.");

        var config = new ConfigurationBuilder().Build();
        var di = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(config).AddMeshsteadTools(config);
        di.Any(d => d.ServiceType == typeof(ITool) && d.ImplementationType == typeof(ScratchpadTool)).ShouldBeTrue();
    }

    [Fact]
    public void prompt_builder_puts_scratchpad_deferred_mcp_and_doom_notes_in_tail_only()
    {
        var speaker = new PersonId(Guid.NewGuid());
        var room = new RoomId(Guid.NewGuid());
        var ctx = new TurnContext(new OrgId(Guid.NewGuid()), room, new ThreadId(Guid.NewGuid()), speaker, new HashSet<PersonId> { speaker }, new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));
        var agent = new AgentDefinition { Id = "jules", DisplayName = "Jules", Provider = "fake", Model = "m" };
        var names = new Dictionary<PersonId, string> { [speaker] = "Jeff" };

        var plain = PromptBuilder.Build(ctx, agent, names, []);
        var enriched = PromptBuilder.Build(ctx, agent, names, [],
            scratchpadNotes: "- item A",
            deferredMcpNote: "## Deferred MCP tools\n12 MCP tool schema(s) are deferred.",
            doomLoopNote: "## Notice: Repeated tool calls detected");

        enriched[0].Text.ShouldBe(plain[0].Text);
        enriched[^1].Text.ShouldContain("## Working notes (scratchpad)\n- item A");
        enriched[^1].Text.ShouldContain("## Deferred MCP tools");
        enriched[^1].Text.ShouldContain("## Notice: Repeated tool calls detected");
    }
}
