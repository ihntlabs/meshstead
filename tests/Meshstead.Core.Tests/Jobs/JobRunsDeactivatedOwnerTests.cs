using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Jobs;

public class JobRunsDeactivatedOwnerTests
{
    private static readonly Guid OrgId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid OwnerId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTimeOffset Now = new(2030, 11, 25, 13, 0, 0, TimeSpan.Zero);

    private static Person DisabledOwner() => new()
    {
        Id = OwnerId,
        OrgId = OrgId,
        DisplayName = "Deactivated User",
        Role = OrgRole.Member,
        DisabledAt = Now.AddMinutes(-10),
    };

    private static AgentDefinition Agent() => new()
    {
        Id = "helper",
        OrgId = OrgId,
        DisplayName = "Helper",
    };

    private static Room PrivateRoom() => new()
    {
        Id = Room.PrivateRoomId(new PersonId(OwnerId), new AgentId("helper")),
        OrgId = OrgId,
        Kind = RoomKind.Private,
        People = [OwnerId],
        Agents = ["helper"],
    };

    [Fact]
    public void why_pause_returns_owner_deactivated_when_owner_has_disabled_at()
    {
        var job = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = OrgId,
            Owner = OwnerId,
            Agent = "helper",
            Name = "Daily brief",
            Schedule = new JobSchedule("0 8 * * *", null),
            TimeZone = "America/New_York",
            Instruction = "Summarize.",
            State = JobState.On,
        };

        var why = JobRuns.WhyPause(job, DisabledOwner(), Agent(), PrivateRoom());
        why.ShouldBe(JobRuns.OwnerDeactivated);
    }

    [Fact]
    public void halted_handles_spent_one_shot_for_deactivated_owner_without_resume_hint()
    {
        var job = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = OrgId,
            Owner = OwnerId,
            Agent = "helper",
            Name = "One-time reminder",
            Schedule = new JobSchedule(null, Now.AddMinutes(-5)),
            TimeZone = "America/New_York",
            Instruction = "Remind me.",
            State = JobState.On,
            NextRunAt = null,
            Run = new JobRun(Guid.NewGuid(), Now.AddMinutes(-5), Now, null, null, Now),
        };

        var halted = JobRuns.Halted(job, jobsPaused: false, DisabledOwner(), Agent(), PrivateRoom());

        halted.ShouldNotBeNull();
        job.Run.ShouldBeNull();
        job.State.ShouldBe(JobState.Paused);
        job.PausedWhy.ShouldBe("Paused because the person it runs for was deactivated. A one-time job isn't run again; make a new one to run it.");
    }
}
