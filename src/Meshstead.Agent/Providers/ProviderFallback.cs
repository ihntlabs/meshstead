using System.ClientModel;
using Meshstead.Agents;

namespace Meshstead.Providers;

/// <summary>Whether a failed provider call moves an agent to the next entry of its chain, and why.</summary>
public static class ProviderFallback
{
    /// <summary>
    /// The reason to move on after <paramref name="e"/>, or null to fail as the turn does today (a bad request, or a conversation that
    /// is too long for the provider, which a backup would most likely fail the same way; or a prompt that was never sent, which is not
    /// the provider's failure). Out of credit (402) is read as its usage limit. The caller asks only once the retries it allows are spent.
    /// </summary>
    public static FallbackReason? ReasonFor(Exception e, bool timedOut)
    {
        if (e is ProviderException { NotSent: true }) return null;
        if (timedOut) return FallbackReason.NotAnswering;
        if (e is ProviderException { UsageLimit: true }) return FallbackReason.UsageLimit;
        switch (ErrorDecisions.Decide(e))
        {
            case ErrorDecision.Compress: return null;
            case ErrorDecision.Retry: return FallbackReason.NotAnswering;
        }
        var status = e switch
        {
            ProviderException p => p.Status,
            ClientResultException { Status: > 0 } c => c.Status,
            _ => (int?)null,
        };
        return status switch
        {
            401 or 403 => FallbackReason.KeyRefused,
            402 => FallbackReason.UsageLimit,
            404 => FallbackReason.ModelMissing,
            _ => null,
        };
    }
}

/// <summary>The entry of an agent's chain to answer with, and the entry it passed over to get there.</summary>
/// <param name="Entry">The index into <see cref="AgentDefinition.Chain"/>.</param>
/// <param name="PassedOver">The first skipped entry passed over (the switch's "from"), or null when none was.</param>
/// <param name="SkippedBecause">Why that entry is being skipped.</param>
public readonly record struct ChainPick(int Entry, int? PassedOver, FallbackReason? SkippedBecause);

public static class ProviderChain
{
    /// <summary>
    /// The first entry from <paramref name="from"/> on that is not being skipped (from the top when <paramref name="from"/> is past
    /// the chain). When every entry from there on is skipped, <paramref name="from"/> itself: something has to be tried.
    /// </summary>
    public static ChainPick Pick(AgentDefinition agent, int from, ProviderSkips skips)
    {
        var chain = agent.Chain;
        if (from >= chain.Count) from = 0;
        int? passed = null;
        FallbackReason? because = null;
        for (var i = from; i < chain.Count; i++)
        {
            if (skips.Skipped(chain[i].Provider, chain[i].Model) is not { } reason) return new ChainPick(i, passed, because);
            if (passed is null) { passed = i; because = reason; }
        }
        return new ChainPick(from, null, null);
    }

    /// <summary>
    /// Returns the next non-skipped entry index strictly after <paramref name="fromEntry"/>, or null when no backup remains.
    /// </summary>
    public static int? PickNextAvailable(AgentDefinition agent, int fromEntry, ProviderSkips skips)
    {
        if (fromEntry + 1 >= agent.Chain.Count) return null;
        return Pick(agent, fromEntry + 1, skips).Entry;
    }
}

/// <summary>The quiet line on a reply that a backup answered.</summary>
public static class FallbackLine
{
    /// <summary>
    /// "Answered with deepseek-flash: gpt-6-luna hit its usage limit." or "Escalated to sonnet from local: verification check failed."
    /// Names the models, or the providers when both entries have the same model id.
    /// </summary>
    public static string For(ProviderChoice answering, ProviderChoice firstFailed, FallbackReason reason)
    {
        var sameModel = string.Equals(answering.Model, firstFailed.Model, StringComparison.Ordinal);
        var (with, failed) = sameModel ? (answering.Provider, firstFailed.Provider) : (answering.Model, firstFailed.Model);
        if (reason.IsEscalation())
        {
            var escalationWhy = reason switch
            {
                FallbackReason.HighEffort => "high reasoning effort requested",
                FallbackReason.DoomLoop => "repeated tool-call loop detected",
                FallbackReason.VerificationFailed => "verification check failed",
                FallbackReason.ContextOverflow => "prompt exceeded context window",
                FallbackReason.ClassifiedComplex => "classified as complex task",
                FallbackReason.ManualEscalation => "retried with stronger model",
                _ => "escalated",
            };
            return $"Escalated to {with} from {failed}: {escalationWhy}.";
        }
        var why = reason switch
        {
            FallbackReason.UsageLimit => "hit its usage limit",
            FallbackReason.KeyRefused => "refused its key",
            FallbackReason.ModelMissing => "isn't available",
            FallbackReason.Unusable => "can't be used",
            FallbackReason.SpendCap => "hit a spend cap",
            _ => "isn't answering",
        };
        return $"Answered with {with}: {failed} {why}.";
    }
}
