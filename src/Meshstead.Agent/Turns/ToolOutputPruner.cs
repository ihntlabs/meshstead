using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>Result of zero-LLM old-tool-output pruning on a sequence of woven steps.</summary>
public sealed record ToolPruneResult(IReadOnlyList<TurnStepRecord> Steps, int PrunedCalls, int SavedChars);

/// <summary>
/// Zero-LLM context pruning: replaces stale tool outputs in older steps with a compact placeholder while leaving
/// the newest <c>keepRecentSteps</c> steps, tool-call arguments, reasoning, and withheld markers untouched.
/// Never mutates the caller's <see cref="TurnStepRecord"/> instances.
/// </summary>
public static class ToolOutputPruner
{
    public const string ClearedOutput = "[Old tool output cleared to save context space]";

    /// <summary>
    /// Prunes completed, non-withheld tool outputs from all steps older than the newest
    /// <paramref name="keepRecentSteps"/> steps whose output is at least <paramref name="minOutputChars"/> characters.
    /// </summary>
    public static ToolPruneResult Prune(
        IReadOnlyList<TurnStepRecord> steps,
        int keepRecentSteps = 4,
        int minOutputChars = 400)
    {
        if (steps.Count == 0) return new ToolPruneResult(steps, 0, 0);

        var keep = Math.Max(0, keepRecentSteps);
        if (steps.Count <= keep) return new ToolPruneResult(steps, 0, 0);

        var cutoff = steps.Count - keep;
        var minChars = Math.Max(ClearedOutput.Length + 1, minOutputChars);
        var result = new List<TurnStepRecord>(steps.Count);
        var prunedCalls = 0;
        var savedChars = 0;

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (i >= cutoff || !HasPrunableCall(step, minChars))
            {
                result.Add(step);
                continue;
            }

            var calls = new List<StepCall>(step.Calls.Count);
            foreach (var c in step.Calls)
            {
                if (!IsPrunable(c, minChars))
                {
                    calls.Add(c);
                    continue;
                }

                prunedCalls++;
                savedChars += Math.Max(0, c.Content!.Length - ClearedOutput.Length);
                calls.Add(new StepCall
                {
                    CallId = c.CallId,
                    Tool = c.Tool,
                    ArgumentsJson = c.ArgumentsJson,
                    State = c.State,
                    Outcome = c.Outcome,
                    Content = ClearedOutput,
                    Scope = c.Scope,
                    Truncated = false,
                    Withheld = c.Withheld,
                    ApprovedBy = c.ApprovedBy,
                    ApprovedMode = c.ApprovedMode,
                });
            }

            result.Add(new TurnStepRecord
            {
                Id = step.Id,
                ThreadId = step.ThreadId,
                TurnId = step.TurnId,
                Step = step.Step,
                Agent = step.Agent,
                InReplyTo = step.InReplyTo,
                Text = step.Text,
                Reasoning = step.Reasoning,
                ReasoningItems = step.ReasoningItems,
                ReasoningSource = step.ReasoningSource,
                Provider = step.Provider,
                Version = step.Version,
                Calls = calls,
            });
        }

        return prunedCalls == 0
            ? new ToolPruneResult(steps, 0, 0)
            : new ToolPruneResult(result, prunedCalls, savedChars);
    }

    private static bool HasPrunableCall(TurnStepRecord step, int minChars) =>
        step.Calls.Any(c => IsPrunable(c, minChars));

    private static bool IsPrunable(StepCall call, int minChars) =>
        call is { State: StepCallState.Done, Withheld: false, Content: { } content }
        && content.Length >= minChars
        && !string.Equals(content, ClearedOutput, StringComparison.Ordinal);
}
