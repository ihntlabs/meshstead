using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Turns;

namespace Meshstead.Web;

/// <summary>Turn limits from configuration (<c>Meshstead:Turns:*</c> and <c>Meshstead:Approvals:ExpireHours</c>).</summary>
public static class TurnConfiguration
{
    /// <summary>
    /// Throws, naming the setting, when the limits cannot keep a tool call inside its turn's lease
    /// (<see cref="TurnSettings.LeaseProblem"/>): <c>Meshstead:Turns:TimeoutSeconds</c> must be at least 91 with the
    /// default tool start window, and <c>Meshstead:Turns:MaxSteps</c> at least 1; and when the approval lifetime cannot hold
    /// (<see cref="TurnSettings.ApprovalProblem"/>), naming <c>Meshstead:Approvals:ExpireHours</c>.
    /// </summary>
    public static void Validate(TurnSettings settings)
    {
        if (settings.LeaseProblem() is { } problem)
            throw new InvalidOperationException(settings.MaxSteps < 1
                ? $"Meshstead:Turns:MaxSteps is too small: {problem}"
                : $"Meshstead:Turns:TimeoutSeconds is too short: {problem}");
        if (settings.GuardProblem() is { } guard)
            throw new InvalidOperationException(guard);
        if (settings.ApprovalProblem() is { } approvals)
            throw new InvalidOperationException(approvals);
    }

    public const string ReviewQuietKey = "Meshstead:Skills:ReviewQuietMinutes";
    public const string LearnQuietKey = "Meshstead:Memory:LearnQuietMinutes";
    public const string LearnMaxWaitKey = "Meshstead:Memory:LearnMaxWaitMinutes";

    /// <summary>How long a conversation is quiet before its skills review: whole minutes from 1 to 1440 (a day); anything else stops startup.</summary>
    public static Meshstead.Skills.SkillReviewSettings ReadReviews(IConfiguration config)
    {
        if (config[ReviewQuietKey] is not { Length: > 0 } set) return new();
        return int.TryParse(set, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes) && minutes is >= 1 and <= 1440
            ? new() { Quiet = TimeSpan.FromMinutes(minutes) }
            : throw new InvalidOperationException($"{ReviewQuietKey} must be a whole number of minutes from 1 to 1440.");
    }

    /// <summary>How long a conversation is quiet before memory learning: whole minutes from 1 to 1440 (a day); anything else stops startup.</summary>
    public static Meshstead.Memories.MemoryLearningSettings ReadMemoryLearning(IConfiguration config)
    {
        var settings = new Meshstead.Memories.MemoryLearningSettings();
        if (Minutes(config, LearnQuietKey) is { } quiet) settings.Quiet = quiet;
        if (Minutes(config, LearnMaxWaitKey) is { } maxWait) settings.MaxWait = maxWait;
        return settings;
    }

    private static TimeSpan? Minutes(IConfiguration config, string key)
    {
        if (config[key] is not { Length: > 0 } set) return null;
        return int.TryParse(set, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes) && minutes is >= 1 and <= 1440
            ? TimeSpan.FromMinutes(minutes)
            : throw new InvalidOperationException($"{key} must be a whole number of minutes from 1 to 1440.");
    }

    public static SubagentSettings ReadSubagents(IConfiguration config)
    {
        var section = config.GetSection("Meshstead:Subagents");
        var defaults = new SubagentSettings();
        return new SubagentSettings
        {
            MaxDepth = section.GetValue("MaxDepth", defaults.MaxDepth),
            DefaultSteps = section.GetValue("DefaultSteps", defaults.DefaultSteps),
            MaxSteps = section.GetValue("MaxSteps", defaults.MaxSteps),
            MaxConcurrentPerTurn = section.GetValue("MaxConcurrentPerTurn", defaults.MaxConcurrentPerTurn),
            Timeout = TimeSpan.FromSeconds(section.GetValue("TimeoutSeconds", (int)SubagentSettings.DefaultTimeout.TotalSeconds)),
            SiblingCacheStaggerDelay = TimeSpan.FromMilliseconds(section.GetValue("SiblingCacheStaggerMs", (int)SubagentSettings.DefaultSiblingCacheStaggerDelay.TotalMilliseconds)),
        };
    }

    public static PromptCacheSettings ReadPromptCache(IConfiguration config)
    {
        var section = config.GetSection("Meshstead:PromptCache");
        var defaults = new PromptCacheSettings();
        return new PromptCacheSettings
        {
            InteractiveTtlSeconds = section.GetValue("InteractiveTtlSeconds", defaults.InteractiveTtlSeconds),
            ShortInteractiveTtlSeconds = section.GetValue("ShortInteractiveTtlSeconds", defaults.ShortInteractiveTtlSeconds),
            ExtendedTtlMinTokens = section.GetValue("ExtendedTtlMinTokens", defaults.ExtendedTtlMinTokens),
            BackgroundTtlSeconds = section.GetValue("BackgroundTtlSeconds", defaults.BackgroundTtlSeconds),
            EnableExtendedAnthropicTtl = section.GetValue("EnableExtendedAnthropicTtl", defaults.EnableExtendedAnthropicTtl),
        };
    }

    public static TurnSettings Read(IConfiguration config)
    {
        var turns = config.GetSection("Meshstead:Turns");
        var approvalHours = config.GetValue("Meshstead:Approvals:ExpireHours", TurnSettings.DefaultApprovalLifetime.TotalHours);
        // Too many hours to hold as a TimeSpan is refused in the setting's own words, not as an overflow.
        if (!(approvalHours < TimeSpan.MaxValue.TotalHours)) throw new InvalidOperationException(TurnSettings.ApprovalTooLong(approvalHours));
        var defaults = new TurnSettings();
        return new TurnSettings
        {
            Timeout = TimeSpan.FromSeconds(turns.GetValue("TimeoutSeconds", (int)TurnSettings.DefaultTimeout.TotalSeconds)),
            MaxSteps = turns.GetValue("MaxSteps", defaults.MaxSteps),
            MaxTurnDuration = TimeSpan.FromSeconds(turns.GetValue("MaxDurationSeconds", TurnSettings.DefaultMaxTurnDuration.TotalSeconds)),
            MaxTurnTokens = turns.GetValue("MaxTokens", defaults.MaxTurnTokens),
            DoomLoopNudgeThreshold = turns.GetValue("DoomLoopNudgeThreshold", defaults.DoomLoopNudgeThreshold),
            DoomLoopBreakThreshold = turns.GetValue("DoomLoopBreakThreshold", defaults.DoomLoopBreakThreshold),
            MaxAgentHops = turns.GetValue("MaxAgentHops", defaults.MaxAgentHops),
            MaxBoardCardAgentHops = turns.GetValue("MaxBoardCardAgentHops", defaults.MaxBoardCardAgentHops),
            // How long a tool call may wait for a person's approval before it lapses and is declined.
            ApprovalLifetime = TimeSpan.FromHours(approvalHours),
        };
    }
}

/// <summary>
/// Checks the turn limits when the host starts, so a timeout too short for a tool call stops startup with its message
/// instead of leaving calls that can outlive their turn. Commands that build the host without starting it (such as
/// codegen) are not blocked, as with <see cref="PublicUrlCheck"/>.
/// </summary>
public sealed class TurnSettingsCheck(TurnSettings settings, SubagentSettings subagents, PromptCacheSettings? promptCache = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        TurnConfiguration.Validate(settings);
        if (subagents.Problem() is { } subagentProblem)
            throw new InvalidOperationException(subagentProblem);
        if (promptCache?.Problem() is { } cacheProblem)
            throw new InvalidOperationException(cacheProblem);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
