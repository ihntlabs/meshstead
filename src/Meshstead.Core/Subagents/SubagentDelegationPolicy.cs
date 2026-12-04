namespace Meshstead.Subagents;

/// <summary>Configurable bounds for <c>delegate_task</c> subagent delegation.</summary>
public sealed class SubagentSettings
{
    public const int DefaultMaxDepth = 2;
    public const int MaxAllowedDepth = 5;
    public const int DefaultStepBudget = 25;
    public const int MaxAllowedStepBudget = 100;
    public const int DefaultMaxConcurrentPerTurn = 5;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    public int MaxDepth { get; set; } = DefaultMaxDepth;
    public int DefaultSteps { get; set; } = DefaultStepBudget;
    public int MaxSteps { get; set; } = MaxAllowedStepBudget;
    public int MaxConcurrentPerTurn { get; set; } = DefaultMaxConcurrentPerTurn;
    public TimeSpan Timeout { get; set; } = DefaultTimeout;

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
            if (isToolAllowed is not null && !isToolAllowed(tool)) continue;
            result.Add(tool);
        }
        return [.. result];
    }
}
