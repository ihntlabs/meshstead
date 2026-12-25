using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Turns;

/// <summary>A turn-scoped model escalation decision produced by <see cref="ModelRoutingEvaluator"/>.</summary>
public sealed record RoutingDecision(
    int TargetEntry,
    ProviderChoice From,
    FallbackReason Reason,
    string? Detail = null,
    bool Escalated = false);

/// <summary>
/// Pure domain evaluator for local-first verification-gated model routing.
/// Decides when a turn should escalate to <see cref="AgentDefinition.EscalationModel"/> (projected via
/// <see cref="AgentDefinition.AsEscalated"/> at chain index 0) without mutating <see cref="ProviderSkips"/>,
/// and builds strictly harness-authored handoff guidance for the escalated model's prompt tail.
/// </summary>
public static class ModelRoutingEvaluator
{
    private const int MaxListedPaths = 5;

    public static IReadOnlyList<TurnStepRecord> StepsSinceSwitch(
        IReadOnlyList<TurnStepRecord> currentTurnSteps,
        TurnRecord record)
    {
        if (currentTurnSteps.Count == 0 || record.ProviderSwitchedAtStep <= 0)
            return currentTurnSteps;
        return currentTurnSteps.Where(s => s.Step >= record.ProviderSwitchedAtStep).ToList();
    }

    public static RoutingDecision? EvaluateTurnStart(
        AgentDefinition primary,
        TurnRecord record,
        ProviderSkips skips)
    {
        if (record.Escalated || record.ProviderEntry != 0)
            return null;
        if (!primary.EffectiveModelRouting.Allows(FallbackReason.HighEffort))
            return null;
        if (record.ReasoningEffort != ReasoningEffort.High)
            return null;
        if (primary.EscalationModel is not { } esc || skips.Skipped(esc.Provider, esc.Model) is not null)
            return null;
        return new RoutingDecision(0, primary.Chain[0], FallbackReason.HighEffort, Escalated: true);
    }

    public static RoutingDecision? EvaluateComplexTask(
        AgentDefinition primary,
        TurnRecord record,
        ProviderSkips skips)
    {
        if (record.Escalated || record.ProviderEntry != 0)
            return null;
        if (!primary.EffectiveModelRouting.Allows(FallbackReason.ClassifiedComplex))
            return null;
        if (primary.EscalationModel is not { } esc || skips.Skipped(esc.Provider, esc.Model) is not null)
            return null;
        return new RoutingDecision(0, primary.Chain[0], FallbackReason.ClassifiedComplex, Escalated: true);
    }

    public static RoutingDecision? EvaluateDoomLoop(
        AgentDefinition primary,
        int currentEntry,
        DoomLoopVerdict verdict,
        ProviderSkips skips,
        bool alreadyEscalated = false)
    {
        if (alreadyEscalated)
            return null;
        if (verdict.Action != DoomLoopAction.CircuitBreak)
            return null;
        if (!primary.EffectiveModelRouting.Allows(FallbackReason.DoomLoop))
            return null;
        if (primary.EscalationModel is not { } esc || skips.Skipped(esc.Provider, esc.Model) is not null)
            return null;
        var from = currentEntry >= 0 && currentEntry < primary.Chain.Count ? primary.Chain[currentEntry] : primary.Chain[0];
        return new RoutingDecision(0, from, FallbackReason.DoomLoop, verdict.FailureReason, Escalated: true);
    }

    public static RoutingDecision? EvaluateVerificationFailure(
        AgentDefinition primary,
        int currentEntry,
        TurnRecord record,
        int currentStep,
        TurnSettings settings,
        DateTimeOffset now,
        IReadOnlyList<TurnStepRecord> currentTurnSteps,
        IReadOnlyList<ToolDefinition> offeredTools,
        ProviderSkips skips)
    {
        if (record.Escalated)
            return null;
        if (!primary.EffectiveModelRouting.Allows(FallbackReason.VerificationFailed))
            return null;
        if (primary.EscalationModel is not { } esc || skips.Skipped(esc.Provider, esc.Model) is not null)
            return null;
        if (!PreCompletionVerifier.HasVerificationHeadroom(record, currentStep, settings, now, primary.DisplayName))
            return null;

        var stepsSinceSwitch = StepsSinceSwitch(currentTurnSteps, record);
        if (PreCompletionVerifier.DetectFailureForEscalation(stepsSinceSwitch, currentTurnSteps, offeredTools, record.VerificationNudged) is not { } failure)
            return null;

        var from = currentEntry >= 0 && currentEntry < primary.Chain.Count ? primary.Chain[currentEntry] : primary.Chain[0];
        return new RoutingDecision(0, from, FallbackReason.VerificationFailed, failure.Summary, Escalated: true);
    }

    public static RoutingDecision? EvaluateContextOverflow(
        AgentDefinition primary,
        int currentEntry,
        bool alreadyCompacted,
        ProviderSkips skips,
        bool alreadyEscalated = false)
    {
        if (alreadyEscalated)
            return null;
        if (!alreadyCompacted)
            return null;
        if (!primary.EffectiveModelRouting.Allows(FallbackReason.ContextOverflow))
            return null;
        if (primary.EscalationModel is not { } esc || skips.Skipped(esc.Provider, esc.Model) is not null)
            return null;
        var from = currentEntry >= 0 && currentEntry < primary.Chain.Count ? primary.Chain[currentEntry] : primary.Chain[0];
        return new RoutingDecision(0, from, FallbackReason.ContextOverflow, Escalated: true);
    }

    /// <summary>
    /// Builds a strictly harness-authored tail note explaining why the turn escalated from the previous model.
    /// Never includes raw tool stdout/stderr. Returns null for health fallbacks and upfront <see cref="FallbackReason.HighEffort"/>.
    /// </summary>
    public static string? BuildEscalationHandoffNote(
        TurnRecord record,
        IReadOnlyList<TurnStepRecord> currentTurnSteps,
        IReadOnlyList<ToolDefinition> offeredTools,
        IReadOnlyList<string>? declaredVerifyCommands = null)
    {
        if ((!record.Escalated && record.ProviderEntry <= 0) || record.LatestSwitchReason is not { } reason || !reason.IsFrictionEscalation())
            return null;

        var note = reason switch
        {
            FallbackReason.DoomLoop =>
                "## Escalation handoff\n" +
                "The previous model repeated tool calls without making progress and was escalated to you. " +
                "Review the steps taken so far, diagnose why the prior approach stalled, choose a different strategy, and verify your result before replying.",
            FallbackReason.VerificationFailed => BuildVerificationHandoff(currentTurnSteps, offeredTools, declaredVerifyCommands),
            FallbackReason.ContextOverflow =>
                "## Escalation handoff\n" +
                "The prompt exceeded the previous model's context window even after compaction and was escalated to you. " +
                "Continue from the summarized conversation and completed steps above to finish the request.",
            _ => null,
        };

        return note;
    }

    private static string BuildVerificationHandoff(
        IReadOnlyList<TurnStepRecord> currentTurnSteps,
        IReadOnlyList<ToolDefinition> offeredTools,
        IReadOnlyList<string>? declaredVerifyCommands)
    {
        var unverified = PreCompletionVerifier.CollectUnverifiedEditedFiles(currentTurnSteps);
        var filesPart = "";
        if (unverified.Count > 0)
        {
            var shown = unverified.Take(MaxListedPaths).Select(p => $"`{PromptBuilder.OneLine(p)}`").ToList();
            var more = unverified.Count > MaxListedPaths ? $" (+{unverified.Count - MaxListedPaths} more)" : "";
            filesPart = $" Edited files needing verification: {string.Join(", ", shown)}{more}.";
        }

        var verifyPart = "";
        if (declaredVerifyCommands is { Count: > 0 })
        {
            var cmds = string.Join(", ", declaredVerifyCommands.Select(c => $"`{PromptBuilder.OneLine(c)}`"));
            verifyPart = $" Declared verification checks: {cmds}.";
        }
        else if (PreCompletionVerifier.HasVerificationTool(offeredTools))
        {
            verifyPart = " Run a build, typecheck, lint, or test command to verify the workspace changes pass before replying.";
        }

        return "## Escalation handoff\n" +
            "The previous model left workspace code or configuration edits unverified or with a failing verification check, so this turn was escalated to you." +
            filesPart + verifyPart + " Fix any remaining issues and report the observed verification result.";
    }
}
