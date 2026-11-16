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

    /// <summary>
    /// Whether a skill an agent learned in one member's private chats can be used in every member's conversations with that
    /// agent (never with a guest listening, never an imported skill, never its notes). Off unless an admin turns it on.
    /// </summary>
    public bool ShareMemberSkills { get; set; }

    /// <summary>Whether no agent reviews its conversations to improve its skills. Off (reviewing) unless an admin turns it off.</summary>
    public bool SkillReviewOff { get; set; }
}

public sealed class TagRuleDoc
{
    public string Tag { get; set; } = "";
    public List<Guid> VisibleOnlyTo { get; set; } = [];

    public TagRule ToRule() => new(Tag, VisibleOnlyTo.Select(id => new PersonId(id)).ToHashSet());
}
