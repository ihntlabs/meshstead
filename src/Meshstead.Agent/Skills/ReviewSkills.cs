using Wolverine.Attributes;

namespace Meshstead.Skills;

/// <summary>
/// Look back over a conversation and improve the skills of the agent whose turn <paramref name="TurnId"/> ended, if it has been quiet. Sent
/// when a turn ends, for <see cref="SkillReviewSettings.Quiet"/> later; whether there is anything to do is decided when it arrives.
/// </summary>
[MessageIdentity("meshstead.skills.review.v1")]
public sealed record ReviewSkills(Guid ThreadId, Guid TurnId);

/// <summary>What a person may set of the reviewer. Its other limits are fixed (<see cref="SkillLimits"/>).</summary>
public sealed class SkillReviewSettings
{
    public const string Queue = "skills";

    /// <summary>How long a conversation must be quiet first (<c>Meshstead:Skills:ReviewQuietMinutes</c>).</summary>
    public TimeSpan Quiet { get; set; } = SkillLimits.ReviewQuiet;

    /// <summary>The longest one review may run: its model calls, each with headroom.</summary>
    public static TimeSpan ExecutionLimit(TimeSpan turnTimeout) => SkillLimits.ReviewModelCalls * (turnTimeout + TimeSpan.FromSeconds(30));
}
