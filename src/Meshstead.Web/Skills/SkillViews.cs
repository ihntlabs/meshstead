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
    int Version, DateTimeOffset LastChangeAt, bool CanShare, bool CanDelete, int? SharedVersion, IReadOnlyList<string> Kinds);

/// <summary>What an admin outside a room is told of its skills: whose private chats or which shared room, how many, and how recent.</summary>
public sealed record HiddenSkillsRow(Guid RoomId, string? PersonName, string? RoomName, int Count, DateTimeOffset LastChangeAt);

/// <summary>A skill shipped with Meshstead: its name and description (no page of its own).</summary>
public sealed record BundledRow(string Name, string Description);

/// <summary>An agent's Skills list as the reader may see it.</summary>
public sealed record SkillsView(IReadOnlyList<SkillRow> Skills, IReadOnlyList<HiddenSkillsRow> Hidden, IReadOnlyList<BundledRow> Bundled);

/// <summary>
/// One change, without its content: who made it, its evidence tier (Ruling 21), the first line of the person's message it cites, for a
/// reader in the skill's room who may read it (else null), and whether it replaced a person's correction (Ruling 27).
/// </summary>
public sealed record SkillChangeRow(Guid ChangeId, Guid SkillId, string Name, SkillChangeKind Kind, SkillAuthor By, string? PersonName,
    DateTimeOffset At, int Number, bool Undone, bool CanUndo, SkillEvidence Evidence, string? CitedLine, bool ReplacedCorrection);

/// <summary>A skill's file, by path and size (its text is read with its version).</summary>
public sealed record SkillFileRow(string Path, long Bytes);

/// <summary>A skill's page: its row, its current content (the note only for someone in its own room), what an import left out, and its history, newest first.</summary>
public sealed record SkillPage(SkillRow Row, string Body, string Note, IReadOnlyList<SkillFileRow> Files, IReadOnlyList<string> Dropped,
    IReadOnlyList<SkillChangeRow> History);

/// <summary>One version in full (the note only for someone in the skill's own room).</summary>
public sealed record SkillVersionView(int Number, string Name, string Description, string Body, string Note, IReadOnlyList<SkillFile> Files);

/// <summary><c>{Name} looks safe to share with everyone.</c> <see cref="Version"/> is the one a Share is sent.</summary>
public sealed record ReadyToShare(Guid SkillId, string Name, int Version);

/// <summary><c>{Name} stays in this conversation: it holds {Holds}.</c></summary>
public sealed record StaysHere(Guid SkillId, string Name, string Holds);

/// <summary>An agent's recent changes as the reader may see them, with what is ready to share, what stays, and how much is unread.</summary>
public sealed record SkillChangesView(IReadOnlyList<SkillChangeRow> Changes, IReadOnlyList<ReadyToShare> Ready, IReadOnlyList<StaysHere> Stays,
    int Unread, DateTimeOffset? SeenAt);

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
    public static SkillsView List(SkillListing listing, AuthorNames names, Person caller) => new(
        [.. listing.Skills.Select(s => Row(s, caller))],
        [.. listing.Hidden.Select(h => new HiddenSkillsRow(h.RoomId, h.PrivateTo is { } p ? names.Person(p) : null, h.RoomName, h.Count, h.LastChangeAt))],
        [.. listing.Bundled.Select(b => new BundledRow(b.Name, b.Description))]);

    public static SkillRow Row(ListedSkill listed, Person caller)
    {
        var (skill, room) = (listed.Skill, listed.Room);
        var inRoom = SkillReach.TryParse(skill.Reach, out var reach) && reach.Kind == SkillReachKind.Room;
        return new SkillRow(skill.Id, skill.Name, skill.Description, inRoom ? "room" : "agent", inRoom ? reach.Room : null,
            room is { Kind: Meshstead.Rooms.RoomKind.Shared } ? room.Name : null, room is { Kind: Meshstead.Rooms.RoomKind.Private }, skill.Imported,
            skill.Version, skill.UpdatedAt, SkillAuthority.MayShare(skill, room, caller), SkillAuthority.MayErase(skill, room, caller),
            listed.SharedVersion, [.. skill.FindingKinds.Distinct().Select(k => SkillSpecifics.Words([k]))]);
    }

    public static SkillPage Page(ShownSkill shown, AuthorNames names, Person caller) => new(
        Row(shown.Listed, caller), shown.Current.Body, shown.Current.Note,
        [.. shown.Current.Files.Select(f => new SkillFileRow(f.Path, Encoding.UTF8.GetByteCount(f.Text)))],
        [.. shown.Listed.Skill.Dropped],
        [.. shown.History.Select(c => Change(c, names, caller))]);

    public static SkillVersionView Version(SkillVersion v) => new(v.Number, v.Name, v.Description, v.Body, v.Note, v.Files);

    public static SkillChangeRow Change(SeenChange c, AuthorNames names, Person caller) => new(
        c.Change.Id, c.Change.SkillId, c.Change.Name, c.Change.Kind, c.Change.By, c.Change.Person is { } p ? names.Person(p) : null, c.Change.At,
        c.Change.Number, c.Change.UndoneAt is not null, SkillAuthority.MayUndo(c.Skill, c.Change, c.Room, caller), c.Change.Evidence, c.CitedLine,
        c.ReplacedCorrection);

    /// <summary>The changes of the last <paramref name="days"/> days before <paramref name="now"/>; the unread count is the whole digest's.</summary>
    public static SkillChangesView Changes(SkillDigest digest, DateTimeOffset? seenAt, AuthorNames names, Person caller, DateTimeOffset now, int days)
    {
        var since = now - TimeSpan.FromDays(days);
        return new SkillChangesView(
            [.. digest.Changes.Where(c => c.Change.At >= since).Select(c => Change(c, names, caller))],
            [.. digest.Ready.Select(s => new ReadyToShare(s.Id, s.Name, s.Version))],
            [.. digest.Stays.Select(s => new StaysHere(s.Id, s.Name, SkillSpecifics.Words(s.FindingKinds)))],
            digest.Unread(seenAt),
            seenAt);
    }

    public static ThreadSkillChange Notice(SeenChange c, Person caller) => new(
        c.Change.Id, c.Change.TurnId ?? Guid.Empty, c.Change.CallId, c.Change.At, c.Change.SkillId, c.Change.Name,
        SkillChangePartData.ActionOf(c.Change.Kind), c.Change.UndoneAt is not null, SkillAuthority.MayUndo(c.Skill, c.Change, c.Room, caller));
}
