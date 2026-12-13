using JasperFx.Events;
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

    [Fact]
    public void structured_checklist_state_transitions_and_coexistence_with_notes()
    {
        var steps = new List<TurnStepRecord>
        {
            ScratchStep(1, """{"action":"set","notes":"Keep migration idempotent","tasks":[{"id":"t1","title":"Inspect schema","status":"in_progress"},{"title":"Add migration"}]}"""),
            ScratchStep(2, """{"action":"update_task","id":"t1","status":"done"}"""),
            ScratchStep(3, """{"action":"update_task","id":"2","status":"in_progress","title":"Add idempotent migration"}"""),
            ScratchStep(4, """{"action":"add_task","id":"t3","title":"Run verification"}"""),
            ScratchStep(5, """{"action":"append","notes":"Verify SignalR events"}"""),
            ScratchStep(6, """{"action":"remove_task","id":"t3"}"""),
        };

        var state = TurnScratchpad.StateFromSteps(steps);
        state.Notes.ShouldBe("Keep migration idempotent\nVerify SignalR events");
        state.Tasks.ShouldBe(
        [
            new ChecklistItem("t1", "Inspect schema", ChecklistStatus.Done),
            new ChecklistItem("2", "Add idempotent migration", ChecklistStatus.InProgress),
        ]);

        var formatted = TurnScratchpad.FormatForPrompt(state);
        formatted.ShouldNotBeNull();
        formatted.ShouldContain("Checklist (1/2 done):");
        formatted.ShouldContain("- [x] (t1) Inspect schema");
        formatted.ShouldContain("- [~] (2) Add idempotent migration");
        formatted.ShouldContain("Keep migration idempotent\nVerify SignalR events");

        // clear_tasks preserves notes while clearing checklist items.
        steps.Add(ScratchStep(7, """{"action":"clear_tasks"}"""));
        var afterClearTasks = TurnScratchpad.StateFromSteps(steps);
        afterClearTasks.Tasks.ShouldBeEmpty();
        afterClearTasks.Notes.ShouldBe("Keep migration idempotent\nVerify SignalR events");
        TurnScratchpad.FormatForPrompt(afterClearTasks).ShouldBe("Keep migration idempotent\nVerify SignalR events");
    }

    [Fact]
    public void validates_structured_checklist_inputs_and_rejects_invalid_transitions()
    {
        // Duplicate task id
        TurnScratchpad.TryParseStructuredCall(
            """{"action":"set_tasks","tasks":[{"id":"a","title":"One"},{"id":"A","title":"Two"}]}""",
            out var dupCall).ShouldBeTrue();
        TurnScratchpad.Apply(TurnScratchpadState.Empty, dupCall).Error.ShouldNotBeNull();

        // Invalid status
        TurnScratchpad.TryParseStructuredCall(
            """{"action":"add_task","title":"Bad status","status":"blocked"}""",
            out var badStatus).ShouldBeTrue();
        TurnScratchpad.Apply(TurnScratchpadState.Empty, badStatus).Error.ShouldNotBeNull();

        // Missing task on update/remove
        TurnScratchpad.TryParseStructuredCall("""{"action":"update_task","id":"missing","status":"done"}""", out var missingUpdate).ShouldBeTrue();
        TurnScratchpad.Apply(TurnScratchpadState.Empty, missingUpdate).Error.ShouldNotBeNull();
        TurnScratchpad.TryParseStructuredCall("""{"action":"remove_task","id":"missing"}""", out var missingRemove).ShouldBeTrue();
        TurnScratchpad.Apply(TurnScratchpadState.Empty, missingRemove).Error.ShouldNotBeNull();

        // Non-array tasks property fails parsing
        TurnScratchpad.TryParseStructuredCall("""{"action":"set_tasks","tasks":"not-an-array"}""", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task scratchpad_tool_handles_structured_tasks_actions()
    {
        var tool = new ScratchpadTool();
        var ctx = new TurnContext(
            new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()),
            new PersonId(Guid.NewGuid()), new HashSet<PersonId>(), new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));
        var services = new ServiceCollection().BuildServiceProvider();

        var setTasks = await tool.InvokeAsync(
            new ToolCall("c1", ScratchpadTool.Name, """{"action":"set_tasks","tasks":[{"id":"1","title":"Draft plan","status":"in_progress"},{"id":"2","title":"Ship PR"}]}"""),
            ctx, services, CancellationToken.None);
        setTasks.Outcome.ShouldBe(ToolOutcome.Succeeded);
        setTasks.Content.ShouldContain("Checklist (0/2 done):");
        setTasks.Content.ShouldContain("- [~] (1) Draft plan");
        setTasks.Content.ShouldContain("- [ ] (2) Ship PR");

        var clearTasks = await tool.InvokeAsync(
            new ToolCall("c2", ScratchpadTool.Name, """{"action":"clear_tasks"}"""),
            ctx, services, CancellationToken.None);
        clearTasks.Outcome.ShouldBe(ToolOutcome.Succeeded);
        clearTasks.Content.ShouldBe("Checklist cleared.");
    }

    [Fact]
    public void checklist_persists_across_compaction_and_clears_when_all_done_on_turn_end()
    {
        var threadId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var orgId = Guid.NewGuid();
        var speaker = Guid.NewGuid();
        var turn1 = Guid.NewGuid();
        var turn2 = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var thread = new ConversationThread { Id = threadId, RoomId = roomId, OrgId = orgId };
        thread.Apply(new TurnStarted(turn1, speaker, "jules", Guid.NewGuid(), At: now));
        var activeTasks = new List<ChecklistItem>
        {
            new("1", "Audit backend", ChecklistStatus.Done),
            new("2", "Update frontend", ChecklistStatus.InProgress),
            new("3", "Run CI", ChecklistStatus.Pending),
        };
        thread.Apply(new TurnChecklistUpdated(turn1, "jules", activeTasks, now, [speaker]));
        thread.ActiveChecklists["jules"].Tasks.ShouldBe(activeTasks);
        thread.ActiveChecklists["jules"].Audience.ShouldBe([speaker]);

        // Compaction preserves active checklist while clearing token/cache state.
        thread.LastInputTokens["jules"] = 12_000;
        var compacted = new ThreadCompacted(
            Guid.NewGuid(), threadId, roomId, orgId, turn1, "jules", [speaker], 10, "Summary text", null, now,
            ActiveChecklist: activeTasks);
        thread.Apply(compacted);
        thread.LastInputTokens.ShouldBeEmpty();
        thread.ActiveChecklists["jules"].Tasks.ShouldBe(activeTasks);
        thread.ActiveChecklists["jules"].Audience.ShouldBe([speaker]);

        // Incomplete checklist survives turn1 ending so follow-up turn2 inherits it.
        thread.Apply(new TurnCompleted(turn1));
        thread.ActiveChecklists["jules"].Tasks.ShouldBe(activeTasks);

        // Seeded StateFromSteps continues smoothly from the persisted checklist after compaction.
        var seededSteps = new List<TurnStepRecord>
        {
            ScratchStep(1, """{"action":"update_task","id":"2","status":"done"}"""),
            ScratchStep(2, """{"action":"update_task","id":"3","status":"done"}"""),
        };
        var afterTurn2 = TurnScratchpad.StateFromSteps(seededSteps, new TurnScratchpadState(null, thread.ActiveChecklists["jules"].Tasks));
        afterTurn2.Tasks.All(t => t.Status == ChecklistStatus.Done).ShouldBeTrue();

        // Completing turn2 when all checklist items are done cleans up ActiveChecklists.
        thread.Apply(new TurnStarted(turn2, speaker, "jules", Guid.NewGuid(), At: now.AddMinutes(1)));
        thread.Apply(new TurnChecklistUpdated(turn2, "jules", [.. afterTurn2.Tasks], now.AddMinutes(2), [speaker]));
        thread.Apply(new TurnCompleted(turn2));
        thread.ActiveChecklists.ContainsKey("jules").ShouldBeFalse();
    }

    [Fact]
    public void active_checklist_enforces_audience_subset_isolation_against_late_joiners()
    {
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var thread = new ConversationThread { Id = Guid.NewGuid(), RoomId = Guid.NewGuid(), OrgId = Guid.NewGuid() };
        var privateTasks = new List<ChecklistItem>
        {
            new("1", "Review Alice's private inbox", ChecklistStatus.InProgress),
        };

        // Fail-closed: an event without a pinned audience does not persist on ActiveChecklists.
        thread.Apply(new TurnChecklistUpdated(Guid.NewGuid(), "jules", privateTasks, DateTimeOffset.UtcNow, Audience: null));
        thread.ActiveChecklists.ContainsKey("jules").ShouldBeFalse();

        // Pinned to [Alice]: usable for [Alice], withheld from [Alice, Bob], [Bob], and null/empty audiences.
        thread.Apply(new TurnChecklistUpdated(Guid.NewGuid(), "jules", privateTasks, DateTimeOffset.UtcNow, Audience: [alice]));
        var stored = thread.ActiveChecklists["jules"];

        stored.UsableFor(new HashSet<PersonId> { new(alice) }).ShouldBeTrue();
        stored.UsableFor([alice]).ShouldBeTrue();

        stored.UsableFor(new HashSet<PersonId> { new(alice), new(bob) }).ShouldBeFalse();
        stored.UsableFor([alice, bob]).ShouldBeFalse();
        stored.UsableFor(new HashSet<PersonId> { new(bob) }).ShouldBeFalse();
        stored.UsableFor(new HashSet<PersonId>()).ShouldBeFalse();
        stored.UsableFor((IReadOnlyCollection<Guid>?)null).ShouldBeFalse();
        stored.UsableFor(Array.Empty<Guid>()).ShouldBeFalse();

        // Pinned to [Alice, Bob]: usable for [Alice, Bob] and subsets [Alice] or [Bob].
        thread.Apply(new TurnChecklistUpdated(Guid.NewGuid(), "jules", privateTasks, DateTimeOffset.UtcNow, Audience: [alice, bob]));
        var shared = thread.ActiveChecklists["jules"];
        shared.UsableFor(new HashSet<PersonId> { new(alice), new(bob) }).ShouldBeTrue();
        shared.UsableFor(new HashSet<PersonId> { new(alice) }).ShouldBeTrue();
        shared.UsableFor(new HashSet<PersonId> { new(bob) }).ShouldBeTrue();
    }

    [Fact]
    public void compaction_input_includes_active_checklist_block_for_summarizer()
    {
        var msg = new MessageRecord
        {
            Id = Guid.NewGuid(),
            ThreadId = Guid.NewGuid(),
            RoomId = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            AuthorKind = AuthorKind.Person,
            AuthorId = Guid.NewGuid().ToString(),
            Text = "Let's ship the checklist feature",
            Version = 1,
        };
        var checklist = new List<ChecklistItem>
        {
            new("1", "Backend API", ChecklistStatus.Done),
            new("2", "Vue component", ChecklistStatus.InProgress),
        };

        var lines = CompactionInput.Lines(
            [new PromptEntry(msg, null)],
            upTo: 1,
            previous: "Earlier notes",
            author: _ => "Jeff",
            agentName: "Jules",
            maxChars: 2_000,
            activeChecklist: checklist);

        lines.ShouldContain(SummaryPrompt.EarlierSummary + "Earlier notes");
        lines.ShouldContain(SummaryPrompt.ActiveChecklist + "Checklist (1/2 done):");
        lines.ShouldContain("- [x] (1) Backend API");
        lines.ShouldContain("- [~] (2) Vue component");
    }

    [Fact]
    public void turn_record_projection_tracks_checklist_updates_and_clear()
    {
        var turnId = Guid.NewGuid();
        var threadId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var projection = new TurnRecordProjection();

        var tasks = new List<ChecklistItem>
        {
            new("1", "Step one", ChecklistStatus.InProgress),
        };
        var started = new Event<TurnStarted>(new TurnStarted(turnId, Guid.NewGuid(), "jules", Guid.NewGuid(), At: now)) { StreamId = threadId };
        var updated = new Event<TurnChecklistUpdated>(new TurnChecklistUpdated(turnId, "jules", tasks, now.AddSeconds(5))) { StreamId = threadId };
        var cleared = new Event<TurnChecklistUpdated>(new TurnChecklistUpdated(turnId, "jules", [], now.AddSeconds(10))) { StreamId = threadId };

        var rec = projection.Evolve(null, turnId, started);
        rec.ChecklistTouched.ShouldBeFalse();
        rec.Checklist.ShouldBeEmpty();

        rec = projection.Evolve(rec, turnId, updated);
        rec.ChecklistTouched.ShouldBeTrue();
        rec.Checklist.ShouldBe(tasks);

        rec = projection.Evolve(rec, turnId, cleared);
        rec.ChecklistTouched.ShouldBeTrue();
        rec.Checklist.ShouldBeEmpty();
    }
}
