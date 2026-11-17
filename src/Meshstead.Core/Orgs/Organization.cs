namespace Meshstead.Orgs;

public enum VisibilityPreset { Open, PrivateByDefault, Roommates }

/// <summary>Everyone sharing an install: the top level (a household, a team). v1 serves one org per install.</summary>
public sealed class Organization
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public VisibilityPreset Preset { get; set; } = VisibilityPreset.Open;
    public List<TagRuleDoc> TagRules { get; set; } = [];

    /// <summary>
    /// Whether a guest sees a file shared in a shared room from a workspace written while no guest was there
    /// (<c>TurnPartAdded.WrittenWithoutGuest</c>), such as one shared before they joined. Off unless an admin turns it on:
    /// the agent itself would not show that workspace to a guest.
    /// </summary>
    public bool GuestsSeeEarlierFiles { get; set; }

    /// <summary>Whether no agent reviews its conversations to improve its skills. Off (reviewing) unless an admin turns it off.</summary>
    public bool SkillReviewOff { get; set; }

    /// <summary>Whether no scheduled job runs. Off (jobs run) unless an admin turns it on; the tick, a run and "run now" all check it.</summary>
    public bool JobsPaused { get; set; }
}

public sealed class TagRuleDoc
{
    public string Tag { get; set; } = "";
    public List<Guid> VisibleOnlyTo { get; set; } = [];

    public TagRule ToRule() => new(Tag, VisibleOnlyTo.Select(id => new PersonId(id)).ToHashSet());
}
