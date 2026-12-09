namespace Meshstead.Skills;

/// <summary>
/// A read-only skill shipped in the image: reach <see cref="SkillReach.Library"/>, no owner, no versions, not patchable
/// (a patch forks a variant). Never stored as a document.
/// </summary>
public sealed record BundledSkill(string Name, string Description, string Body, IReadOnlyList<SkillFile> Files);

/// <summary>The skills that ship with the app. <see cref="SkillStore"/> reads them after every stored skill of the same name.</summary>
public interface IBundledSkills
{
    IReadOnlyList<BundledSkill> All { get; }
}

/// <summary>No skill ships yet. The host uses this until the bundled skills are wired in.</summary>
public sealed class NoBundledSkills : IBundledSkills
{
    public IReadOnlyList<BundledSkill> All => [];
}
