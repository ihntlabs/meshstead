namespace Meshstead.Agents;

/// <summary>
/// Why a provider was passed over for the next entry of an agent's chain. Stored as a number (<c>TurnProviderSwitched</c>, <c>TurnRecord</c>):
/// new members go at the end, and these numbers never change.
/// </summary>
public enum FallbackReason
{
    /// <summary>It stayed down or timed out after the retries allowed.</summary>
    NotAnswering,
    /// <summary>It said its usage limit was reached.</summary>
    UsageLimit,
    /// <summary>It refused the key (HTTP 401 or 403).</summary>
    KeyRefused,
    /// <summary>The model isn't available from it (HTTP 404).</summary>
    ModelMissing,
    /// <summary>It could not be used at all: gone, no key, or a kind that is not supported.</summary>
    Unusable,
    /// <summary>The turn requested high reasoning effort and escalated to a stronger model.</summary>
    HighEffort,
    /// <summary>The current model hit the doom-loop circuit-break threshold and escalated to a stronger model.</summary>
    DoomLoop,
    /// <summary>Edits remained unverified after a verification nudge or a verification command failed, so the turn escalated.</summary>
    VerificationFailed,
    /// <summary>The prompt still overflowed the current model's context window after compaction, so the turn escalated.</summary>
    ContextOverflow,
    /// <summary>The System-One decision classifier routed a complex task directly to a stronger fallback model.</summary>
    ClassifiedComplex,
    /// <summary>A person explicitly retried the turn with the agent's escalation model.</summary>
    ManualEscalation = 10,
    /// <summary>A hard spend cap paused paid models, so the turn switched to a free ($0) backup model.</summary>
    SpendCap = 11,
}

public static class FallbackReasons
{
    /// <summary>True when <paramref name="reason"/> is a turn-scoped capability/verification escalation rather than a provider health failure.</summary>
    public static bool IsEscalation(this FallbackReason reason) => reason is
        FallbackReason.HighEffort
        or FallbackReason.DoomLoop
        or FallbackReason.VerificationFailed
        or FallbackReason.ContextOverflow
        or FallbackReason.ClassifiedComplex
        or FallbackReason.ManualEscalation;

    /// <summary>True when <paramref name="reason"/> reflects friction or failure on the previous model (used for skill-review signals and handoff notes).</summary>
    public static bool IsFrictionEscalation(this FallbackReason reason) => reason is
        FallbackReason.DoomLoop
        or FallbackReason.VerificationFailed
        or FallbackReason.ContextOverflow;
}
