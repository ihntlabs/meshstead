using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Shouldly;

namespace Meshstead.Core.Tests.Memories;

public sealed class MemorySharedScopeTests
{
    private static readonly OrgId Org = new(Guid.NewGuid());
    private static readonly PersonId Admin = new(Guid.NewGuid());
    private static readonly PersonId MemberInGroup = new(Guid.NewGuid());
    private static readonly PersonId MemberOutside = new(Guid.NewGuid());
    private static readonly PersonId Outsider = new(Guid.NewGuid());
    private static readonly Guid GroupA = Guid.NewGuid();

    private static OrgSnapshot Snapshot() => new(
        Org,
        new Dictionary<PersonId, OrgRole>
        {
            [Admin] = OrgRole.Admin,
            [MemberInGroup] = OrgRole.Member,
            [MemberOutside] = OrgRole.Member,
        },
        new Dictionary<RoomId, IReadOnlySet<PersonId>>(),
        GroupMembers: new Dictionary<Guid, IReadOnlySet<PersonId>>
        {
            [GroupA] = new HashSet<PersonId> { MemberInGroup },
        });

    [Fact]
    public void CanAccess_RequiresSharedScopeOrgMembershipAndGroupAccess()
    {
        var org = Snapshot();
        var convAgent = new AgentDefinition { Id = "a", MemoryScope = AgentMemoryScope.Conversation };
        AgentMemoryAccess.CanAccess(Admin, convAgent, org).ShouldBeFalse();
        AgentMemoryAccess.CanAccess(MemberInGroup, convAgent, org).ShouldBeFalse();

        var orgWideShared = new AgentDefinition { Id = "b", MemoryScope = AgentMemoryScope.Shared };
        AgentMemoryAccess.CanAccess(Admin, orgWideShared, org).ShouldBeTrue();
        AgentMemoryAccess.CanAccess(MemberOutside, orgWideShared, org).ShouldBeTrue();
        AgentMemoryAccess.CanAccess(Outsider, orgWideShared, org).ShouldBeFalse();

        var groupShared = new AgentDefinition
        {
            Id = "c",
            MemoryScope = AgentMemoryScope.Shared,
            GroupIds = [GroupA],
        };
        AgentMemoryAccess.CanAccess(Admin, groupShared, org).ShouldBeTrue();
        AgentMemoryAccess.CanAccess(MemberInGroup, groupShared, org).ShouldBeTrue();
        AgentMemoryAccess.CanAccess(MemberOutside, groupShared, org).ShouldBeFalse();
        AgentMemoryAccess.CanAccess(Outsider, groupShared, org).ShouldBeFalse();
    }

    [Fact]
    public void UsableForAudience_RequiresNonEmptyAudienceWhereEveryoneHasAccess()
    {
        var org = Snapshot();
        var groupShared = new AgentDefinition
        {
            Id = "c",
            MemoryScope = AgentMemoryScope.Shared,
            GroupIds = [GroupA],
        };

        AgentMemoryAccess.UsableForAudience(new HashSet<PersonId>(), groupShared, org).ShouldBeFalse();
        AgentMemoryAccess.UsableForAudience(new HashSet<PersonId> { MemberInGroup }, null, org).ShouldBeFalse();
        AgentMemoryAccess.UsableForAudience(new HashSet<PersonId> { Admin, MemberInGroup }, groupShared, org).ShouldBeTrue();
        AgentMemoryAccess.UsableForAudience(new HashSet<PersonId> { MemberInGroup, MemberOutside }, groupShared, org).ShouldBeFalse();
    }

    [Fact]
    public void ShouldWriteShared_RespectsExcludePrivateChatsFlag()
    {
        var conv = new AgentDefinition { Id = "a", MemoryScope = AgentMemoryScope.Conversation };
        AgentMemoryAccess.ShouldWriteShared(conv, isPrivateChat: false).ShouldBeFalse();
        AgentMemoryAccess.ShouldWriteShared(conv, isPrivateChat: true).ShouldBeFalse();

        var sharedAll = new AgentDefinition
        {
            Id = "b",
            MemoryScope = AgentMemoryScope.Shared,
            ExcludePrivateChatsFromSharedMemory = false,
        };
        AgentMemoryAccess.ShouldWriteShared(sharedAll, isPrivateChat: false).ShouldBeTrue();
        AgentMemoryAccess.ShouldWriteShared(sharedAll, isPrivateChat: true).ShouldBeTrue();

        var sharedNoPrivate = new AgentDefinition
        {
            Id = "c",
            MemoryScope = AgentMemoryScope.Shared,
            ExcludePrivateChatsFromSharedMemory = true,
        };
        AgentMemoryAccess.ShouldWriteShared(sharedNoPrivate, isPrivateChat: false).ShouldBeTrue();
        AgentMemoryAccess.ShouldWriteShared(sharedNoPrivate, isPrivateChat: true).ShouldBeFalse();
    }

    [Fact]
    public void AgentDefinition_On_PreservesMemorySharingSettings()
    {
        var agent = new AgentDefinition
        {
            Id = "jules",
            Provider = "p1",
            Model = "m1",
            Fallbacks = [new ProviderChoice("p2", "m2")],
            MemoryScope = AgentMemoryScope.Shared,
            ExcludePrivateChatsFromSharedMemory = true,
        };

        var backup = agent.On(1);
        backup.MemoryScope.ShouldBe(AgentMemoryScope.Shared);
        backup.ExcludePrivateChatsFromSharedMemory.ShouldBeTrue();
    }

    [Fact]
    public void VisibilityPolicy_StillDeniesScopeKindAgentDirectly()
    {
        var org = Snapshot();
        VisibilityPolicy.CanSee(Admin, Visibility.Of(Scope.Agent(new AgentId("jules"))), org).ShouldBeFalse();
    }

    [Fact]
    public void PromptBuilder_MemoryNotes_MentionsNewestFirst()
    {
        var block = PromptBuilder.MemoryNotes(["[2026-12-01] Prefers concise replies"]);
        block.ShouldContain("newest first");
    }
}
