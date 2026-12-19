using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Shouldly;

namespace Meshstead.Core.Tests.Devices;

public sealed class WorkspaceHostAccessTests
{
    private static readonly Guid OrgGuid = Guid.NewGuid();
    private static readonly Guid SharedRoomGuid = Guid.NewGuid();
    private static readonly Guid OtherRoomGuid = Guid.NewGuid();
    private static readonly Guid PrivateRoomGuid = Guid.NewGuid();
    private static readonly Guid BoardGuid = Guid.NewGuid();
    private static readonly Guid OtherBoardGuid = Guid.NewGuid();
    private static readonly Guid SpeakerGuid = Guid.NewGuid();
    private static readonly Guid MemberGuid = Guid.NewGuid();
    private static readonly Guid AdminGuid = Guid.NewGuid();

    private static TurnContext MakeCtx(Guid roomId, IReadOnlyList<Initiator>? initiators = null) =>
        new(
            new OrgId(OrgGuid),
            new RoomId(roomId),
            new ThreadId(Guid.NewGuid()),
            new PersonId(SpeakerGuid),
            new HashSet<PersonId> { new(SpeakerGuid), new(MemberGuid) },
            new AgentId("wh-123456-claude"),
            ActingAgent: null,
            InitiatedBy: initiators ?? [Initiators.Person(new PersonId(SpeakerGuid))],
            Turn: new TurnId(Guid.NewGuid()));

    private static Room MakeRoom(Guid id, RoomKind kind = RoomKind.Shared, Guid? orgId = null, bool archived = false, bool gone = false) =>
        new()
        {
            Id = id,
            OrgId = orgId ?? OrgGuid,
            Kind = kind,
            ArchivedAt = archived ? DateTimeOffset.UtcNow : null,
            DeletingAt = gone ? DateTimeOffset.UtcNow : null,
            People = kind == RoomKind.Private ? [SpeakerGuid] : [SpeakerGuid, MemberGuid],
        };

    [Theory]
    [InlineData("a")]
    [InlineData("claude")]
    [InlineData("My_Super--Long-Slug-1234567890")]
    [InlineData("trailing-dash---")]
    [InlineData("---")]
    public void external_agent_ids_for_workspace_host_are_deterministic_and_valid(string rawSlug)
    {
        var deviceId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var first = ExternalAgentIds.ForWorkspaceHost(deviceId, rawSlug);
        var second = ExternalAgentIds.ForWorkspaceHost(deviceId, rawSlug);

        first.ShouldBe(second);
        first.StartsWith("wh-", StringComparison.Ordinal).ShouldBeTrue();
        first.EndsWith("-", StringComparison.Ordinal).ShouldBeFalse();
        AgentId.IsValid(first).ShouldBeTrue($"'{first}' should satisfy AgentId regex");
    }

    [Fact]
    public void org_shared_external_acp_agent_is_not_personal_and_uses_normal_group_access()
    {
        var deviceId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var shared = new AgentDefinition
        {
            Id = ExternalAgentIds.ForWorkspaceHost(deviceId, "claude"),
            OrgId = OrgGuid,
            Runtime = AgentRuntimeKind.ExternalAcp,
            OwnerPersonId = null,
            External = new ExternalAgentConfig(deviceId, "Build Box", "claude", "claude-code"),
        };

        shared.IsPersonalExternal.ShouldBeFalse();

        // Org-wide (empty GroupIds): accessible to members and admins.
        GroupAccess.CanAccessAgent(shared, MemberGuid, OrgRole.Member, new HashSet<Guid>()).ShouldBeTrue();
        GroupAccess.CanAccessAgent(shared, AdminGuid, OrgRole.Admin, new HashSet<Guid>()).ShouldBeTrue();

        // Group-restricted: member needs group, admin always allowed.
        shared.GroupIds = [groupId];
        GroupAccess.CanAccessAgent(shared, MemberGuid, OrgRole.Member, new HashSet<Guid>()).ShouldBeFalse();
        GroupAccess.CanAccessAgent(shared, MemberGuid, OrgRole.Member, new HashSet<Guid> { groupId }).ShouldBeTrue();
        GroupAccess.CanAccessAgent(shared, AdminGuid, OrgRole.Admin, new HashSet<Guid>()).ShouldBeTrue();
    }

    [Fact]
    public void room_and_turn_scope_checks_enforce_wall1_rules()
    {
        var selectedScope = new WorkspaceHostScope
        {
            RoomScope = LanBridgeRoomScopeMode.SelectedRooms,
            AllowedRoomIds = [SharedRoomGuid],
            AllowedBoardIds = [BoardGuid],
            AllowScheduledJobs = false,
            AllowSubagents = true,
        };
        var allRoomsScope = new WorkspaceHostScope
        {
            RoomScope = LanBridgeRoomScopeMode.AllOrgRooms,
            AllowScheduledJobs = true,
            AllowSubagents = false,
        };

        // Private room denied even for AllOrgRooms.
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(PrivateRoomGuid), MakeRoom(PrivateRoomGuid, RoomKind.Private), allRoomsScope).ShouldBeFalse();

        // SelectedRooms allows listed room and rejects unlisted room.
        WorkspaceHostAccess.IsRoomAllowed(SharedRoomGuid, selectedScope).ShouldBeTrue();
        WorkspaceHostAccess.IsRoomAllowed(OtherRoomGuid, selectedScope).ShouldBeFalse();
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(SharedRoomGuid), MakeRoom(SharedRoomGuid), selectedScope).ShouldBeTrue();
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(OtherRoomGuid), MakeRoom(OtherRoomGuid), selectedScope).ShouldBeFalse();

        // Null scope defaults fail-closed (SelectedRooms with empty AllowedRoomIds).
        WorkspaceHostAccess.IsRoomAllowed(SharedRoomGuid, null).ShouldBeFalse();
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(SharedRoomGuid), MakeRoom(SharedRoomGuid), null).ShouldBeFalse();

        // AllOrgRooms allows any active shared room in the same org.
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(OtherRoomGuid), MakeRoom(OtherRoomGuid), allRoomsScope).ShouldBeTrue();
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(OtherRoomGuid), MakeRoom(OtherRoomGuid, orgId: Guid.NewGuid()), allRoomsScope).ShouldBeFalse();
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(OtherRoomGuid), MakeRoom(OtherRoomGuid, archived: true), allRoomsScope).ShouldBeFalse();
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(OtherRoomGuid), MakeRoom(OtherRoomGuid, gone: true), allRoomsScope).ShouldBeFalse();

        // Board allowlist.
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(SharedRoomGuid), MakeRoom(SharedRoomGuid), selectedScope, boardId: BoardGuid).ShouldBeTrue();
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(SharedRoomGuid), MakeRoom(SharedRoomGuid), selectedScope, boardId: OtherBoardGuid).ShouldBeFalse();

        // Scheduled jobs denied by default, allowed when opted in.
        var jobCtx = MakeCtx(SharedRoomGuid, [Initiators.Job(Guid.NewGuid())]);
        WorkspaceHostAccess.IsTurnAllowed(jobCtx, MakeRoom(SharedRoomGuid), selectedScope).ShouldBeFalse();
        WorkspaceHostAccess.IsTurnAllowed(jobCtx, MakeRoom(SharedRoomGuid), allRoomsScope).ShouldBeTrue();

        // Subagents allowed by default, denied when disabled (via initiator, parent run id, or depth).
        var subagentCtx = MakeCtx(SharedRoomGuid, [new Initiator(InitiatorKind.Subagent, "run-1")]);
        WorkspaceHostAccess.IsTurnAllowed(subagentCtx, MakeRoom(SharedRoomGuid), selectedScope).ShouldBeTrue();
        WorkspaceHostAccess.IsTurnAllowed(subagentCtx, MakeRoom(SharedRoomGuid), allRoomsScope).ShouldBeFalse();
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(SharedRoomGuid), MakeRoom(SharedRoomGuid), allRoomsScope, parentSubagentRunId: Guid.NewGuid()).ShouldBeFalse();
        WorkspaceHostAccess.IsTurnAllowed(MakeCtx(SharedRoomGuid), MakeRoom(SharedRoomGuid), allRoomsScope, delegationDepth: 1).ShouldBeFalse();
    }
}
