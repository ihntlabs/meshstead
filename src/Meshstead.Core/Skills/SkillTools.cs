namespace Meshstead.Skills;

/// <summary>
/// The two skill tools as the model sees them: names, argument schemas and descriptions. No argument names a person, a room, a
/// reach or a connection: where a skill is written is the conversation's, never the call's.
/// </summary>
public static class SkillTools
{
    public const string View = "skill_view";
    public const string Manage = "skill_manage";

    public const string ViewSchema =
        """{"type":"object","properties":{"name":{"type":"string"},"path":{"type":"string","description":"A file of the skill, to read it instead."}},"required":["name"]}""";

    public const string ManageSchema =
        """{"type":"object","properties":{"action":{"type":"string","enum":["create","patch","write_file","remove_file","split","delete"]},"name":{"type":"string"},"description":{"type":"string","maxLength":200},"body":{"type":"string"},"find":{"type":"string"},"replace":{"type":"string"},"new_name":{"type":"string"},"path":{"type":"string"},"content":{"type":"string"},"note":{"type":"string"}},"required":["action","name"]}""";

    /// <summary><see cref="ManageSchema"/> as the reviewer is offered it: with the numbers of the people's messages a change follows.</summary>
    public static string ReviewManageSchema => ManageSchema.Replace("""},"required":["action","name"]}""",
        ""","evidence":{"type":"array","items":{"type":"integer"},"description":"The numbers (#n) of the people's messages this change follows. Leave it out when the change is your own reading of what worked."}},"required":["action","name"]}""",
        StringComparison.Ordinal);

    public const string ViewDescription =
        "Read one of your skills in full: its instructions, its note for this conversation and the names of its files. Give \"path\" to read one file instead. Only the skills listed under \"Skills\" exist here.";

    public const string ManageDescription =
        "Save or change one of your skills. \"create\" needs name, description (one line) and body. \"patch\" changes one: give find and replace to change one place, or body to replace all of it; description and new_name change those. \"write_file\" and \"remove_file\" take a path under references/, scripts/ or templates/, and a file's content is given here as text, never as a workspace path. \"split\" replaces the body with the general steps and keeps this conversation's specifics in note. \"delete\" removes it. Every change is shown to the people here with Undo.";
}
