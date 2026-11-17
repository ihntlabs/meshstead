using Marten;
using Meshstead.Jobs;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests;

/// <summary>
/// Helpers for the job tests: a weekly job for <see cref="SkillWorld"/>'s member A and its agent, seeded straight into the store, and
/// the minute's tick, invoked under the host's clock (the schedule itself is paused in tests: <see cref="MeshsteadFixture"/>).
/// </summary>
public static class JobTestData
{
    /// <summary>
    /// Monday 25 November 2030, 13:00 UTC: 8:00 in New York (EST, after the clocks went back on 3 November). In the future, so that every
    /// delayed message a turn schedules from the host's clock (its watchdog, a card's expiry) is due after the test.
    /// </summary>
    public static readonly DateTimeOffset MondayAt8NewYork = new(2030, 11, 25, 13, 0, 0, TimeSpan.Zero);

    /// <summary>The Monday after <see cref="MondayAt8NewYork"/>, at the same time.</summary>
    public static readonly DateTimeOffset NextMondayAt8NewYork = new(2030, 12, 2, 13, 0, 0, TimeSpan.Zero);

    /// <summary>Member A's weekly job with the world's agent, on Mondays at 8:00 in New York, due at <see cref="MondayAt8NewYork"/>.</summary>
    public static Job Weekly(SkillWorld w, string name = "Weekly summary", string instruction = "Summarise the week.") => new()
    {
        Id = Guid.NewGuid(), OrgId = w.Org, Owner = w.MemberA, Agent = SkillWorld.Agent, Name = name,
        Schedule = new JobSchedule("0 8 * * 1", null), TimeZone = "America/New_York", Instruction = instruction,
        State = JobState.On, NextRunAt = MondayAt8NewYork,
    };

    public static async Task InsertJobsAsync(this MeshsteadFixture f, params Job[] jobs)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        foreach (var job in jobs) session.Insert(job);
        await session.SaveChangesAsync();
    }

    /// <summary>Sets the host's clock to <paramref name="at"/> (it runs on from there in real time).</summary>
    public static void ClockAt(this MeshsteadFixture f, DateTimeOffset at) => f.Clock.Advance(at - f.Clock.GetUtcNow());

    /// <summary>Sweeps the jobs as the minute's tick would at <paramref name="at"/>, and waits for everything it set going.</summary>
    public static async Task<ITrackedSession> TickJobsAsync(this MeshsteadFixture f, DateTimeOffset at, bool exceptionsExpected = false)
    {
        f.ClockAt(at);
        var tracking = f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout);
        if (exceptionsExpected) tracking = tracking.DoNotAssertOnExceptionsDetected();
        return await tracking.InvokeMessageAndWaitAsync(new JobsTick(at));
    }

    public static async Task<Job> JobAsync(this MeshsteadFixture f, Guid id)
    {
        await using var q = f.Query();
        return (await JobStore.LoadAsync(q, id, CancellationToken.None)).ShouldNotBeNull();
    }
}
