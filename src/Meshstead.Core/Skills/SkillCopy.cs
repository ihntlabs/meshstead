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
    public static readonly string TooManySkills =
        $"This agent already has {SkillLimits.MaxSkills} skills here. Delete one that is no longer needed, or patch an existing skill instead.";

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
    /// Ruling 25, kept by Ruling 32 as the store's defence in depth: a write from a turn that has read content from outside, which
    /// nobody approved. The tool asks a person first, so no write path of today's reaches it; a direct test pins it.
    /// </summary>
    public const string ReadOutside =
        "This turn read content from outside (such as a web page), so a skill change needs a person's approval first, and this one has none. Nothing was saved; go on with the task.";

    // ---- the card of a save after outside content (Ruling 32): what it would do and how much there is to read, then why it asks ----

    public static string CardCreate(string name, string description, string body) =>
        $"Save a new skill “{name}”, described as “{description}”, with steps of {Size(body)}, shown below.";

    /// <summary>
    /// A patch says each thing it changes: the name, the description, and all of the steps or one passage of them (how much is
    /// replaced, and with how much).
    /// </summary>
    public static string CardPatch(string name, string? newName, string? description, string? body, string? find, string? replace)
    {
        var parts = new List<string>();
        if (newName is not null) parts.Add($"rename it “{newName}”");
        if (description is not null) parts.Add($"change its description to “{description}”");
        if (body is not null) parts.Add($"replace all of its steps with steps of {Size(body)}, shown below");
        if (find is not null) parts.Add($"replace a passage of its steps ({Size(find)}) with new text ({Size(replace ?? "")}), both shown below");
        return $"Change the skill “{name}”: {Joined(parts)}.";
    }

    public static string CardWriteFile(string name, string path, string content) =>
        $"Add or replace the file “{path}” in the skill “{name}”, with content of {Size(content)}, shown below.";

    public static string CardRemoveFile(string name, string path) => $"Remove the file “{path}” from the skill “{name}”.";

    public static string CardSplit(string name, string body, string note) =>
        $"Split the skill “{name}” into general steps ({Size(body)}) and a note for this conversation ({Size(note)}), both shown below.";

    public static string CardDelete(string name) => $"Delete the skill “{name}”.";

    /// <summary>The card's second line, after the one saying what the call would do.</summary>
    public const string CardWhy =
        "It asked for this after reading a web page or other outside content in this reply, so check the details below before you approve.";

    /// <summary>
    /// How much there is to read: <c>4,812 characters, 38 lines</c>. Characters are Unicode scalar values; lines are what a line
    /// break (CR LF, CR or LF) separates, none for empty text. The web card counts the same way.
    /// </summary>
    public static string Size(string text)
    {
        var chars = text.EnumerateRunes().Count();
        var lines = text.Length == 0 ? 0 : text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\r', '\n').Length;
        static string N(int n, string one) =>
            n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " " + (n == 1 ? one : one + "s");
        return $"{N(chars, "character")}, {N(lines, "line")}";
    }

    /// <summary>
    /// The model's text as a card shows it inside quotation marks: line breaks and other control characters become one space,
    /// invisible format characters (bidi, zero-width) are dropped, every double quotation mark (straight, curly, ornamental, of any script)
    /// becomes <c>'</c> so the text can't close the card's quotation and go on in the card's own voice, and it is cut to
    /// <paramref name="max"/> characters, the last of them <c>…</c>, never between the halves of a surrogate pair.
    /// </summary>
    public static string CardField(string text, int max)
    {
        var kept = new System.Text.StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var category = System.Text.Rune.GetUnicodeCategory(rune);
            if (category == System.Globalization.UnicodeCategory.Format) continue;
            kept.Append(category is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.LineSeparator
                    or System.Globalization.UnicodeCategory.ParagraphSeparator ? " "
                : DoubleQuotes.Contains(rune.Value) ? "'"
                : rune.ToString());
        }
        var line = string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..Meshstead.Tools.TextCuts.End(line, max - 1)] + "…";
    }

    // Every character that reads as a double quotation mark, the card's own “ ” among them, compared as whole code points (some
    // are outside the BMP). One family per line.
    private static readonly HashSet<int> DoubleQuotes =
    [
        0x0022, 0xFF02, 0x201C, 0x201D, 0x201E, 0x201F, 0x2033, 0x2036, 0x301D, 0x301E, 0x301F, // marks and primes
        0x00AB, 0x00BB, 0x2039, 0x203A, // guillemets
        0x275D, 0x275E, // heavy ornaments
        0x02BA, 0x02EE, // modifier letters
        0x05F4, // Hebrew gershayim
        0x2E42, // double low-reversed-9
        0x1F676, 0x1F677, 0x1F678, // sans-serif ornaments, outside the BMP
    ];

    /// <summary>
    /// The act routes' 409 (Ruling 30), when a skill of the name took it first: the undo of a removal or a rename whose name another
    /// skill holds now, and the loser of two writes that made the name at once (an undo, or a share). A person reads it, and may not be
    /// able to rename or delete the other skill (the agent's own is an admin's), so it asks only for a fresh look.
    /// </summary>
    public const string NameTakenNow = "Another skill has this name now. Look at the skills again before going on.";

    /// <summary>
    /// The Share route's 409 when the agent's own skills are at <see cref="SkillLimits.MaxSkills"/> (a person's sentence: only an admin
    /// may delete one, so it says what has to happen, not who does it).
    /// </summary>
    public static readonly string TooManyShared =
        $"The agent already has {SkillLimits.MaxSkills} skills shared with every conversation, the most it can have. One of them has to be deleted before this one can be shared.";

    /// <summary>
    /// The Undo route's 409 when bringing a removed skill back would give its conversation one skill over the limit. Said in the
    /// passive, as <see cref="TooManyShared"/>: the skills that count may include some hidden from the reader by a tag rule.
    /// </summary>
    public static readonly string TooManyToBringBack =
        $"This conversation already has {SkillLimits.MaxSkills} skills, the most it can have. One of them has to be deleted before this one can come back.";

    /// <summary>
    /// The Share route's 409 when the agent's own skill of the name is one the person may not see (the tool path's
    /// <see cref="NameUnusable"/>, for a person): saying the name is taken tells nothing that a share onto it would not.
    /// </summary>
    public const string SharedNameHidden =
        "A skill of this name is already shared with every conversation, and it isn't one you can see. Rename yours before sharing it.";

    /// <summary>The Share route's 409 when the skill is no longer at the version the person looked at.</summary>
    public const string ChangedSinceShown = "This skill changed since you looked at it. Look again before sharing.";

    // ---- the Edit route's (a person's sentences: the tools' say "Send the call again") ----

    /// <summary>The 409 when the skill is no longer at the version the person opened.</summary>
    public const string ChangedSinceOpened = "This skill changed since you opened it. Look again before saving.";

    public const string EditDescription = "A description is one line of up to 200 characters.";

    public const string EditBody = "The steps can't be empty, and can be at most 100 KB.";

    public const string EditNote = "A note can be at most 8 KB, and only a room's skill has one.";

    public const string EditFiles = "A skill's files can be at most 2 MB in all, and only the files it has can be changed.";

    /// <summary>
    /// The Undo route's 409 when the version before the change is no longer kept (only the newest <see cref="SkillLimits.MaxVersions"/>
    /// are). Not in the plan's copy list: written for this task, for the owner to read.
    /// </summary>
    public const string VersionNotKept = "The version before this change is no longer kept, so the change can't be undone.";

    /// <summary>Reviewer only: its write budget is spent.</summary>
    public const string EnoughChanges = "That is enough changes for one review. Stop now: answer without calling a tool.";

    /// <summary>Reviewer only: a change to a skill it has not read in this review.</summary>
    public static string ReadFirst(string name) => $"Read '{name}' with skill_view before changing it.";

    /// <summary>Reviewer only: a delete after the conversation read outside content, which a turn would ask a person about.</summary>
    public const string NoDeleteAfterOutside =
        "This conversation has read outside content, so a review can't remove a skill. Leave it, or patch it.";

    /// <summary>A file or a split that would leave the skill as it is: no version is written.</summary>
    public const string ChangesNothing = "The skill holds exactly that already, so nothing was changed.";

    /// <summary>Reviewer only: a call that holds one of the secrets the server keeps.</summary>
    public const string HoldsSecret = "That holds a key the server keeps, so nothing was saved. Leave it out.";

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
