using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Meshstead.Devices;

namespace Meshstead.Subagents;

/// <summary>Configurable bounds for <c>delegate_task</c> subagent delegation.</summary>
public sealed class SubagentSettings
{
    public const int DefaultMaxDepth = 2;
    public const int MaxAllowedDepth = 5;
    public const int DefaultStepBudget = 25;
    public const int MaxAllowedStepBudget = 100;
    public const int DefaultMaxConcurrentPerTurn = 5;
    public const int DefaultMaxRateLimitRetries = 5;
    public const int DefaultMaxAutoResumes = 2;
    public const int DefaultMaxManualResumes = 5;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultSiblingCacheStaggerDelay = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan MaxSiblingCacheStaggerDelay = TimeSpan.FromSeconds(6);

    public int MaxDepth { get; set; } = DefaultMaxDepth;
    public int DefaultSteps { get; set; } = DefaultStepBudget;
    public int MaxSteps { get; set; } = MaxAllowedStepBudget;
    public int MaxConcurrentPerTurn { get; set; } = DefaultMaxConcurrentPerTurn;
    public int MaxRateLimitRetries { get; set; } = DefaultMaxRateLimitRetries;
    public int MaxAutoResumes { get; set; } = DefaultMaxAutoResumes;
    public int MaxManualResumes { get; set; } = DefaultMaxManualResumes;
    public TimeSpan Timeout { get; set; } = DefaultTimeout;
    public TimeSpan SiblingCacheStaggerDelay { get; set; } = DefaultSiblingCacheStaggerDelay;

    public string? Problem()
    {
        if (MaxDepth < 1 || MaxDepth > MaxAllowedDepth)
            return $"Meshstead:Subagents:MaxDepth is {MaxDepth}; it must be between 1 and {MaxAllowedDepth}.";
        if (DefaultSteps < 1 || MaxSteps < 1 || DefaultSteps > MaxSteps || MaxSteps > MaxAllowedStepBudget)
            return $"Meshstead:Subagents:DefaultSteps ({DefaultSteps}) and MaxSteps ({MaxSteps}) must be between 1 and {MaxAllowedStepBudget} with DefaultSteps <= MaxSteps.";
        if (MaxConcurrentPerTurn < 1)
            return $"Meshstead:Subagents:MaxConcurrentPerTurn is {MaxConcurrentPerTurn}; it must be at least 1.";
        if (Timeout <= TimeSpan.Zero)
            return $"Meshstead:Subagents:TimeoutSeconds is {Timeout.TotalSeconds:0.##}; it must be positive.";
        if (SiblingCacheStaggerDelay < TimeSpan.Zero)
            return $"Meshstead:Subagents:SiblingCacheStaggerMs is {SiblingCacheStaggerDelay.TotalMilliseconds:0.##}; it must be non-negative.";
        if (MaxRateLimitRetries < 0)
            return $"Meshstead:Subagents:MaxRateLimitRetries is {MaxRateLimitRetries}; it must be non-negative.";
        if (MaxAutoResumes < 0)
            return $"Meshstead:Subagents:MaxAutoResumes is {MaxAutoResumes}; it must be non-negative.";
        if (MaxManualResumes < 0)
            return $"Meshstead:Subagents:MaxManualResumes is {MaxManualResumes}; it must be non-negative.";
        return null;
    }
}

/// <summary>
/// Pure rules for subagent delegation: recursion depth guard, toolset intersection
/// (child cannot exceed parent toolset), and step budget clamping.
/// </summary>
public static class SubagentDelegationPolicy
{
    public const string DelegateTaskToolName = "delegate_task";
    public const string AskAdvisorToolName = "ask_advisor";
    public const string WithheldResult = "This result can't be used here: not everyone in this conversation may see it.";
    public const int MaxTaskChars = 16_000;
    public const int MaxContextChars = 16_000;
    public const int MaxResultChars = 32_000;

    /// <summary>
    /// Validates whether a caller at <paramref name="currentDepth"/> may spawn a child subagent.
    /// Root turns have depth 0; first-level children have depth 1.
    /// </summary>
    public static string? ValidateDepth(int currentDepth, int maxDepth)
    {
        var nextDepth = currentDepth + 1;
        return nextDepth > maxDepth
            ? $"Delegation depth limit reached (depth {currentDepth}/{maxDepth}). Complete the task directly instead of delegating further."
            : null;
    }

    /// <summary>
    /// Clamps a requested step budget into <c>[1, settings.MaxSteps]</c>, defaulting to <see cref="SubagentSettings.DefaultSteps"/>.
    /// Returns an error if the caller explicitly passed a non-positive number.
    /// </summary>
    public static (int Budget, string? Error) ResolveStepBudget(int? requested, SubagentSettings settings)
    {
        if (requested is null)
            return (Math.Clamp(settings.DefaultSteps, 1, settings.MaxSteps), null);
        if (requested.Value < 1)
            return (0, "\"max_steps\" must be at least 1.");
        return (Math.Clamp(requested.Value, 1, settings.MaxSteps), null);
    }

    /// <summary>
    /// Computes the child's allowed toolset as the strict intersection of the parent's toolset,
    /// the target agent's toolset, and any optional requested subset. A child can NEVER exceed
    /// the parent's toolset. At <paramref name="nextDepth"/> >= <paramref name="maxDepth"/>,
    /// <see cref="DelegateTaskToolName"/> is stripped so the child is not offered further delegation.
    /// At <paramref name="nextDepth"/> >= 1, <see cref="AskAdvisorToolName"/> is always stripped to prevent
    /// nested subagent advisor fan-out.
    /// </summary>
    public static IReadOnlyList<string> IntersectTools(
        IReadOnlyCollection<string> parentTools,
        IReadOnlyCollection<string> targetTools,
        IReadOnlyCollection<string>? requestedTools,
        int nextDepth,
        int maxDepth,
        Func<string, bool>? isToolAllowed = null)
    {
        var parentSet = parentTools.ToHashSet(StringComparer.Ordinal);
        var targetSet = targetTools.ToHashSet(StringComparer.Ordinal);
        HashSet<string>? requestedSet = requestedTools is null
            ? null
            : requestedTools.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToHashSet(StringComparer.Ordinal);

        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var tool in parentSet)
        {
            if (!targetSet.Contains(tool)) continue;
            if (requestedSet is not null && !requestedSet.Contains(tool)) continue;
            if (nextDepth >= maxDepth && string.Equals(tool, DelegateTaskToolName, StringComparison.Ordinal)) continue;
            if (nextDepth >= 1 && string.Equals(tool, AskAdvisorToolName, StringComparison.Ordinal)) continue;
            if (NodeAccess.IsDeviceToolName(tool)) continue;
            if (isToolAllowed is not null && !isToolAllowed(tool)) continue;
            result.Add(tool);
        }
        return [.. result];
    }

    /// <summary>
    /// Computes the deterministic SHA-256 group identifier for sibling subagents that share an identical
    /// prompt prefix: <c>(parentTurnId, targetAgentId, sorted allowedTools, contextSummary, modelTier)</c>.
    /// </summary>
    public static string ComputeSharedPrefixGroupId(
        Guid parentTurnId,
        string targetAgentId,
        IReadOnlyCollection<string> allowedTools,
        string? contextSummary,
        SubagentModelTier modelTier = SubagentModelTier.Primary)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendLengthPrefixed(hasher, parentTurnId.ToString("N"));
        AppendLengthPrefixed(hasher, targetAgentId);

        var sortedTools = allowedTools.Order(StringComparer.Ordinal).ToArray();
        Span<byte> countBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(countBuf, sortedTools.Length);
        hasher.AppendData(countBuf);
        foreach (var tool in sortedTools)
            AppendLengthPrefixed(hasher, tool);

        AppendLengthPrefixed(hasher, contextSummary ?? "");
        AppendLengthPrefixed(hasher, modelTier.ToString());
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    /// <summary>
    /// Computes the warm-up stagger delay for sibling <paramref name="siblingIndex"/> so sibling 0 can populate
    /// the provider's prompt cache before subsequent siblings execute their first step.
    /// Capped at <see cref="SubagentSettings.MaxSiblingCacheStaggerDelay"/> (6 seconds).
    /// </summary>
    public static TimeSpan ComputeStaggerDelay(int siblingIndex, SubagentSettings settings)
    {
        if (siblingIndex <= 0 || settings.SiblingCacheStaggerDelay <= TimeSpan.Zero)
            return TimeSpan.Zero;
        var scaled = settings.SiblingCacheStaggerDelay * Math.Min(siblingIndex, 4);
        return scaled <= SubagentSettings.MaxSiblingCacheStaggerDelay
            ? scaled
            : SubagentSettings.MaxSiblingCacheStaggerDelay;
    }

    private static void AppendLengthPrefixed(IncrementalHash hasher, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, bytes.Length);
        hasher.AppendData(lenBuf);
        hasher.AppendData(bytes);
    }
}
