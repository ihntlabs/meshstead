using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;

namespace Meshstead.Core.Tests.Skills;

/// <summary>
/// One small org for the skill rules: an admin, two members, a guest; a shared room of the two members, a second shared room,
/// a shared room with the guest in it, and each person's private room with <see cref="Helper"/>.
/// </summary>
internal static class SkillTestWorld
{
    public static readonly OrgId Org = new(Guid.NewGuid());
    public static readonly AgentId Helper = new("helper");
    public static readonly AgentId OtherAgent = new("other-helper");

    public static readonly PersonId Admin = new(Guid.NewGuid());
    public static readonly PersonId Member = new(Guid.NewGuid());
    public static readonly PersonId OtherMember = new(Guid.NewGuid());
    public static readonly PersonId Guest = new(Guid.NewGuid());
    public static readonly PersonId Stranger = new(Guid.NewGuid());

    public static readonly RoomId Shared = new(Guid.NewGuid());
    public static readonly RoomId OtherShared = new(Guid.NewGuid());
    public static readonly RoomId SharedWithGuest = new(Guid.NewGuid());
    public static readonly RoomId MemberPrivate = new(Room.PrivateRoomId(Member, Helper));
    public static readonly RoomId OtherMemberPrivate = new(Room.PrivateRoomId(OtherMember, Helper));
    public static readonly RoomId GuestPrivate = new(Room.PrivateRoomId(Guest, Helper));

    public static OrgSnapshot Snapshot(
        bool shareMemberSkills = false,
        IEnumerable<TagRule>? tagRules = null,
        IReadOnlySet<PersonId>? sharedMembers = null,
        OrgId? org = null)
    {
        return new OrgSnapshot(
            org ?? Org,
            new Dictionary<PersonId, OrgRole>
            {
                [Admin] = OrgRole.Admin,
                [Member] = OrgRole.Member,
                [OtherMember] = OrgRole.Member,
                [Guest] = OrgRole.Guest,
            },
            new Dictionary<RoomId, IReadOnlySet<PersonId>>
            {
                [Shared] = sharedMembers ?? Set(Member, OtherMember),
                [OtherShared] = Set(Member, OtherMember),
                [SharedWithGuest] = Set(Member, OtherMember, Guest),
                [MemberPrivate] = Set(Member),
                [OtherMemberPrivate] = Set(OtherMember),
                [GuestPrivate] = Set(Guest),
            },
            (tagRules ?? []).ToList(),
            ShareMemberSkills: shareMemberSkills);
    }

    public static IReadOnlySet<PersonId> Set(params PersonId[] people) => people.ToHashSet();

    public static SkillUse Use(RoomId? room, params PersonId[] audience) => new(Org, Helper, room, Set(audience));

    /// <summary>A live skill of <see cref="Helper"/> with the given reach text, written with a guest listening, no tags.</summary>
    public static Skill SkillAt(string reach, Guid? privateTo = null) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = Org.Value,
        Agent = Helper.Value,
        Reach = reach,
        Name = "deploy-checks",
        LiveKey = $"{reach}|deploy-checks",
        PrivateTo = privateTo,
    };

    public static Skill InRoom(RoomId room, Guid? privateTo = null) => SkillAt(SkillReach.InRoom(room).ToString(), privateTo);

    public static Skill Own() => SkillAt(SkillReach.Agent.ToString());

    public static Person PersonOf(PersonId id, OrgRole role) => new() { Id = id.Value, OrgId = Org.Value, Role = role };

    public static Room SharedRoom(RoomId id, Guid? owner, params PersonId[] people) => new()
    {
        Id = id.Value, OrgId = Org.Value, Kind = RoomKind.Shared, Owner = owner, People = people.Select(p => p.Value).ToList(),
    };

    public static Room PrivateRoom(RoomId id, params PersonId[] people) => new()
    {
        Id = id.Value, OrgId = Org.Value, Kind = RoomKind.Private, People = people.Select(p => p.Value).ToList(),
    };
}
