namespace Meshstead.Skills;

/// <summary>
/// The two skill tools as the model sees them: names, argument schemas and descriptions. No argument names a person, a room, a
/// reach or a connection: where a skill is written is the conversation's, never the call's.
/// </summary>
public static class SkillTools
{
    public const string View = "skill_view";
    public const string Manage = "skill_manage";
    public const string RunScript = "skill_run_script";

    public const string ViewSchema =
        """{"type":"object","properties":{"name":{"type":"string"},"path":{"type":"string","description":"A file of the skill, to read it instead."}},"required":["name"]}""";

    public const string ManageSchema =
        """{"type":"object","properties":{"action":{"type":"string","enum":["create","patch","write_file","remove_file","delete"]},"name":{"type":"string"},"description":{"type":"string","maxLength":200},"body":{"type":"string"},"find":{"type":"string"},"replace":{"type":"string"},"new_name":{"type":"string"},"path":{"type":"string"},"content":{"type":"string"}},"required":["action","name"]}""";

    /// <summary><see cref="ManageSchema"/> as the reviewer is offered it: with the numbers of the people's messages a change follows.</summary>
    public static string ReviewManageSchema => ManageSchema.Replace("""},"required":["action","name"]}""",
        ""","evidence":{"type":"array","items":{"type":"integer"},"description":"The numbers (#n) of the people's messages this change follows. Leave it out when the change is your own reading of what worked."}},"required":["action","name"]}""",
        StringComparison.Ordinal);

    public const string ViewDescription =
        "Read one of your skills in full: its instructions and the names of its files. Give \"path\" to read one file instead. Only the skills listed under \"Skills\" exist here.";

    public const string ManageDescription =
        "Save or change one of your skills. \"create\" needs name, description (one line) and body. \"patch\" changes one: give find and replace to change one place, or body to replace all of it; description and new_name change those. \"write_file\" and \"remove_file\" take a path under references/, scripts/ or templates/, and a file's content is given here as text, never as a workspace path. \"delete\" removes it. Every change is shown to the people here with Undo.";

    public const string RunScriptSchema =
        """{"type":"object","properties":{"skill":{"type":"string","description":"Name of a skill usable in this conversation."},"path":{"type":"string","description":"Relative path of a script file under scripts/ (e.g. scripts/check.py)."},"args":{"type":"array","items":{"type":"string"},"description":"Optional positional arguments passed safely to the script."},"timeout_seconds":{"type":"integer","minimum":1,"description":"How long it may run. Leave it out for the longest allowed."},"secrets":{"type":"array","items":{"type":"string"},"description":"Optional names of saved secrets (from this turn's prompt) whose env vars should be injected for this run only."}},"required":["skill","path"]}""";

    public const string RunScriptDescription =
        "Runs a helper script bundled under scripts/ inside one of your skills (.py, .sh, .bash, .js, .mjs, or .cjs) directly in this conversation's workspace sandbox, with optional positional arguments, timeout, and saved secrets. Uses the same workspace isolation, egress controls, Network line, and undo checkpoint as execute_code.";
}
