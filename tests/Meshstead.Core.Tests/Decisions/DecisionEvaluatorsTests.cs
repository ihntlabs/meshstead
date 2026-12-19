using Meshstead.Agents;
using Meshstead.Decisions;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Decisions;

public class DecisionEvaluatorsTests
{
    private sealed class StaticSecrets(params string[] values) : IKnownSecrets
    {
        public int ContentFloor => SecretForms.ContentMinLength;
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(values);
    }

    private sealed class ThrowingSecrets : IKnownSecrets
    {
        public int ContentFloor => SecretForms.ContentMinLength;
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
            throw new InvalidOperationException("vault locked");
    }

    [Fact]
    public void optional_triage_stays_quiet_only_when_confident_no()
    {
        var quiet = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            [DecisionEvaluators.ShouldRespondQuestionId] = new("noul", 0.08, null, null, 0.91, null),
        });
        DecisionEvaluators.ShouldStayQuiet(quiet, 0.75).ShouldBeTrue();

        var lowConfidence = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            [DecisionEvaluators.ShouldRespondQuestionId] = new("noul", 0.35, null, null, 0.60, null),
        });
        DecisionEvaluators.ShouldStayQuiet(lowConfidence, 0.75).ShouldBeFalse();

        var shouldSpeak = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            [DecisionEvaluators.ShouldRespondQuestionId] = new("noul", 0.85, null, null, 0.90, null),
        });
        DecisionEvaluators.ShouldStayQuiet(shouldSpeak, 0.75).ShouldBeFalse();

        DecisionEvaluators.ShouldStayQuiet(DecisionResult.Failed(DecisionFault.Timeout), 0.75).ShouldBeFalse();
    }

    [Fact]
    public void complexity_interpreter_maps_levels_and_fails_open_on_uncertainty()
    {
        var complex = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            [DecisionEvaluators.TaskComplexityQuestionId] = new("choice", null, "complex", null, 0.88, null),
        });
        DecisionEvaluators.InterpretComplexity(complex, 0.75)
            .ShouldBe(new ComplexityAssessment(true, true, ReasoningEffort.High));

        var simple = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            [DecisionEvaluators.TaskComplexityQuestionId] = new("choice", null, "simple", null, 0.82, null),
        });
        DecisionEvaluators.InterpretComplexity(simple, 0.75)
            .ShouldBe(new ComplexityAssessment(true, false, ReasoningEffort.Low));

        var uncertain = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            [DecisionEvaluators.TaskComplexityQuestionId] = new("choice", null, "complex", null, 0.55, null),
        });
        DecisionEvaluators.InterpretComplexity(uncertain, 0.75)
            .ShouldBe(new ComplexityAssessment(false, false, null));
    }

    [Fact]
    public void memory_and_skill_gates_skip_only_on_confident_no()
    {
        var skipMem = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            [DecisionEvaluators.HasLastingFactsQuestionId] = new("noul", 0.05, null, null, 0.92, null),
        });
        DecisionEvaluators.ShouldSkipMemoryLearning(skipMem, 0.75).ShouldBeTrue();

        var keepMem = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            [DecisionEvaluators.HasLastingFactsQuestionId] = new("noul", 0.70, null, null, 0.80, null),
        });
        DecisionEvaluators.ShouldSkipMemoryLearning(keepMem, 0.75).ShouldBeFalse();

        var skipSkill = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            [DecisionEvaluators.WorthSkillReviewQuestionId] = new("noul", 0.10, null, null, 0.85, null),
        });
        DecisionEvaluators.ShouldSkipSkillReview(skipSkill, 0.75).ShouldBeTrue();
    }

    [Fact]
    public void evaluate_complex_task_requires_escalation_model_and_policy_enabled()
    {
        var primary = new AgentDefinition
        {
            Id = "jules",
            Provider = "ollama",
            Model = "qwen3",
            EscalationModel = new ProviderChoice("anthropic", "sonnet"),
            ModelRouting = new ModelRoutingPolicy { Enabled = true, EscalateOnComplexTask = true },
        };
        var skips = new ProviderSkips(TimeProvider.System);
        var record = new TurnRecord { Id = Guid.NewGuid(), ProviderEntry = 0 };

        var decision = ModelRoutingEvaluator.EvaluateComplexTask(primary, record, skips);
        decision.ShouldNotBeNull();
        decision.TargetEntry.ShouldBe(0);
        decision.Escalated.ShouldBeTrue();
        decision.Reason.ShouldBe(FallbackReason.ClassifiedComplex);

        var disabledPolicy = new AgentDefinition
        {
            Id = "jules",
            Provider = "ollama",
            Model = "qwen3",
            EscalationModel = new ProviderChoice("anthropic", "sonnet"),
            ModelRouting = new ModelRoutingPolicy { Enabled = true, EscalateOnComplexTask = false },
        };
        ModelRoutingEvaluator.EvaluateComplexTask(disabledPolicy, record, skips).ShouldBeNull();

        var fallbackOnly = new AgentDefinition
        {
            Id = "jules",
            Provider = "ollama",
            Model = "qwen3",
            Fallbacks = [new ProviderChoice("anthropic", "sonnet")],
            ModelRouting = new ModelRoutingPolicy { Enabled = true, EscalateOnComplexTask = true },
        };
        ModelRoutingEvaluator.EvaluateComplexTask(fallbackOnly, record, skips).ShouldBeNull();
    }

    [Fact]
    public void decision_classifier_policy_defaults_auto_adjust_reasoning_effort_true_and_fault_is_enum()
    {
        var policy = new DecisionClassifierPolicy("gemini", "gemini-decision-2", 1500, 0.75, true, true, true);
        policy.AutoAdjustReasoningEffort.ShouldBeTrue();

        var setting = new DecisionClassifierSetting();
        setting.AutoAdjustReasoningEffort.ShouldBeTrue();
        setting.ToString().ShouldContain("AutoAdjustReasoningEffort = True");

        var faultProp = typeof(DecisionLogRecord).GetProperty(nameof(DecisionLogRecord.Fault));
        faultProp.ShouldNotBeNull();
        faultProp.PropertyType.ShouldBe(typeof(DecisionFault?));
    }

    [Fact]
    public void summarize_verdict_extracts_answer_without_prompt_text()
    {
        var choice = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            ["complexity"] = new("choice", null, "complex", null, 0.91, null),
        });
        DecisionClassifierService.SummarizeVerdict(choice).ShouldBe(("complex", 0.91));

        var noulYes = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            ["respond"] = new("noul", 0.87, null, null, 0.88, null),
        });
        DecisionClassifierService.SummarizeVerdict(noulYes).ShouldBe(("yes (0.87)", 0.88));

        var failed = DecisionResult.Failed(DecisionFault.Timeout);
        DecisionClassifierService.SummarizeVerdict(failed).ShouldBe((null, null));

        var combined = DecisionResult.Ok(new Dictionary<string, DecisionQuestionAnswer>
        {
            ["should_respond"] = new("noul", 0.91, null, null, 0.94, null),
            ["task_complexity"] = new("choice", null, "complex", null, 0.82, null),
        });
        DecisionClassifierService.SummarizeVerdict(combined)
            .ShouldBe(("should_respond=yes (0.91); task_complexity=complex", 0.82));
    }

    [Fact]
    public async Task scrubber_blocks_held_secrets_key_shapes_and_unreadable_secret_sources()
    {
        const string heldKey = "held-secret-token-value-12345";
        var ok = await DecisionInputScrubber.ScrubAsync("Hello, can you summarize this PR?", [new StaticSecrets(heldKey)], CancellationToken.None);
        ok.ShouldBe("Hello, can you summarize this PR?");

        var blockedHeld = await DecisionInputScrubber.ScrubAsync($"Use {heldKey} to deploy", [new StaticSecrets(heldKey)], CancellationToken.None);
        blockedHeld.ShouldBeNull();

        var blockedShape = await DecisionInputScrubber.ScrubAsync("My token is ghp_1234567890abcdefghijklmnopqrstuvwxyz", [new StaticSecrets()], CancellationToken.None);
        blockedShape.ShouldBeNull();

        var blockedError = await DecisionInputScrubber.ScrubAsync("Normal text", [new ThrowingSecrets()], CancellationToken.None);
        blockedError.ShouldBeNull();
    }

    [Fact]
    public async Task scrubber_catches_secret_past_600_char_turn_excerpt_truncation_and_gate_rejects_oversized_transcripts()
    {
        const string secret = "secret-past-600-boundary-123456";
        var longText = new string('a', 610) + secret;
        var agent = new AgentDefinition { Id = "jules", DisplayName = "Jules" };
        var trigger = new MessageRecord { Id = Guid.NewGuid(), AuthorKind = AuthorKind.Person, AuthorId = Guid.NewGuid().ToString(), Text = longText };

        var req = DecisionEvaluators.BuildTurnStepRequest(
            agent,
            trigger,
            [trigger],
            new Dictionary<PersonId, string>(),
            new Dictionary<string, string>(),
            [],
            new Dictionary<string, TurnStatus>(),
            includeOptionalTriage: true,
            includeComplexity: false);

        req.Input.ShouldNotContain(secret);
        var scrubbed = await DecisionInputScrubber.ScrubAsync(req.Input, req.UncutTexts, [new StaticSecrets(secret)], CancellationToken.None);
        scrubbed.ShouldBeNull();

        DecisionEvaluators.CanGateTranscript(new string('x', DecisionEvaluators.MaxGateTranscriptChars)).ShouldBeTrue();
        DecisionEvaluators.CanGateTranscript(new string('x', DecisionEvaluators.MaxGateTranscriptChars + 1)).ShouldBeFalse();
    }
}
