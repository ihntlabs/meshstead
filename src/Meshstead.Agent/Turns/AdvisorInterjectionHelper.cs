using System.Text;
using Meshstead.Advisors;
using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Agent.Advisors;

/// <summary>
/// Pure helper for deciding when <see cref="DecideNextHandler"/> should invoke a one-shot
/// read-only advisor interjection before full turn escalation, and for building strictly
/// harness-authored summaries (never raw untrusted tool stdout/stderr).
/// </summary>
public static class AdvisorInterjectionHelper
{
    private const int MaxRecentSteps = 6;
    private const int MaxListedPaths = 8;

    public static bool CanInterject(
        IAdvisorService? advisorService,
        AgentDefinition primary,
        bool isEscalated,
        TurnRecord record,
        bool alreadyAttemptedThisStep = false) =>
        advisorService is not null
        && primary.EffectiveModelRouting.Enabled
        && primary.EffectiveModelRouting.UseAdvisorBeforeEscalation
        && primary.EscalationModel is not null
        && !isEscalated
        && !record.AdvisorInterjected
        && !alreadyAttemptedThisStep;

    public static string FormatPromptNote(string guidance) =>
        "## Advisor guidance\n" + guidance.Trim();

    public static AdvisorRequest BuildDoomLoopRequest(
        Guid orgId,
        Guid threadId,
        Guid turnId,
        string agentId,
        DoomLoopVerdict doom,
        IReadOnlyList<TurnStepRecord> stepsForCurrentProvider,
        IReadOnlyList<TurnStepRecord> currentTurnSteps,
        Guid? personId = null)
    {
        var question =
            $"The agent hit a doom-loop warning ({doom.Kind}, streak {doom.Streak}) involving `{PromptBuilder.OneLine(doom.ToolName)}`. " +
            "Provide concise, actionable guidance to break the loop on the next step without repeating the same failing call.";

        var sb = new StringBuilder();
        sb.AppendLine($"Trigger: doom_loop ({doom.Kind}, streak={doom.Streak}, tools={PromptBuilder.OneLine(doom.ToolName)})");
        AppendEditedPaths(sb, currentTurnSteps);
        AppendRecentToolOutcomes(sb, stepsForCurrentProvider);

        return new AdvisorRequest(
            orgId,
            threadId,
            turnId,
            agentId,
            question,
            sb.ToString().TrimEnd(),
            AdvisorLimits.PurposeInterjection,
            PersonId: personId);
    }

    public static AdvisorRequest BuildVerificationRequest(
        Guid orgId,
        Guid threadId,
        Guid turnId,
        string agentId,
        IReadOnlyList<string> unverifiedPaths,
        VerificationFailure? failure,
        IReadOnlyList<string>? declaredVerifyCommands,
        IReadOnlyList<TurnStepRecord> currentTurnSteps,
        Guid? personId = null)
    {
        var reason = failure?.Summary ?? "edited workspace code/config files were not verified before finishing";
        var question =
            $"The agent attempted to finish its turn, but verification has not passed ({PromptBuilder.OneLine(reason)}). " +
            "Provide concise, actionable guidance on the exact verification or debugging step to run next before finishing.";

        var sb = new StringBuilder();
        sb.AppendLine($"Trigger: pre_completion_verification ({PromptBuilder.OneLine(reason)})");

        var paths = unverifiedPaths.Count > 0
            ? unverifiedPaths
            : failure?.UnverifiedPaths is { Count: > 0 } failPaths
                ? failPaths
                : PreCompletionVerifier.CollectUnverifiedEditedFiles(currentTurnSteps);
        if (paths.Count > 0)
        {
            var shown = paths.Take(MaxListedPaths).Select(PromptBuilder.OneLine);
            var suffix = paths.Count > MaxListedPaths ? $" (+{paths.Count - MaxListedPaths} more)" : "";
            sb.AppendLine($"Unverified/edited files: {string.Join(", ", shown)}{suffix}");
        }

        if (declaredVerifyCommands is { Count: > 0 })
            sb.AppendLine($"Declared verification commands: {string.Join(", ", declaredVerifyCommands.Select(PromptBuilder.OneLine))}");

        AppendRecentToolOutcomes(sb, currentTurnSteps);

        return new AdvisorRequest(
            orgId,
            threadId,
            turnId,
            agentId,
            question,
            sb.ToString().TrimEnd(),
            AdvisorLimits.PurposeInterjection,
            PersonId: personId);
    }

    private static void AppendEditedPaths(StringBuilder sb, IReadOnlyList<TurnStepRecord> currentTurnSteps)
    {
        var paths = PreCompletionVerifier.CollectUnverifiedEditedFiles(currentTurnSteps);
        if (paths.Count == 0)
            return;
        var shown = paths.Take(MaxListedPaths).Select(PromptBuilder.OneLine);
        var suffix = paths.Count > MaxListedPaths ? $" (+{paths.Count - MaxListedPaths} more)" : "";
        sb.AppendLine($"Unverified/edited files: {string.Join(", ", shown)}{suffix}");
    }

    private static void AppendRecentToolOutcomes(StringBuilder sb, IReadOnlyList<TurnStepRecord> steps)
    {
        if (steps.Count == 0)
            return;

        sb.AppendLine("Recent tool steps (names and outcomes only):");
        foreach (var step in steps.OrderBy(s => s.Step).TakeLast(MaxRecentSteps))
        {
            if (step.Calls.Count == 0)
                continue;
            var callSummary = string.Join(", ", step.Calls.Select(c =>
            {
                var outcome = c.Outcome?.ToString() ?? c.State.ToString();
                return $"{PromptBuilder.OneLine(c.Tool)} ({outcome})";
            }));
            sb.AppendLine($"- step {step.Step}: {callSummary}");
        }
    }
}
