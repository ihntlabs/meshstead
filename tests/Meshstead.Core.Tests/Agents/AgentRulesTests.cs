using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Agents;

public sealed class AgentRulesTests
{
    [Fact]
    public void can_run_requires_existing_same_org_unarchived_agent()
    {
        var orgId = Guid.NewGuid();
        var otherOrgId = Guid.NewGuid();
        var active = new AgentDefinition { Id = "a1", OrgId = orgId, DisplayName = "A1", Provider = "fake", Model = "m" };
        var archived = new AgentDefinition { Id = "a2", OrgId = orgId, DisplayName = "A2", Provider = "fake", Model = "m", ArchivedAt = DateTimeOffset.UtcNow };
        var foreign = new AgentDefinition { Id = "a3", OrgId = otherOrgId, DisplayName = "A3", Provider = "fake", Model = "m" };

        AgentRules.CanRun(null, orgId).ShouldBeFalse();
        AgentRules.CanRun(foreign, orgId).ShouldBeFalse();
        AgentRules.CanRun(archived, orgId).ShouldBeFalse();
        AgentRules.CanRun(active, orgId).ShouldBeTrue();
    }

    [Fact]
    public void job_pauses_when_its_agent_is_archived()
    {
        var orgId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var owner = new Person { Id = ownerId, OrgId = orgId, DisplayName = "Owner", Role = OrgRole.Member };
        var archived = new AgentDefinition { Id = "a1", OrgId = orgId, DisplayName = "A1", Provider = "fake", Model = "m", ArchivedAt = DateTimeOffset.UtcNow };
        var room = new Room
        {
            Id = Room.PrivateRoomId(new PersonId(ownerId), new AgentId("a1")),
            OrgId = orgId,
            Kind = RoomKind.Private,
            Name = "A1",
            People = [ownerId],
            Agents = ["a1"],
        };
        var job = new Job { Id = Guid.NewGuid(), OrgId = orgId, Owner = ownerId, Agent = "a1", Name = "Test" };

        var reason = JobRuns.WhyPause(job, owner, archived, room);
        reason.ShouldBe(JobRuns.AgentLeft);
    }
}
