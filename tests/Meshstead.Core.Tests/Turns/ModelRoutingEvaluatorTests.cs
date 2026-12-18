using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Turns;

public class ModelRoutingEvaluatorTests
{
    private const string EmptySchema = """{"type":"object","properties":{}}""";

    private static ToolDefinition Tool(string name) =>
        new(name, "desc", EmptySchema, ToolEffect.Write, TimeSpan.FromSeconds(10), Group: ToolGroups.Workspace);

    private static AgentDefinition MakeAgent(ModelRoutingPolicy? routing = null, params (string Provider, string Model)[] fallbacks) => new()
    {
        Id = "jules",
        DisplayName = "Jules",
        Soul = "Help.",
        Provider = "ollama",
        Model = "qwen3-coder",
        Fallbacks = [.. fallbacks.Select(f => new ProviderChoice(f.Provider, f.Model))],
        ModelRouting = routing,
    };

    private static TurnStepRecord Step(int step, params StepCall[] calls) => new()
    {
        Id = $"t:{step}",
        TurnId = Guid.NewGuid(),
        Step = step,
        Version = step,
        Agent = "jules",
        Calls = [.. calls],
    };

    private static StepCall DoneCall(string tool, string argValue, ToolOutcome outcome = ToolOutcome.Succeeded, string? content = "ok")
    {
        var args = tool is "write_file" or "edit_file"
            ? $$"""{"path":"{{argValue}}"}"""
            : $$"""{"command":"{{argValue}}"}""";
        return new StepCall
        {
            CallId = Guid.NewGuid().ToString("N")[..8],
            Tool = tool,
            ArgumentsJson = args,
            State = StepCallState.Done,
            Outcome = outcome,
            Content = content,
        };
    }

    [Fact]
    public void validation_allows_disabled_without_fallbacks_and_requires_fallback_and_trigger_when_enabled()
    {
        AgentValidation.CheckModelRouting(null, []).ShouldBeNull();
        AgentValidation.CheckModelRouting(new ModelRoutingPolicy { Enabled = false }, []).ShouldBeNull();

        AgentValidation.CheckModelRouting(new ModelRoutingPolicy { Enabled = true }, [])
            .ShouldNotBeNull().ShouldContain("at least one fallback");

        AgentValidation.CheckModelRouting(
                new ModelRoutingPolicy
                {
                    Enabled = true,
                    EscalateOnHighEffort = false,
                    EscalateOnDoomLoop = false,
                    EscalateOnVerificationFailure = false,
                    EscalateOnContextOverflow = false,
                    EscalateOnComplexTask = false,
                },
                [new ProviderChoice("anthropic", "claude-sonnet")])
            .ShouldNotBeNull().ShouldContain("at least one escalation trigger");

        AgentValidation.CheckModelRouting(
                new ModelRoutingPolicy { Enabled = true },
                [new ProviderChoice("anthropic", "claude-sonnet")])
            .ShouldBeNull();
    }

    [Fact]
    public void turn_start_escalates_only_when_high_effort_enabled_and_on_primary()
    {
        var skips = new ProviderSkips(new ManualTime());
        var policy = new ModelRoutingPolicy { Enabled = true, EscalateOnHighEffort = true };
        var agent = MakeAgent(policy, ("anthropic", "claude-sonnet"));

        var highRecord = new TurnRecord { Id = Guid.NewGuid(), ReasoningEffort = ReasoningEffort.High, ProviderEntry = 0 };
        var decision = ModelRoutingEvaluator.EvaluateTurnStart(agent, highRecord, skips);
        decision.ShouldNotBeNull();
        decision.TargetEntry.ShouldBe(1);
        decision.Reason.ShouldBe(FallbackReason.HighEffort);

        var mediumRecord = new TurnRecord { Id = Guid.NewGuid(), ReasoningEffort = ReasoningEffort.Medium, ProviderEntry = 0 };
        ModelRoutingEvaluator.EvaluateTurnStart(agent, mediumRecord, skips).ShouldBeNull();

        var alreadySwitched = new TurnRecord { Id = Guid.NewGuid(), ReasoningEffort = ReasoningEffort.High, ProviderEntry = 1 };
        ModelRoutingEvaluator.EvaluateTurnStart(agent, alreadySwitched, skips).ShouldBeNull();

        var disabledHigh = MakeAgent(new ModelRoutingPolicy { Enabled = true, EscalateOnHighEffort = false }, ("anthropic", "claude-sonnet"));
        ModelRoutingEvaluator.EvaluateTurnStart(disabledHigh, highRecord, skips).ShouldBeNull();
    }

    [Fact]
    public void doom_loop_escalates_only_on_circuit_break_and_skips_degraded_fallback()
    {
        var skips = new ProviderSkips(new ManualTime());
        skips.Fail("openrouter", "m1", FallbackReason.NotAnswering);
        var agent = MakeAgent(new ModelRoutingPolicy { Enabled = true }, ("openrouter", "m1"), ("anthropic", "claude-sonnet"));

        var nudge = new DoomLoopVerdict(DoomLoopAction.Nudge, DoomLoopKind.IdenticalCalls, 3, "read_file", "nudge", "");
        ModelRoutingEvaluator.EvaluateDoomLoop(agent, 0, nudge, skips).ShouldBeNull();

        var circuitBreak = new DoomLoopVerdict(DoomLoopAction.CircuitBreak, DoomLoopKind.RepeatedFailures, 5, "edit_file", "break", "doom loop");
        var decision = ModelRoutingEvaluator.EvaluateDoomLoop(agent, 0, circuitBreak, skips);
        decision.ShouldNotBeNull();
        decision.TargetEntry.ShouldBe(2);
        decision.Reason.ShouldBe(FallbackReason.DoomLoop);
    }

    [Fact]
    public void failed_verification_call_detection_handles_exit_codes_and_denials()
    {
        PreCompletionVerifier.IsFailedVerificationCall(DoneCall("terminal", "dotnet test", ToolOutcome.Succeeded, "exit 1\nFAIL")).ShouldBeTrue();
        PreCompletionVerifier.IsFailedVerificationCall(DoneCall("terminal", "dotnet test", ToolOutcome.Succeeded, "exit 124 (timed out after 60 seconds)")).ShouldBeTrue();
        PreCompletionVerifier.IsFailedVerificationCall(DoneCall("terminal", "dotnet test", ToolOutcome.Succeeded, "no exit code (the sandbox lost track)")).ShouldBeTrue();
        PreCompletionVerifier.IsFailedVerificationCall(DoneCall("terminal", "dotnet test", ToolOutcome.Failed, "error")).ShouldBeTrue();

        PreCompletionVerifier.IsFailedVerificationCall(DoneCall("terminal", "dotnet test", ToolOutcome.Succeeded, "exit 0\nPassed")).ShouldBeFalse();
        PreCompletionVerifier.IsFailedVerificationCall(DoneCall("terminal", "dotnet test", ToolOutcome.Succeeded, "ok")).ShouldBeFalse();
        PreCompletionVerifier.IsFailedVerificationCall(DoneCall("terminal", "dotnet test", ToolOutcome.Denied, "Denied by user.")).ShouldBeFalse();
    }

    [Fact]
    public void verification_escalation_requires_code_edits_and_avoids_read_only_false_positives()
    {
        var offered = new[] { Tool("edit_file"), Tool("terminal") };

        // Read-only terminal failure without any prior code edit must NOT escalate.
        var readOnlySteps = new[] { Step(1, DoneCall("terminal", "git status", ToolOutcome.Succeeded, "exit 128\nfatal")) };
        PreCompletionVerifier.DetectFailureForEscalation(readOnlySteps, readOnlySteps, offered, alreadyNudged: false).ShouldBeNull();

        // Code edit followed by failing verification command DOES escalate.
        var failingAfterEdit = new[]
        {
            Step(1, DoneCall("edit_file", "src/App.cs")),
            Step(2, DoneCall("terminal", "dotnet test", ToolOutcome.Succeeded, "exit 1\nBuild failed")),
        };
        var failure = PreCompletionVerifier.DetectFailureForEscalation(failingAfterEdit, failingAfterEdit, offered, alreadyNudged: false);
        failure.ShouldNotBeNull();
        failure.Summary.ShouldContain("exit");

        // Subsequent passing verification clears the failure.
        var fixedAfterEdit = new[]
        {
            Step(1, DoneCall("edit_file", "src/App.cs")),
            Step(2, DoneCall("terminal", "dotnet test", ToolOutcome.Succeeded, "exit 1\nBuild failed")),
            Step(3, DoneCall("terminal", "dotnet test", ToolOutcome.Succeeded, "exit 0\nPassed")),
        };
        PreCompletionVerifier.DetectFailureForEscalation(fixedAfterEdit, fixedAfterEdit, offered, alreadyNudged: false).ShouldBeNull();

        // Unverified code edit remaining after verification nudge DOES escalate.
        var unverifiedAfterNudge = new[] { Step(1, DoneCall("edit_file", "src/App.cs")) };
        var nudgeFailure = PreCompletionVerifier.DetectFailureForEscalation(unverifiedAfterNudge, unverifiedAfterNudge, offered, alreadyNudged: true);
        nudgeFailure.ShouldNotBeNull();
        nudgeFailure.UnverifiedPaths.ShouldBe(["src/App.cs"]);
    }

    [Fact]
    public void steps_since_switch_isolates_escalated_model_from_prior_failures()
    {
        var steps = new[]
        {
            Step(1, DoneCall("edit_file", "src/App.cs")),
            Step(2, DoneCall("terminal", "dotnet test", ToolOutcome.Succeeded, "exit 1\nBuild failed")),
        };
        var switchedAt3 = new TurnRecord { Id = Guid.NewGuid(), ProviderEntry = 1, ProviderSwitchedAtStep = 3, LatestSwitchReason = FallbackReason.VerificationFailed };

        var sinceSwitch = ModelRoutingEvaluator.StepsSinceSwitch(steps, switchedAt3);
        sinceSwitch.ShouldBeEmpty();
        PreCompletionVerifier.DetectFailureForEscalation(sinceSwitch, steps, [Tool("edit_file"), Tool("terminal")], alreadyNudged: false)
            .ShouldBeNull();
    }

    [Fact]
    public void context_overflow_escalates_only_after_compaction()
    {
        var skips = new ProviderSkips(new ManualTime());
        var agent = MakeAgent(new ModelRoutingPolicy { Enabled = true }, ("anthropic", "claude-sonnet"));

        ModelRoutingEvaluator.EvaluateContextOverflow(agent, 0, alreadyCompacted: false, skips).ShouldBeNull();
        var decision = ModelRoutingEvaluator.EvaluateContextOverflow(agent, 0, alreadyCompacted: true, skips);
        decision.ShouldNotBeNull();
        decision.TargetEntry.ShouldBe(1);
        decision.Reason.ShouldBe(FallbackReason.ContextOverflow);
    }

    [Fact]
    public void handoff_note_is_harness_authored_and_placed_in_tail_without_changing_head()
    {
        var speaker = new PersonId(Guid.NewGuid());
        var ctx = new TurnContext(
            new OrgId(Guid.NewGuid()),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            speaker,
            new HashSet<PersonId> { speaker },
            new AgentId("jules"),
            null,
            [Initiators.Person(speaker)],
            new TurnId(Guid.NewGuid()));
        var agent = MakeAgent(new ModelRoutingPolicy { Enabled = true }, ("anthropic", "claude-sonnet"));
        agent.Tools = ["edit_file", "terminal"];
        var names = new Dictionary<PersonId, string> { [speaker] = "Jeff" };

        var record = new TurnRecord { Id = ctx.Turn.Value, ProviderEntry = 1, ProviderSwitchedAtStep = 3, LatestSwitchReason = FallbackReason.VerificationFailed };
        var steps = new[]
        {
            Step(1, DoneCall("edit_file", "src/App.cs")),
            Step(2, DoneCall("terminal", "dotnet test", ToolOutcome.Failed, "exit 1\nSECRET_RAW_STDOUT_NEVER_LEAK")),
        };

        var note = ModelRoutingEvaluator.BuildEscalationHandoffNote(record, steps, [Tool("edit_file"), Tool("terminal")], ["dotnet test"]);
        note.ShouldNotBeNull();
        note.ShouldContain("## Escalation handoff");
        note.ShouldContain("`src/App.cs`");
        note.ShouldContain("`dotnet test`");
        note.ShouldNotContain("SECRET_RAW_STDOUT_NEVER_LEAK");

        var baseline = PromptBuilder.Build(ctx, agent, names, [], toolsOffered: true);
        var withEscalation = PromptBuilder.Build(ctx, agent, names, [], toolsOffered: true, escalationNote: note);

        withEscalation[0].Text.ShouldBe(baseline[0].Text);
        withEscalation[^1].Text.ShouldContain("## Escalation handoff");

        // HighEffort and health fallbacks do not emit friction handoff notes.
        var highRecord = new TurnRecord { Id = ctx.Turn.Value, ProviderEntry = 1, ProviderSwitchedAtStep = 1, LatestSwitchReason = FallbackReason.HighEffort };
        ModelRoutingEvaluator.BuildEscalationHandoffNote(highRecord, steps, [Tool("terminal")]).ShouldBeNull();
    }

    [Fact]
    public void skill_review_friction_records_friction_escalations_only()
    {
        var at = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var escalatedTurn = Guid.NewGuid();
        var highEffortTurn = Guid.NewGuid();

        var report = SkillReviewFriction.Extract(
            [
                new TurnRecord { Id = escalatedTurn, Agent = "jules", StartedAt = at, LastActivityAt = at, SwitchReason = FallbackReason.VerificationFailed, LatestSwitchReason = FallbackReason.VerificationFailed },
                new TurnRecord { Id = highEffortTurn, Agent = "jules", StartedAt = at.AddMinutes(1), LastActivityAt = at.AddMinutes(1), SwitchReason = FallbackReason.HighEffort, LatestSwitchReason = FallbackReason.HighEffort },
            ],
            [
                new MessageRecord { Id = Guid.NewGuid(), TurnId = escalatedTurn, AuthorKind = AuthorKind.Agent, AuthorId = "jules", Version = 10, At = at },
                new MessageRecord { Id = Guid.NewGuid(), TurnId = highEffortTurn, AuthorKind = AuthorKind.Agent, AuthorId = "jules", Version = 11, At = at.AddMinutes(1) },
            ],
            [],
            "jules",
            new HashSet<string>(),
            reviewedTo: 0);

        report.Notes.ShouldContain(n => n.TurnId == escalatedTurn && n.Tag == "model escalated to backup (verification failed)");
        report.Notes.ShouldNotContain(n => n.TurnId == highEffortTurn);
    }
}
