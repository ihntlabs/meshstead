using System.Text;
using Meshstead.Orgs;
using Meshstead.Skills;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Skills;

/// <summary>
/// One skill as a list row: where it can be used (<see cref="Reach"/> is <c>room</c> or <c>agent</c>; a shared room's name, or
/// <see cref="Private"/>), what the reader may do with it, the version last shared while the agent's own skill of its name is live
/// (else null), and the kinds of specifics its last check found, in words.
/// </summary>
public sealed record SkillRow(Guid Id, string Name, string Description, string Reach, Guid? RoomId, string? RoomName, bool Private, bool Imported,
    int Version, DateTimeOffset LastChangeAt, bool CanShare, bool CanDelete, bool CanEdit, int? SharedVersion, IReadOnlyList<string> Kinds);

/// <summary>A skill shipped with Meshstead: its name and description (no page of its own).</summary>
public sealed record BundledRow(string Name, string Description);

/// <summary>An agent's Skills list as the reader may see it: <see cref="HiddenCount"/> is how many live skills of the agent sit in rooms of the org that the reader may not see (0 for anyone but an admin).</summary>
public sealed record SkillsView(IReadOnlyList<SkillRow> Skills, int HiddenCount, IReadOnlyList<BundledRow> Bundled);

/// <summary>
/// One change, without its content: who made it, its evidence tier (Ruling 21), the first line of the person's message it cites, for a
/// reader in the skill's room who may read it (else null), and whether it replaced a person's correction (Ruling 27).
/// </summary>
public sealed record SkillChangeRow(Guid ChangeId, Guid SkillId, string Name, SkillChangeKind Kind, SkillAuthor By, string? PersonName,
    DateTimeOffset At, int Number, bool Undone, bool CanUndo, SkillEvidence Evidence, string? CitedLine, bool ReplacedCorrection);

/// <summary>A skill's file, by path and size (its text is read with its version).</summary>
public sealed record SkillFileRow(string Path, long Bytes);

/// <summary>One thing the specifics check found in a skill: its kind in words, where, and the text (null when looking took too long).</summary>
public sealed record SkillFound(string Kind, string Place, string? Text);

/// <summary>A skill's page: its row, its current content (the note only for someone in its own room), what an import left out, its history, newest first, and what was found in it.</summary>
public sealed record SkillPage(SkillRow Row, string Body, string Note, IReadOnlyList<SkillFileRow> Files, IReadOnlyList<string> Dropped,
    IReadOnlyList<SkillChangeRow> History, IReadOnlyList<SkillFound> Found);

/// <summary>One version in full (the note only for someone in the skill's own room).</summary>
public sealed record SkillVersionView(int Number, string Name, string Description, string Body, string Note, IReadOnlyList<SkillFile> Files);

/// <summary><c>{Name} looks safe to share with everyone.</c> <see cref="Version"/> is the one a Share is sent.</summary>
public sealed record ReadyToShare(Guid SkillId, string Name, int Version);

/// <summary><c>{Name} stays in this conversation: it holds {Holds}.</c></summary>
public sealed record StaysHere(Guid SkillId, string Name, string Holds);

/// <summary>An agent's recent changes as the reader may see them, with what is ready to share, what stays, and how much is unread.</summary>
public sealed record SkillChangesView(IReadOnlyList<SkillChangeRow> Changes, IReadOnlyList<ReadyToShare> Ready, IReadOnlyList<StaysHere> Stays,
    int Unread, DateTimeOffset? SeenAt, DateTimeOffset? Newest);

/// <summary>A chat's in-turn notice, read back after a reload: the turn and call it came from, and what it did (<see cref="SkillChangePartData"/>'s action).</summary>
public sealed record ThreadSkillChange(Guid ChangeId, Guid TurnId, string? CallId, DateTimeOffset At, Guid SkillId, string Name, string Action,
    bool Undone, bool CanUndo);

/// <summary>How much of one agent's recent skill changes the reader has not read.</summary>
public sealed record SkillUnread(string Agent, string AgentName, int Count);

/// <summary>
/// The skill reads as their views: pure, from what the store's reads let the reader see (<see cref="SkillStore"/>), with what they may do
/// asked of <see cref="SkillAuthority"/>. Nothing here decides who sees what.
/// </summary>
internal static class SkillViews
{
    public static SkillsView List(SkillListing listing, Person caller) => new(
        [.. listing.Skills.Select(s => Row(s, caller))],
        listing.HiddenCount,
        [.. listing.Bundled.Select(b => new BundledRow(b.Name, b.Description))]);

    public static SkillRow Row(ListedSkill listed, Person caller)
    {
        var (skill, room) = (listed.Skill, listed.Room);
        var inRoom = SkillReach.TryParse(skill.Reach, out var reach) && reach.Kind == SkillReachKind.Room;
        return new SkillRow(skill.Id, skill.Name, skill.Description, inRoom ? "room" : "agent", inRoom ? reach.Room : null,
            room is { Kind: Meshstead.Rooms.RoomKind.Shared } ? room.Name : null, room is { Kind: Meshstead.Rooms.RoomKind.Private }, skill.Imported,
            skill.Version, skill.UpdatedAt, SkillAuthority.MayShare(skill, room, caller), SkillAuthority.MayErase(skill, room, caller),
            SkillAuthority.MayEdit(skill, room, caller),
            listed.SharedVersion, [.. skill.FindingKinds.Distinct().Select(k => SkillSpecifics.Words([k]))]);
    }

    public static SkillPage Page(ShownSkill shown, AuthorNames names, Person caller) => new(
        Row(shown.Listed, caller), shown.Current.Body, shown.Current.Note,
        [.. shown.Current.Files.Select(f => new SkillFileRow(f.Path, Encoding.UTF8.GetByteCount(f.Text)))],
        [.. shown.Listed.Skill.Dropped],
        [.. shown.History.Select(c => Change(c, names, caller))],
        [.. shown.Matches.Select(m => new SkillFound(SkillSpecifics.Words([m.Kind]), m.Place, m.Text))]);

    public static SkillVersionView Version(SkillVersion v) => new(v.Number, v.Name, v.Description, v.Body, v.Note, v.Files);

    public static SkillChangeRow Change(SeenChange c, AuthorNames names, Person caller) => new(
        c.Change.Id, c.Change.SkillId, c.Change.Name, c.Change.Kind, c.Change.By, c.Change.Person is { } p ? names.Person(p) : null, c.Change.At,
        c.Change.Number, c.Change.UndoneAt is not null, MayUndo(c, caller), c.Change.Evidence, c.CitedLine,
        c.ReplacedCorrection);

    // An agent's own skill that was removed is brought back by sharing again, never by Undo (SkillStore.Undo).
    private static bool MayUndo(SeenChange c, Person caller) =>
        !(c.Change.Kind == SkillChangeKind.Deleted && c.Skill.Reach == SkillReach.Agent.ToString())
        && SkillAuthority.MayUndo(c.Skill, c.Change, c.Room, caller);

    /// <summary>The changes from <paramref name="since"/> on; the unread count is the whole digest's.</summary>
    public static SkillChangesView Changes(SkillDigest digest, DateTimeOffset? seenAt, AuthorNames names, Person caller, DateTimeOffset since) =>
        new(
            [.. digest.Changes.Where(c => c.Change.At >= since).Select(c => Change(c, names, caller))],
            [.. digest.Ready.Select(s => new ReadyToShare(s.Id, s.Name, s.Version))],
            [.. digest.Stays.Select(s => new StaysHere(s.Skill.Id, s.Skill.Name, SkillSpecifics.Words(s.Kinds)))],
            digest.Unread(seenAt),
            seenAt,
            digest.Newest);

    public static ThreadSkillChange Notice(SeenChange c, Person caller) => new(
        c.Change.Id, c.Change.TurnId ?? Guid.Empty, c.Change.CallId, c.Change.At, c.Change.SkillId, c.Change.Name,
        SkillChangePartData.ActionOf(c.Change.Kind), c.Change.UndoneAt is not null, SkillAuthority.MayUndo(c.Skill, c.Change, c.Room, caller));
}
