namespace Meshstead.Skills;

/// <summary>The limits on a skill and on the reviewer. Changing one is a decision for the owner, not a tidy-up.</summary>
public static class SkillLimits
{
    /// <summary>SKILL.md, in bytes of UTF-8.</summary>
    public const int MaxBodyBytes = 102_400;
    /// <summary>All of a skill's files together, in bytes of UTF-8.</summary>
    public const int MaxFilesBytes = 2_097_152;
    public const int MaxFiles = 50;
    /// <summary>Per (agent, reach).</summary>
    public const int MaxSkills = 200;
    public const int MaxNameChars = 64;
    public const int MinNameChars = 2;
    public const int MaxDescriptionChars = 200;
    public const int MaxPathChars = 200;
    /// <summary>The newest versions of a skill that are kept.</summary>
    public const int MaxVersions = 50;
    /// <summary>How long a skill removed by the agent, the reviewer or an Undo can be brought back.</summary>
    public const int DeletedDays = 30;
    /// <summary>Days of zero recorded uses after which an agent-concluded room skill may be pruned by the reviewer.</summary>
    public const int StalePruneDays = 30;

    /// <summary>How long a conversation must be quiet before the reviewer looks back over it.</summary>
    public static readonly TimeSpan ReviewQuiet = TimeSpan.FromMinutes(30);
    /// <summary>The reviewer looks at a conversation (for an agent) at most once in this long.</summary>
    public static readonly TimeSpan ReviewInterval = TimeSpan.FromHours(24);
    public const int ReviewModelCalls = 6;
    public const int ReviewWrites = 10;
}
