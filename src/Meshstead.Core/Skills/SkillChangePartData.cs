using System.Text.Json;

namespace Meshstead.Skills;

/// <summary>
/// The data of a skill-change part (<see cref="Meshstead.Rooms.TurnPartKinds.SkillChange"/>, version 1): the in-turn notice that
/// <c>skill_manage</c> changed a skill. <see cref="ChangeId"/> is the version it wrote, <see cref="SkillId"/> the skill, and
/// <see cref="Action"/> one of <see cref="Saved"/>, <see cref="Forked"/>, <see cref="Removed"/> or <see cref="Updated"/>. It names
/// the skill and nothing of its content. Version 1, once shipped, is never edited.
/// </summary>
public sealed record SkillChangePartData(Guid ChangeId, Guid SkillId, string Name, string Action)
{
    public const string Saved = "saved";
    public const string Forked = "forked";
    public const string Removed = "removed";
    public const string Updated = "updated";

    private static readonly string[] Actions = [Saved, Forked, Removed, Updated];

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    /// <summary>The part's data for the change <paramref name="version"/> made.</summary>
    public static SkillChangePartData Of(SkillVersion version) => new(version.Id, version.SkillId, version.Name, ActionOf(version.Kind));

    /// <summary>The notice sentence a reader that does not know the kind draws (the part's summary).</summary>
    public static string Summary(SkillChangeKind kind, string name) => SkillCopy.Notice(kind, name);

    /// <summary>The word for what a change did, in the notice's terms: created and imported save, a delete removes, the rest update.</summary>
    public static string ActionOf(SkillChangeKind kind) => kind switch
    {
        SkillChangeKind.Created or SkillChangeKind.Imported => Saved,
        SkillChangeKind.Forked => Forked,
        SkillChangeKind.Deleted => Removed,
        _ => Updated,
    };

    /// <summary>The part's <c>DataJson</c>: camelCase.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>
    /// Reads a part's <c>DataJson</c>. Null for anything that is not a well-formed version 1 skill-change part (text that is not
    /// JSON, a missing field, an empty id, a name the write path could not have stored, an action that is not one of the four).
    /// It never throws.
    /// </summary>
    public static SkillChangePartData? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var data = JsonSerializer.Deserialize<SkillChangePartData>(json, Options);
            return data is not null && data.ChangeId != Guid.Empty && data.SkillId != Guid.Empty && SkillStore.LegalName(data.Name)
                   && Actions.Contains(data.Action, StringComparer.Ordinal)
                ? data
                : null;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
