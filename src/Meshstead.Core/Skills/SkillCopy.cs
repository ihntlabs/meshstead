namespace Meshstead.Skills;

/// <summary>
/// Every sentence a skill tool answers with, word for word as the plan gives them, so the code and its tests share them. Each
/// refusal says what to do next. The numbers in them are <see cref="SkillLimits"/>' values, written out as the copy has them.
/// </summary>
public static class SkillCopy
{
    /// <summary>The name is no skill usable here (or none at all: the two are never told apart).</summary>
    public static string NotFound(string name) =>
        $"There is no skill named '{name}' here. The skills you can use are listed under \"Skills\"; to save a new one, call skill_manage with \"create\".";

    public static string Exists(string name) => $"A skill named '{name}' already exists here. Patch it instead.";

    public const string NameRule =
        "A skill name is 2 to 64 characters: a lower-case letter, then lower-case letters, digits or dashes. Send the call again with such a name.";

    public const string DescriptionRule = "A description is one line of up to 200 characters. Send the call again with a shorter one.";

    public const string BodyTooLong = "SKILL.md can be at most 100 KB. Move detail into a file under references/ with \"write_file\".";

    public const string NoteTooLong = "A note can be at most 8 KB. Keep only this conversation's specifics in it; the steps belong in \"body\".";

    public const string FilesTooLarge = "A skill's files can be at most 2 MB in all. Remove a file with \"remove_file\", or shorten one.";

    /// <summary>
    /// The name is held in this room by a skill the people here may not use (for a create, "not usable" and "does not exist" cannot
    /// give the same answer: names are unique per reach). Says no more than that the name can't be used.
    /// </summary>
    public static string NameUnusable(string name) => $"The name '{name}' can't be used here. Send the call again with another name.";

    public const string TooManyFiles = "A skill can have at most 50 files. Remove one with \"remove_file\", or put two into one.";

    /// <summary>Counts this agent's live skills of this one reach only: it never states another reach's count.</summary>
    public const string TooManySkills = "This agent already has 200 skills here. Delete one that is no longer needed, or patch an existing skill instead.";

    public const string PathRule =
        "A skill file's path starts with references/, scripts/ or templates/ and has no '..'. Send it again with a path such as references/notes.md.";

    public const string FileIsText = "A skill file is text. Send its content as text; a binary file can't be kept in a skill.";

    public const string FindNotFound =
        "\"find\" was not found in the skill. Read it with skill_view and copy the text exactly, or give \"body\" to replace all of it.";

    public static string FindMatchesMany(int places) => $"\"find\" matches {places} places; give more of the text around it.";

    /// <summary>A turn that read something narrower than its room (Ruling 1: except in the speaker's own private room).</summary>
    public const string ReadPrivate =
        "This turn read something that isn't this conversation's, so it can't save a skill here. Tell the person what you would have saved, and go on with the task.";

    public static string SharedElsewhere(string name) =>
        $"'{name}' is shared with other conversations; only a person can remove it there. Tell the person: they can remove it on the agent's Skills page.";

    public const string Action = "\"action\" is one of create, patch, write_file, remove_file, split, delete.";

    /// <summary><c>"{action}" needs {fields}.</c>, the missing fields joined with <c>, </c> and a final <c> and </c>.</summary>
    public static string Needs(string action, IReadOnlyList<string> fields) => $"\"{action}\" needs {Joined(fields)}.";

    /// <summary>A patch that changes nothing.</summary>
    public const string PatchNeeds = "\"patch\" needs body, find and replace, description or new_name.";

    public const string NotBoth = "Give \"find\" and \"replace\" to change one place, or \"body\" to replace all of it, not both.";

    public const string ReplaceNeedsFind = "\"replace\" needs \"find\": the text it replaces.";

    /// <summary>Only for a skill usable here; an unusable one is <see cref="NotFound"/>.</summary>
    public static string NoSuchFile(string name, string path) => $"'{name}' has no file '{path}'. skill_view without \"path\" lists its files.";

    /// <summary>A version check lost five times.</summary>
    public const string ChangedWhileSaving = "The skill changed while this was being saved. Read it again with skill_view and send the change again.";

    /// <summary>
    /// Ruling 25: a write from a turn that has read content from outside, which nobody approved. Since Ruling 32 the tool asks a
    /// person instead, so this is the store's backstop: no write path of today's reaches it unapproved.
    /// </summary>
    public const string ReadOutside =
        "This turn read content from outside (such as a web page), so it can't save or change a skill. Go on with the task; the person can ask for the skill in a new message.";

    // ---- the card of a save after outside content (Ruling 32): what it would do, then why it asks ----

    public static string CardCreate(string name, string description) => $"Save a new skill “{name}”, described as “{description}”.";

    public static string CardPatch(string name, string? newName, string? description) =>
        $"Change the skill “{name}”"
        + (newName is null ? "" : $", renaming it “{newName}”")
        + (description is null ? "" : $", with the description “{description}”")
        + ".";

    public static string CardWriteFile(string name, string path) => $"Add or replace the file “{path}” in the skill “{name}”.";

    public static string CardRemoveFile(string name, string path) => $"Remove the file “{path}” from the skill “{name}”.";

    public static string CardSplit(string name) => $"Split the skill “{name}” into its general steps and a note for this conversation.";

    public static string CardDelete(string name) => $"Delete the skill “{name}”.";

    /// <summary>The card's second line, after the one saying what the call would do.</summary>
    public const string CardWhy =
        "It asked for this after reading a web page or other outside content in this reply, so check the details below before you approve.";

    /// <summary>
    /// The model's text as a card shows it inside quotation marks: line breaks and other control characters become one space,
    /// invisible format characters (bidi, zero-width) are dropped, and it is cut to <paramref name="max"/> characters, the last
    /// of them <c>…</c>, never between the halves of a surrogate pair.
    /// </summary>
    public static string CardField(string text, int max)
    {
        var kept = new System.Text.StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var category = System.Text.Rune.GetUnicodeCategory(rune);
            if (category == System.Globalization.UnicodeCategory.Format) continue;
            kept.Append(category is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator ? " " : rune.ToString());
        }
        var line = string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..Meshstead.Tools.TextCuts.End(line, max - 1)] + "…";
    }

    /// <summary>The act routes' 409 (Ruling 30), when a skill of the name took it first.</summary>
    public const string NameTakenNow = "A skill of that name exists here now. Rename or delete it first.";

    /// <summary>Reviewer only: its write budget is spent.</summary>
    public const string EnoughChanges = "That is enough changes for one review. Stop now: answer without calling a tool.";

    /// <summary>Reviewer only: a tool it does not have.</summary>
    public static string NoSuchTool(string name) => $"There is no tool named '{name}'. You can use skill_view and skill_manage.";

    /// <summary>Reviewer only: one per citation that did not count, after the change's notice sentence.</summary>
    public static string NotAPersonsMessage(int number) =>
        $"Message #{number} is not a person's message here, so this change was saved as your own conclusion.";

    /// <summary>The notice sentence of a change (the in-turn part's summary, and <c>skill_manage</c>'s answer).</summary>
    public static string Notice(SkillChangeKind kind, string name) => kind switch
    {
        SkillChangeKind.Created or SkillChangeKind.Imported => $"Saved the skill {name}",
        SkillChangeKind.Forked => $"Saved this conversation's own version of the skill {name}",
        SkillChangeKind.Deleted => $"Removed the skill {name}",
        _ => $"Updated the skill {name}",
    };

    private static string Joined(IReadOnlyList<string> words) => words.Count switch
    {
        0 => "",
        1 => words[0],
        _ => string.Join(", ", words.Take(words.Count - 1)) + " and " + words[^1],
    };
}
