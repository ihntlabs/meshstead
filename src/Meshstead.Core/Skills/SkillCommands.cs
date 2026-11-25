using System.Text;
using System.Text.Json;

namespace Meshstead.Skills;

/// <summary>
/// A skill tool's answer. <see cref="Ok"/> only when the skill was read, or changed (then <see cref="ChangeId"/> is the change);
/// otherwise <see cref="Text"/> is the <see cref="SkillCopy"/> sentence saying why and what to do next. <see cref="Tags"/> are
/// the tags of the skill read or written, for the result's visibility. <see cref="FromOutside"/>: a view of a skill that holds content
/// kept after outside content with no card (<see cref="Skill.FromOutside"/>), so the result marks the chat. <see cref="Version"/>: of a
/// view, the version read (null for a bundled skill).
/// </summary>
public sealed record SkillAnswer(bool Ok, string Text, IReadOnlyList<string> Tags, Guid? ChangeId = null, bool FromOutside = false, Guid? Version = null);

/// <summary>
/// What <c>skill_view</c> and <c>skill_manage</c> do with their arguments, for the tools and the reviewer alike. They read only
/// the properties in <see cref="SkillTools"/>' schemas and ignore every other (where a skill is written is the conversation's,
/// never the call's). Nothing is answered <c>Ok</c> without a read or a change, and no exception leaves them but cancellation.
/// </summary>
public static class SkillCommands
{
    /// <summary>
    /// The skill in full: <c># {name}</c>, its description, a blank line and its body; its note for this conversation when it has one;
    /// and its files, one <c>path (size)</c> line each. With <c>path</c>, that file's text alone. With <paramref name="withoutOutside"/> a
    /// skill that holds what was kept after outside content reads as not found.
    /// </summary>
    public static async Task<SkillAnswer> ViewAsync(SkillStore store, SkillUse use, string argumentsJson, CancellationToken ct, bool withoutOutside = false)
    {
        var args = Arguments.Parse(argumentsJson);
        var name = args?.Text("name") ?? "";
        try
        {
            if (await store.ViewAsync(use, name, ct) is not { } skill || (withoutOutside && skill.FromOutside)) return Refused(SkillCopy.NotFound(name));

            if (args?.Text("path") is { } path)
            {
                return skill.Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.Ordinal)) is { } file
                    ? new SkillAnswer(true, file.Text, skill.Tags, FromOutside: skill.FromOutside, Version: skill.Version)
                    : Refused(SkillCopy.NoSuchFile(skill.Name, path));
            }

            var text = new StringBuilder($"# {skill.Name}\n{skill.Description}\n\n{skill.Body}");
            if (skill.Note.Length > 0) text.Append($"\n\n## Note for this conversation\n{skill.Note}");
            if (skill.Files.Count > 0)
            {
                text.Append("\n\n## Files");
                foreach (var f in skill.Files) text.Append($"\n{f.Path} ({Encoding.UTF8.GetByteCount(f.Text)} bytes)");
            }
            return new SkillAnswer(true, text.ToString(), skill.Tags, FromOutside: skill.FromOutside, Version: skill.Version);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Refused(SkillCopy.NotFound(name));
        }
    }

    /// <summary>One <c>skill_manage</c> call: its action, checked for the arguments it needs, then the store's write.</summary>
    public static async Task<SkillAnswer> ManageAsync(SkillStore store, SkillWrite write, string argumentsJson, CancellationToken ct)
    {
        var args = Arguments.Parse(argumentsJson);
        var action = args?.Text("action");
        if (args is null || action is null || !Needed.TryGetValue(action, out var needed)) return Refused(SkillCopy.Action);

        var missing = needed.Where(f => args.Text(f) is null).ToList();
        if (missing.Count > 0) return Refused(SkillCopy.Needs(action, missing));
        string Given(string field) => args.Text(field)!;
        var name = Given("name");

        try
        {
            var outcome = action switch
            {
                "create" => await store.CreateAsync(write, name, Given("description"), Given("body"), ct),
                "patch" => await store.PatchAsync(write, name, args.Text("find"), args.Text("replace"), args.Text("body"),
                    args.Text("description"), args.Text("new_name"), ct),
                "write_file" => await store.WriteFileAsync(write, name, Given("path"), Given("content"), ct),
                "remove_file" => await store.RemoveFileAsync(write, name, Given("path"), ct),
                "split" => await store.SplitAsync(write, name, Given("body"), Given("note"), ct),
                _ => await store.DeleteAsync(write, name, ct),
            };
            return outcome.Result == SkillResult.Done
                ? new SkillAnswer(true, outcome.Message, outcome.Skill!.Tags, outcome.ChangeId)
                : Refused(outcome.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The store could not be written (not a lost race: those are answered by the store). Nothing was saved.
            return Refused(SkillCopy.ChangedWhileSaving);
        }
    }

    /// <summary>Whether a <c>skill_manage</c> call's action is <c>delete</c>, as the store reads it; false for arguments it can't read.</summary>
    public static bool IsDelete(string argumentsJson) => Arguments.Parse(argumentsJson)?.Text("action") == "delete";

    /// <summary>Whether a <c>skill_manage</c> call's action is <c>create</c>, as the store reads it.</summary>
    public static bool IsCreate(string argumentsJson) => Arguments.Parse(argumentsJson)?.Text("action") == "create";

    /// <summary>
    /// What the card of a <c>skill_manage</c> call made after outside content says (Ruling 32): one line built here saying what the
    /// call would do and how much there is to read, then <see cref="SkillCopy.CardWhy"/>. Null when the call's arguments won't do:
    /// no action it knows, a field the action needs missing, or any of the store's own argument checks (a name or new name that
    /// breaks the name rule, a description that is not one line of up to 200 characters, an illegal path, a patch that changes
    /// nothing or gives "find" and "body" together). Such a call asks nobody and fails with the store's sentence. The name,
    /// description and path are the model's text, so each goes through <see cref="SkillCopy.CardField"/>: none can make a line, or
    /// close a quotation, of its own. The body, a file's content, find, replace and a note are only measured here; the card
    /// shows them below.
    /// </summary>
    public static string? CardReason(string argumentsJson)
    {
        var args = Arguments.Parse(argumentsJson);
        var action = args?.Text("action");
        if (args is null || action is null || !Needed.TryGetValue(action, out var needed)) return null;
        if (needed.Any(f => args.Text(f) is null)) return null;

        string Given(string field) => args.Text(field)!;
        var name = Given("name");
        // The store's own argument checks, as each of its writes makes them (SkillStore.CreateAsync and the rest).
        var invalid = action switch
        {
            "create" => SkillStore.NameRefusal(name) ?? SkillStore.DescriptionRefusal(Given("description")),
            "patch" => SkillStore.NameRefusal(name) ?? SkillStore.PatchRefusal(args.Text("find"), args.Text("replace"), args.Text("body"),
                args.Text("description"), args.Text("new_name")),
            "write_file" or "remove_file" => SkillStore.NameRefusal(name) ?? SkillStore.PathRefusal(Given("path")),
            _ => SkillStore.NameRefusal(name),
        };
        if (invalid is not null) return null;

        string? Field(string field, int max) => args.Text(field) is { } text ? SkillCopy.CardField(text, max) : null;
        var shown = Field("name", SkillLimits.MaxNameChars)!;
        var what = action switch
        {
            "create" => SkillCopy.CardCreate(shown, Field("description", SkillLimits.MaxDescriptionChars)!, Given("body")),
            "patch" => SkillCopy.CardPatch(shown, Field("new_name", SkillLimits.MaxNameChars), Field("description", SkillLimits.MaxDescriptionChars),
                args.Text("body"), args.Text("find"), args.Text("replace")),
            "write_file" => SkillCopy.CardWriteFile(shown, Field("path", SkillLimits.MaxPathChars)!, Given("content")),
            "remove_file" => SkillCopy.CardRemoveFile(shown, Field("path", SkillLimits.MaxPathChars)!),
            "split" => SkillCopy.CardSplit(shown, Given("body"), Given("note")),
            _ => SkillCopy.CardDelete(shown),
        };
        return what + "\n" + SkillCopy.CardWhy;
    }

    // The arguments each action cannot do without, in the order the copy names them.
    private static readonly Dictionary<string, string[]> Needed = new(StringComparer.Ordinal)
    {
        ["create"] = ["name", "description", "body"],
        ["patch"] = ["name"],
        ["write_file"] = ["name", "path", "content"],
        ["remove_file"] = ["name", "path"],
        ["split"] = ["name", "body", "note"],
        ["delete"] = ["name"],
    };

    private static SkillAnswer Refused(string why) => new(false, why, []);

    // A call's arguments: a JSON object whose string properties are read by name. Anything else is no arguments.
    private sealed class Arguments(Dictionary<string, string> values)
    {
        public static Arguments? Parse(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String) values[p.Name] = p.Value.GetString()!;
                return new Arguments(values);
            }
            // Not JSON, a string that is not text (a lone surrogate, escaped or raw), or no arguments at all: never thrown out.
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return null;
            }
        }

        /// <summary>The string property <paramref name="name"/>, or null when it is absent or not a string.</summary>
        public string? Text(string name) => values.TryGetValue(name, out var v) ? v : null;
    }
}
