using System.Globalization;
using System.Text.Json;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Turns;

/// <summary>What action <see cref="DoomLoopDetector"/> recommends for the next model call.</summary>
public enum DoomLoopAction { None, Nudge, CircuitBreak }

/// <summary>The pattern of repetition detected across consecutive steps of a turn.</summary>
public enum DoomLoopKind { IdenticalCalls, AlternatingCalls, RepeatedFailures }

/// <summary>Result of inspecting a turn's recent tool-call steps for a doom loop.</summary>
public sealed record DoomLoopVerdict(
    DoomLoopAction Action,
    DoomLoopKind? Kind,
    int Streak,
    string ToolName,
    string Message,
    string FailureReason)
{
    public static readonly DoomLoopVerdict None = new(DoomLoopAction.None, null, 0, "", "", "");
}

/// <summary>
/// Detects repeated identical, alternating (ping-pong), or consecutive failing tool-call loops within a single turn
/// from its persisted <see cref="TurnStepRecord"/>s so the harness can inject a clean nudge or trip a circuit breaker.
/// </summary>
public static class DoomLoopDetector
{
    public static DoomLoopVerdict Detect(
        IReadOnlyList<TurnStepRecord> turnSteps,
        int nudgeThreshold = TurnSettings.DefaultDoomLoopNudgeThreshold,
        int breakThreshold = TurnSettings.DefaultDoomLoopBreakThreshold)
    {
        if (turnSteps.Count == 0 || (nudgeThreshold <= 0 && breakThreshold <= 0))
            return DoomLoopVerdict.None;

        var completed = turnSteps
            .Where(s => s.Calls.Count > 0 && s.Calls.All(c => c.State == StepCallState.Done))
            .OrderBy(s => s.Step)
            .ToList();
        if (completed.Count < 2)
            return DoomLoopVerdict.None;

        var signatures = completed.Select(StepSignature).ToList();

        // 1. Consecutive identical tool calls (same tools + canonicalized arguments).
        var identicalStreak = 1;
        var latestSig = signatures[^1];
        for (var i = signatures.Count - 2; i >= 0; i--)
        {
            if (!string.Equals(signatures[i], latestSig, StringComparison.Ordinal)) break;
            identicalStreak++;
        }

        // 2. Period-2 alternating ping-pong loop (A -> B -> A -> B).
        var alternatingStreak = 0;
        if (signatures.Count >= 4 && !string.Equals(signatures[^1], signatures[^2], StringComparison.Ordinal))
        {
            var a = signatures[^2];
            var b = signatures[^1];
            alternatingStreak = 2;
            for (var i = signatures.Count - 3; i >= 0; i--)
            {
                var expected = ((signatures.Count - 1 - i) % 2 == 0) ? b : a;
                if (!string.Equals(signatures[i], expected, StringComparison.Ordinal)) break;
                alternatingStreak++;
            }
            if (alternatingStreak < 4) alternatingStreak = 0;
        }

        // 3. Consecutive failing/refused steps involving the same tool(s) even if arguments vary slightly.
        var failureStreak = 0;
        if (AllFailedOrRefused(completed[^1]))
        {
            failureStreak = 1;
            var prevTools = ToolSet(completed[^1]);
            for (var i = completed.Count - 2; i >= 0; i--)
            {
                if (!AllFailedOrRefused(completed[i])) break;
                var curTools = ToolSet(completed[i]);
                if (!curTools.Overlaps(prevTools)) break;
                failureStreak++;
                prevTools.IntersectWith(curTools);
                if (prevTools.Count == 0) break;
            }
            if (failureStreak < 2) failureStreak = 0;
        }

        var bestKind = DoomLoopKind.IdenticalCalls;
        var bestStreak = identicalStreak;
        if (failureStreak > bestStreak)
        {
            bestKind = DoomLoopKind.RepeatedFailures;
            bestStreak = failureStreak;
        }
        if (alternatingStreak > bestStreak)
        {
            bestKind = DoomLoopKind.AlternatingCalls;
            bestStreak = alternatingStreak;
        }

        var toolLabel = FormatTools(completed[^1]);
        var detail = bestKind switch
        {
            DoomLoopKind.IdenticalCalls => $"identical calls to {toolLabel}",
            DoomLoopKind.AlternatingCalls => $"an alternating call loop ({FormatTools(completed[^2])} / {toolLabel})",
            DoomLoopKind.RepeatedFailures => $"failing calls to {toolLabel}",
            _ => $"calls to {toolLabel}",
        };

        var streakText = bestStreak.ToString(CultureInfo.InvariantCulture);
        if (breakThreshold > 0 && bestStreak >= breakThreshold)
        {
            var msg = $"## Doom-loop circuit breaker triggered\nYou have repeated {detail} across {streakText} consecutive steps without making progress. " +
                "Tool calls are disabled for this final step. Answer the user now with what you found, what failed, and what is needed next.";
            var reason = $"doom loop: repeated {detail} ({streakText} consecutive steps)";
            return new DoomLoopVerdict(DoomLoopAction.CircuitBreak, bestKind, bestStreak, toolLabel, msg, reason);
        }

        if (nudgeThreshold > 0 && bestStreak >= nudgeThreshold)
        {
            var msg = $"## Notice: Repeated tool calls detected\nYou have repeated {detail} across {streakText} consecutive steps without making progress. " +
                $"Do not repeat {toolLabel} the same way again—inspect why it failed or returned the same result, try a different approach, or explain the blocker to the user.";
            return new DoomLoopVerdict(DoomLoopAction.Nudge, bestKind, bestStreak, toolLabel, msg, "");
        }

        return DoomLoopVerdict.None;
    }

    private static bool AllFailedOrRefused(TurnStepRecord step) =>
        step.Calls.Count > 0 && step.Calls.All(c => c.Outcome is ToolOutcome.Failed or ToolOutcome.Refused);

    private static HashSet<string> ToolSet(TurnStepRecord step) =>
        step.Calls.Select(c => c.Tool).ToHashSet(StringComparer.Ordinal);

    private static string FormatTools(TurnStepRecord step) =>
        string.Join(", ", step.Calls.Select(c => c.Tool).Distinct(StringComparer.Ordinal));

    private static string StepSignature(TurnStepRecord step) =>
        string.Join("|", step.Calls.Select(c => $"{c.Tool}:{CanonicalJson(c.ArgumentsJson)}"));

    internal static string CanonicalJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "{}";
        try
        {
            using var doc = JsonDocument.Parse(json);
            return CanonicalElement(doc.RootElement);
        }
        catch (JsonException)
        {
            return json.Trim();
        }
    }

    private static string CanonicalElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", el.EnumerateObject()
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => $"{JsonSerializer.Serialize(p.Name)}:{CanonicalElement(p.Value)}")) + "}",
        JsonValueKind.Array => "[" + string.Join(",", el.EnumerateArray().Select(CanonicalElement)) + "]",
        _ => el.GetRawText(),
    };
}
