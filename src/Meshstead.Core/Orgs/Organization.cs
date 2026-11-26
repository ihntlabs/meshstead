namespace Meshstead.Orgs;

public enum VisibilityPreset { Open, PrivateByDefault, Roommates }

/// <summary>Everyone sharing an install: the top level (a circle, a team). v1 serves one org per install.</summary>
public sealed class Organization
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public VisibilityPreset Preset { get; set; } = VisibilityPreset.Open;
    public List<TagRuleDoc> TagRules { get; set; } = [];

    /// <summary>Whether no agent reviews its conversations to improve its skills. Off (reviewing) unless an admin turns it off.</summary>
    public bool SkillReviewOff { get; set; }

    /// <summary>Whether no scheduled job runs. Off (jobs run) unless an admin turns it on; the tick, a run and "run now" all check it.</summary>
    public bool JobsPaused { get; set; }

    /// <summary>
    /// Whether workspace network is off: commands an agent runs in a workspace can't reach the internet. False (network on) unless an
    /// admin turns network off, so an org stored before the field has network.
    /// </summary>
    public bool WorkspaceNetworkOff { get; set; }

    /// <summary>
    /// Memory reach "Everyone here": an agent may use what anyone told it in any chat with anyone in the org, while its source exists.
    /// False ("Where it was said") unless an admin sets it, so an org stored before the field keeps the walls.
    /// </summary>
    public bool MemoryReachEveryone { get; set; }
}

public sealed class TagRuleDoc
{
    public string Tag { get; set; } = "";
    public List<Guid> VisibleOnlyTo { get; set; } = [];

    public TagRule ToRule() => new(Tag, VisibleOnlyTo.Select(id => new PersonId(id)).ToHashSet());
}
