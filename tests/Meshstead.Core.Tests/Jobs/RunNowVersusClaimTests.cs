using Meshstead.Jobs;

namespace Meshstead.Core.Tests.Jobs;

/// <summary>
/// "Run now" on a job that is due takes the due run exactly as the tick's claim would (scheduling S1, Task 7, review 1, M-sem1, R-I1,
/// R-I2): the two are one rule, <see cref="JobChanges.TakeDue"/>, so they are compared here on the same job, field by field, and the
/// ladder's retry is held to the id and due time its own one-shot has (literals, not built from the code under test).
/// </summary>
public class RunNowVersusClaimTests
{
    private const string NewYork = "America/New_York";
    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");

    // Monday 25 November 2030, 8:00 in New York (13:00 UTC), and the Monday after.
    private static readonly DateTimeOffset Monday = new(2030, 11, 25, 13, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NextMonday = new(2030, 12, 2, 13, 0, 0, TimeSpan.Zero);

    private static Job Weekly(DateTimeOffset due) => new()
    {
        Id = Guid.Parse("33333333-3333-3333-3333-333333333333"), OrgId = Guid.Parse("44444444-4444-4444-4444-444444444444"),
        Owner = Owner, Agent = "helper", Name = "Weekly summary", Schedule = new JobSchedule("0 8 * * 1", null), TimeZone = NewYork,
        Instruction = "Summarise the week.", State = JobState.On, NextRunAt = due,
    };

    private static Job OneShot(DateTimeOffset at, int attempt = 0, DateTimeOffset? next = null) => new()
    {
        Id = Guid.Parse("55555555-5555-5555-5555-555555555555"), OrgId = Guid.Parse("44444444-4444-4444-4444-444444444444"),
        Owner = Owner, Agent = "helper", Name = "Reminder", Schedule = new JobSchedule(null, at), TimeZone = NewYork,
        Instruction = "Remind me.", State = JobState.On, NextRunAt = next ?? at, Attempt = attempt,
    };

    public static TheoryData<string> Cases() => new("weekly due 20 s ago", "weekly given back 3 h ago", "one-shot due 20 s ago", "ladder attempt 1", "ladder attempt 2",
        "ladder attempt 3");

    // The same job for both paths, and the moment: each case is a job that is due (or, on the ladder, waiting on a rung).
    private static (Func<Job> Make, DateTimeOffset Now) Case(string name) => name switch
    {
        "weekly due 20 s ago" => (() => Weekly(Monday), Monday.AddSeconds(20)),
        "weekly given back 3 h ago" => (() => Weekly(Monday), Monday.AddHours(3)),
        "one-shot due 20 s ago" => (() => OneShot(Monday), Monday.AddSeconds(20)),
        "ladder attempt 1" => (() => OneShot(Monday, 1, Monday.AddMinutes(5)), Monday.AddMinutes(2)),
        "ladder attempt 2" => (() => OneShot(Monday, 2, Monday.AddMinutes(35)), Monday.AddMinutes(10)),
        "ladder attempt 3" => (() => OneShot(Monday, 3, Monday.AddMinutes(155)), Monday.AddMinutes(100)),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void run_now_and_the_claim_take_the_same_run_field_by_field(string name)
    {
        var (make, now) = Case(name);
        var claimed = make();
        var asked = make();

        // The person asks now. The claim comes at the job's time (for a ladder rung still waiting, at the rung's own time): the same job,
        // the same attempt, so the same run, claimed at a different moment.
        var claimAt = claimed.NextRunAt!.Value > now ? claimed.NextRunAt!.Value : now;
        JobRuns.Claim(claimed, turn: null, chat: null, scene: null, maxRunAge: TimeSpan.FromHours(30), now: claimAt);
        var (job, refusal) = JobChanges.RunNow(asked, now, orgPaused: false);

        refusal.ShouldBeNull();
        job.ShouldNotBeNull();
        (asked.Run!.ClaimedAt, asked.Run.ClaimedFirstAt).ShouldBe((now, now), "claimed when the person asked");
        asked.Run.ShouldBe(claimed.Run! with { ClaimedAt = now, ClaimedFirstAt = now }, "RunId, DueAt, TurnId and SeenDigest are one rule");
        asked.NextRunAt.ShouldBe(claimed.NextRunAt);
        (asked.Attempt, asked.State, asked.FaultStreak).ShouldBe((claimed.Attempt, claimed.State, claimed.FaultStreak));
    }

    /// <summary>
    /// The ladder's retry is the one-shot's own run again: its due time is the one-shot's own time and its id is that time's with the
    /// attempt, however the retry is taken (by the claim at the rung's time, or by a person before it).
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void a_ladder_retry_keeps_the_one_shots_own_due_time_and_its_attempts_id(int attempt)
    {
        var job = OneShot(Monday, attempt, Monday.AddMinutes(5 * attempt));
        var expectedId = JobIds.RunId(OneShot(Monday), Monday, attempt);

        JobChanges.RunNow(job, Monday.AddMinutes(1), orgPaused: false).Job.ShouldNotBeNull();

        job.Run!.DueAt.ShouldBe(Monday, "lateness is shown from the time the reminder was set for");
        job.Run.RunId.ShouldBe(expectedId);
        job.Run.RunId.ShouldNotBe(JobIds.RunId(OneShot(Monday), Monday.AddMinutes(5 * attempt), attempt), "not the retry time's id");
        job.NextRunAt.ShouldBeNull("a one-shot whose run is taken has nothing left to wait for: the rung is cancelled");
    }

    [Fact]
    public void run_now_on_a_one_shot_still_ahead_is_the_manual_run_and_leaves_its_time()
    {
        var job = OneShot(Monday);

        JobChanges.RunNow(job, Monday.AddDays(-2), orgPaused: false).Job.ShouldNotBeNull();

        job.Run!.RunId.ShouldBe(JobIds.ManualRunId(job, Monday.AddDays(-2)));
        job.NextRunAt.ShouldBe(Monday);
    }

    [Fact]
    public void a_job_due_this_very_instant_is_due()
    {
        var job = Weekly(Monday);

        JobChanges.RunNow(job, Monday, orgPaused: false).Job.ShouldNotBeNull();

        job.Run!.RunId.ShouldBe(JobIds.RunId(Weekly(Monday), Monday, 0), "NextRunAt == now is due, as the claim says (dueAt > now is not)");
        job.NextRunAt.ShouldBe(NextMonday);
    }
}
