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

    private static AgentDefinition MakeAgent(ModelRoutingPolicy? routing = null, ProviderChoice? escalation = null, params (string Provider, string Model)[] fallbacks) => new()
    {
        Id = "jules",
        DisplayName = "Jules",
        Soul = "Help.",
        Provider = "ollama",
        Model = "qwen3-coder",
        EscalationModel = escalation,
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
    public void validation_allows_disabled_without_escalation_model_and_requires_escalation_model_and_trigger_when_enabled()
    {
        AgentValidation.CheckModelRouting(null, (ProviderChoice?)null).ShouldBeNull();
        AgentValidation.CheckModelRouting(new ModelRoutingPolicy { Enabled = false }, (ProviderChoice?)null).ShouldBeNull();

        AgentValidation.CheckModelRouting(new ModelRoutingPolicy { Enabled = true }, (ProviderChoice?)null)
            .ShouldNotBeNull().ShouldContain("escalation model");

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
                new ProviderChoice("anthropic", "claude-sonnet"))
            .ShouldNotBeNull().ShouldContain("at least one escalation trigger");

        AgentValidation.CheckModelRouting(
                new ModelRoutingPolicy { Enabled = true },
                new ProviderChoice("anthropic", "claude-sonnet"))
            .ShouldBeNull();
    }

    [Fact]
    public async Task check_escalation_model_rejects_primary_unknown_provider_and_blank_model()
    {
        var catalog = new FakeProviderCatalog("ollama", "anthropic");

        (await AgentValidation.CheckEscalationModelAsync("ollama", "qwen3", null, catalog, CancellationToken.None)).ShouldBeNull();
        (await AgentValidation.CheckEscalationModelAsync("ollama", "qwen3", new ProviderChoice("ollama", " qwen3 "), catalog, CancellationToken.None))
            .ShouldNotBeNull().ShouldContain("same as the agent's primary model");
        (await AgentValidation.CheckEscalationModelAsync("ollama", "qwen3", new ProviderChoice("unknown", "m"), catalog, CancellationToken.None))
            .ShouldNotBeNull().ShouldContain("Unknown provider");
        (await AgentValidation.CheckEscalationModelAsync("ollama", "qwen3", new ProviderChoice("anthropic", "  "), catalog, CancellationToken.None))
            .ShouldNotBeNull().ShouldContain("needs a model");
        (await AgentValidation.CheckEscalationModelAsync("ollama", "qwen3", new ProviderChoice("anthropic", "claude-sonnet"), catalog, CancellationToken.None))
            .ShouldBeNull();
    }

    [Fact]
    public void turn_start_escalates_only_when_high_effort_enabled_and_on_primary_even_with_empty_fallbacks()
    {
        var skips = new ProviderSkips(new ManualTime());
        var policy = new ModelRoutingPolicy { Enabled = true, EscalateOnHighEffort = true };
        var agent = MakeAgent(policy, new ProviderChoice("anthropic", "claude-sonnet"));

        var highRecord = new TurnRecord { Id = Guid.NewGuid(), ReasoningEffort = ReasoningEffort.High, ProviderEntry = 0 };
        var decision = ModelRoutingEvaluator.EvaluateTurnStart(agent, highRecord, skips);
        decision.ShouldNotBeNull();
        decision.TargetEntry.ShouldBe(0);
        decision.Escalated.ShouldBeTrue();
        decision.Reason.ShouldBe(FallbackReason.HighEffort);

        var mediumRecord = new TurnRecord { Id = Guid.NewGuid(), ReasoningEffort = ReasoningEffort.Medium, ProviderEntry = 0 };
        ModelRoutingEvaluator.EvaluateTurnStart(agent, mediumRecord, skips).ShouldBeNull();

        var alreadyEscalated = new TurnRecord { Id = Guid.NewGuid(), ReasoningEffort = ReasoningEffort.High, ProviderEntry = 0, Escalated = true };
        ModelRoutingEvaluator.EvaluateTurnStart(agent, alreadyEscalated, skips).ShouldBeNull();

        var disabledHigh = MakeAgent(new ModelRoutingPolicy { Enabled = true, EscalateOnHighEffort = false }, new ProviderChoice("anthropic", "claude-sonnet"));
        ModelRoutingEvaluator.EvaluateTurnStart(disabledHigh, highRecord, skips).ShouldBeNull();
    }

    [Fact]
    public void doom_loop_escalates_only_on_circuit_break_and_respects_escalation_model_health()
    {
        var skips = new ProviderSkips(new ManualTime());
        var esc = new ProviderChoice("anthropic", "claude-sonnet");
        var agent = MakeAgent(new ModelRoutingPolicy { Enabled = true }, esc, ("openrouter", "m1"));

        var nudge = new DoomLoopVerdict(DoomLoopAction.Nudge, DoomLoopKind.IdenticalCalls, 3, "read_file", "nudge", "");
        ModelRoutingEvaluator.EvaluateDoomLoop(agent, 0, nudge, skips).ShouldBeNull();

        var circuitBreak = new DoomLoopVerdict(DoomLoopAction.CircuitBreak, DoomLoopKind.RepeatedFailures, 5, "edit_file", "break", "doom loop");
        var decision = ModelRoutingEvaluator.EvaluateDoomLoop(agent, 0, circuitBreak, skips);
        decision.ShouldNotBeNull();
        decision.TargetEntry.ShouldBe(0);
        decision.Escalated.ShouldBeTrue();
        decision.Reason.ShouldBe(FallbackReason.DoomLoop);

        // Already escalated must not escalate again.
        ModelRoutingEvaluator.EvaluateDoomLoop(agent, 0, circuitBreak, skips, alreadyEscalated: true).ShouldBeNull();

        // Degraded escalation model skips escalation.
        skips.Fail(esc.Provider, esc.Model, FallbackReason.NotAnswering);
        ModelRoutingEvaluator.EvaluateDoomLoop(agent, 0, circuitBreak, skips).ShouldBeNull();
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
        var agent = MakeAgent(new ModelRoutingPolicy { Enabled = true }, new ProviderChoice("anthropic", "claude-sonnet"));

        ModelRoutingEvaluator.EvaluateContextOverflow(agent, 0, alreadyCompacted: false, skips).ShouldBeNull();
        var decision = ModelRoutingEvaluator.EvaluateContextOverflow(agent, 0, alreadyCompacted: true, skips);
        decision.ShouldNotBeNull();
        decision.TargetEntry.ShouldBe(0);
        decision.Escalated.ShouldBeTrue();
        decision.Reason.ShouldBe(FallbackReason.ContextOverflow);
        ModelRoutingEvaluator.EvaluateContextOverflow(agent, 0, alreadyCompacted: true, skips, alreadyEscalated: true).ShouldBeNull();
    }

    [Fact]
    public void handoff_note_is_harness_authored_and_works_at_entry_zero_when_escalated()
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
        var agent = MakeAgent(new ModelRoutingPolicy { Enabled = true }, new ProviderChoice("anthropic", "claude-sonnet"));
        agent.Tools = ["edit_file", "terminal"];
        var names = new Dictionary<PersonId, string> { [speaker] = "Jeff" };

        // Escalated turn runs at ProviderEntry = 0 of AsEscalated() and must still receive its handoff note.
        var record = new TurnRecord { Id = ctx.Turn.Value, ProviderEntry = 0, Escalated = true, ProviderSwitchedAtStep = 3, LatestSwitchReason = FallbackReason.VerificationFailed };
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

        // HighEffort and ManualEscalation do not emit friction handoff notes.
        var highRecord = new TurnRecord { Id = ctx.Turn.Value, ProviderEntry = 0, Escalated = true, ProviderSwitchedAtStep = 1, LatestSwitchReason = FallbackReason.HighEffort };
        ModelRoutingEvaluator.BuildEscalationHandoffNote(highRecord, steps, [Tool("terminal")]).ShouldBeNull();
        var manualRecord = new TurnRecord { Id = ctx.Turn.Value, ProviderEntry = 0, Escalated = true, ProviderSwitchedAtStep = 1, LatestSwitchReason = FallbackReason.ManualEscalation };
        ModelRoutingEvaluator.BuildEscalationHandoffNote(manualRecord, steps, [Tool("terminal")]).ShouldBeNull();

        // Unescalated turn at entry 0 gets no note.
        var primaryRecord = new TurnRecord { Id = ctx.Turn.Value, ProviderEntry = 0, Escalated = false, LatestSwitchReason = FallbackReason.VerificationFailed };
        ModelRoutingEvaluator.BuildEscalationHandoffNote(primaryRecord, steps, [Tool("terminal")]).ShouldBeNull();
    }

    [Fact]
    public void as_escalated_projects_escalation_model_at_zero_and_keeps_outage_fallbacks_without_primary()
    {
        var agent = MakeAgent(
            new ModelRoutingPolicy { Enabled = true },
            new ProviderChoice("anthropic", "claude-sonnet"),
            ("anthropic", "claude-sonnet"),
            ("openrouter", "backup-model"));
        agent.ContextWindow = 32_000;

        // Primary Chain remains strictly outage-only.
        agent.Chain.Select(c => (c.Provider, c.Model)).ShouldBe([
            ("ollama", "qwen3-coder"),
            ("anthropic", "claude-sonnet"),
            ("openrouter", "backup-model"),
        ]);

        var escalated = agent.AsEscalated();
        escalated.Provider.ShouldBe("anthropic");
        escalated.Model.ShouldBe("claude-sonnet");
        escalated.ContextWindow.ShouldBeNull();
        // EscalationModel deduplicated from Fallbacks; primary is NOT in the escalated chain.
        escalated.Chain.Select(c => (c.Provider, c.Model)).ShouldBe([
            ("anthropic", "claude-sonnet"),
            ("openrouter", "backup-model"),
        ]);

        // Works cleanly with empty Fallbacks.
        var noFallbacks = MakeAgent(new ModelRoutingPolicy { Enabled = true }, new ProviderChoice("anthropic", "claude-sonnet"));
        var escNoFb = noFallbacks.AsEscalated();
        escNoFb.Chain.Count.ShouldBe(1);
        escNoFb.On(0).Model.ShouldBe("claude-sonnet");

        // Returns same instance when no EscalationModel is set.
        var unconfigured = MakeAgent(null, escalation: null, ("openrouter", "backup-model"));
        unconfigured.AsEscalated().ShouldBeSameAs(unconfigured);
    }

    [Fact]
    public void outage_failover_from_escalated_turn_moves_to_fallbacks_without_dropping_back_to_primary()
    {
        var skips = new ProviderSkips(new ManualTime());
        var agent = MakeAgent(
            new ModelRoutingPolicy { Enabled = true },
            new ProviderChoice("anthropic", "claude-sonnet"),
            ("openrouter", "backup-model"));

        var effectiveBase = agent.AsEscalated();
        skips.Fail("anthropic", "claude-sonnet", FallbackReason.NotAnswering);

        var next = ProviderChain.PickNextAvailable(effectiveBase, 0, skips);
        next.ShouldBe(1);
        effectiveBase.On(next!.Value).Provider.ShouldBe("openrouter");
        effectiveBase.On(next.Value).Model.ShouldBe("backup-model");
        // Primary ("ollama"/"qwen3-coder") is never in effectiveBase.Chain.
        effectiveBase.Chain.ShouldNotContain(c => c.Provider == "ollama" && c.Model == "qwen3-coder");
    }

    [Fact]
    public void turn_ids_for_escalation_are_deterministic_and_distinct_from_retry()
    {
        var sourceTurn = Guid.NewGuid();
        var esc1 = TurnIds.ForEscalation(sourceTurn);
        var esc2 = TurnIds.ForEscalation(sourceTurn);
        var retry = TurnIds.ForRetry(sourceTurn);

        esc1.ShouldBe(esc2);
        esc1.ShouldNotBe(retry);
        esc1.Value.ShouldNotBe(sourceTurn);
    }

    [Fact]
    public void turn_record_projection_keeps_escalated_sticky_and_tracks_auto_effort()
    {
        var turnId = Guid.NewGuid();
        var threadId = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var proj = new TurnRecordProjection();

        var record = proj.Evolve(null, turnId, Wrap(threadId, new TurnStarted(
            turnId, Guid.NewGuid(), "jules", Guid.NewGuid(), TurnMode.Required, at,
            Escalated: true, SwitchFromProvider: "ollama", SwitchFromModel: "qwen3-coder")));
        record.Escalated.ShouldBeTrue();
        record.ProviderEntry.ShouldBe(0);
        record.SwitchFromProvider.ShouldBe("ollama");
        record.SwitchFromModel.ShouldBe("qwen3-coder");
        record.SwitchReason.ShouldBe(FallbackReason.ManualEscalation);
        record.LatestSwitchReason.ShouldBe(FallbackReason.ManualEscalation);

        // Subsequent outage failover move keeps Escalated sticky = true.
        record = proj.Evolve(record, turnId, Wrap(threadId, new TurnProviderSwitched(
            turnId, 2, 1, "anthropic", "claude-sonnet", FallbackReason.NotAnswering, at.AddSeconds(5), Escalated: false)));
        record.Escalated.ShouldBeTrue();
        record.ProviderEntry.ShouldBe(1);
        record.SwitchReason.ShouldBe(FallbackReason.ManualEscalation);
        record.LatestSwitchReason.ShouldBe(FallbackReason.NotAnswering);

        // Auto-selected reasoning effort sets EffortAutoSelected.
        record = proj.Evolve(record, turnId, Wrap(threadId, new TurnReasoningEffortResolved(
            turnId, ReasoningEffort.Medium, at.AddSeconds(6), AutoSelected: true)));
        record.ReasoningEffort.ShouldBe(ReasoningEffort.Medium);
        record.EffortAutoSelected.ShouldBeTrue();
    }

    [Fact]
    public void waiting_turn_handoff_preserves_force_escalate()
    {
        var threadId = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
        var thread = new ConversationThread { Id = threadId, RoomId = Guid.NewGuid(), OrgId = Guid.NewGuid() };

        thread.Apply(new TurnWaiting(
            turnId, triggerId, "jules", TurnMode.Required, NamedPlainly: false, at,
            Resume: false, WaitForAgentIdle: false, ReasoningEffort: ReasoningEffort.Medium, ForceEscalate: true));

        thread.Waiting.Count.ShouldBe(1);
        var queued = thread.Waiting[0];
        queued.ForceEscalate.ShouldBeTrue();

        var handedOff = TurnWriter.HandOffRunTurn(threadId, queued);
        handedOff.ThreadId.ShouldBe(threadId);
        handedOff.TurnId.ShouldBe(turnId);
        handedOff.TriggerMessageId.ShouldBe(triggerId);
        handedOff.ReasoningEffort.ShouldBe(ReasoningEffort.Medium);
        handedOff.ForceEscalate.ShouldBeTrue();
    }

    [Fact]
    public void provider_moves_matches_held_checks_both_entry_and_escalated()
    {
        var primary = new TurnRecord { Id = Guid.NewGuid(), ProviderEntry = 0, Escalated = false };
        var escalatedAtZero = new TurnRecord { Id = primary.Id, ProviderEntry = 0, Escalated = true };
        var escalatedFailover = new TurnRecord { Id = primary.Id, ProviderEntry = 1, Escalated = true };

        ProviderMoves.MatchesHeld(primary, heldEntry: 0, heldEscalated: false).ShouldBeTrue();
        ProviderMoves.MatchesHeld(escalatedAtZero, heldEntry: 0, heldEscalated: false).ShouldBeFalse();
        ProviderMoves.MatchesHeld(escalatedAtZero, heldEntry: 0, heldEscalated: true).ShouldBeTrue();
        ProviderMoves.MatchesHeld(escalatedFailover, heldEntry: 0, heldEscalated: true).ShouldBeFalse();
        ProviderMoves.MatchesHeld(null, heldEntry: 0, heldEscalated: false).ShouldBeFalse();
    }

    private static JasperFx.Events.IEvent Wrap<T>(Guid streamId, T data) where T : notnull =>
        new JasperFx.Events.Event<T>(data) { StreamId = streamId, Version = 1 };

    private sealed class FakeProviderCatalog(params string[] providers) : IAgentProviderCatalog
    {
        private readonly HashSet<string> known = new(providers, StringComparer.OrdinalIgnoreCase);
        public Task<bool> HasProviderAsync(string provider, CancellationToken ct) => Task.FromResult(known.Contains(provider));
        public Task<(IReadOnlyList<string>? Models, string? Error)> ListModelsAsync(string provider, CancellationToken ct) =>
            Task.FromResult<(IReadOnlyList<string>? Models, string? Error)>((null, null));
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
