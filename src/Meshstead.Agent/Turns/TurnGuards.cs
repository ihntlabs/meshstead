using System.Globalization;
using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>Which configurable turn guard tripped.</summary>
public enum TurnGuardKind { Step, Duration, TokenBudget }

/// <summary>Outcome of evaluating configurable step, wall-clock duration, and token-budget guards.</summary>
public sealed record TurnGuardHit(TurnGuardKind Kind, string SystemNote, string FailureReason, string UserMessage);

/// <summary>
/// Evaluates configurable per-turn safety guards: step cap (<see cref="TurnSettings.MaxSteps"/>),
/// wall-clock duration (<see cref="TurnSettings.MaxTurnDuration"/>), and cumulative token budget
/// (<see cref="TurnSettings.MaxTurnTokens"/>).
/// </summary>
public static class TurnGuards
{
    public const string StepLimitNote = "You have used all your tool steps for this message. Answer now with what you have.";
    public const string TimeLimitNote = "You have reached the wall-clock time limit for this message. Answer now with what you have.";
    public const string TokenLimitNote = "You have reached the token budget for this message. Answer now with what you have.";

    public static TurnGuardHit? Check(
        TurnRecord record,
        int step,
        TurnSettings settings,
        DateTimeOffset now,
        string agentDisplayName)
    {
        if (step > settings.MaxSteps)
        {
            return new TurnGuardHit(
                TurnGuardKind.Step,
                StepLimitNote,
                $"step limit: no answer after {settings.MaxSteps} tool steps",
                TurnNotices.StepLimitMessage(agentDisplayName, settings.MaxSteps));
        }

        if (settings.MaxTurnDuration > TimeSpan.Zero && record.StartedAt is { } started)
        {
            var elapsed = now - started;
            if (elapsed >= settings.MaxTurnDuration)
            {
                return new TurnGuardHit(
                    TurnGuardKind.Duration,
                    TimeLimitNote,
                    string.Create(CultureInfo.InvariantCulture,
                        $"time limit: no answer after {Math.Max(0, elapsed.TotalSeconds):0.#}s (limit {settings.MaxTurnDuration.TotalSeconds:0.#}s)"),
                    TurnNotices.TimeLimitMessage(agentDisplayName, settings.MaxTurnDuration));
            }
        }

        if (settings.MaxTurnTokens > 0)
        {
            var spent = record.InputTokens + record.OutputTokens;
            if (spent >= settings.MaxTurnTokens)
            {
                return new TurnGuardHit(
                    TurnGuardKind.TokenBudget,
                    TokenLimitNote,
                    string.Create(CultureInfo.InvariantCulture,
                        $"token budget: no answer after {spent} tokens (limit {settings.MaxTurnTokens})"),
                    TurnNotices.TokenLimitMessage(agentDisplayName, settings.MaxTurnTokens));
            }
        }

        return null;
    }
}
