namespace Meshstead.Orgs;

public enum VisibilityPreset { Open, PrivateByDefault, Roommates }

/// <summary>Everyone sharing an install: the top level (a household, a team). v1 serves one org per install.</summary>
public sealed class Organization
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public VisibilityPreset Preset { get; set; } = VisibilityPreset.Open;
    public List<TagRuleDoc> TagRules { get; set; } = [];
}

public sealed class TagRuleDoc
{
    public string Tag { get; set; } = "";
    public List<Guid> VisibleOnlyTo { get; set; } = [];

    public TagRule ToRule() => new(Tag, VisibleOnlyTo.Select(id => new PersonId(id)).ToHashSet());
}
