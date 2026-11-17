using Meshstead.Jobs;

namespace Meshstead.Core.Tests.Jobs;

/// <summary>The one copy of pause, resume and run-now that the agent's tool and the Jobs page both call.</summary>
public class JobChangesTests
{
    private const string NewYork = "America/New_York";
    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Admin = Guid.Parse("22222222-2222-2222-2222-222222222222");

    // A Friday, mid-March, in daylight time.
    private static readonly DateTimeOffset Now = new(2026, 3, 20, 15, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset Utc(int y, int mo, int d, int h) => new(y, mo, d, h, 0, 0, TimeSpan.Zero);

    private static Job AJob(JobState state = JobState.On) => new()
    {
        Id = Guid.Parse("33333333-3333-3333-3333-333333333333"),
        OrgId = Guid.Parse("44444444-4444-4444-4444-444444444444"),
        Owner = Owner, Agent = "helper", Name = "Weekly summary",
        Schedule = new JobSchedule("0 8 * * 1", null), TimeZone = NewYork, Instruction = "Summarise the week.",
        State = state, NextRunAt = Utc(2026, 3, 9, 12),
    };

    [Theory]
    [InlineData(JobState.On, 0)] // Job
    [InlineData(JobState.Paused, 1)]
    [InlineData(JobState.Done, 2)]
    public void job_state_numbers_never_change(JobState value, int stored) => ((int)value).ShouldBe(stored);

    [Fact]
    public void pause_turns_an_on_job_off_and_says_who_and_why()
    {
        var (job, refusal) = JobChanges.Pause(AJob(), Admin, "Paused for the holiday.");

        refusal.ShouldBeNull();
        job!.State.ShouldBe(JobState.Paused);
        job.PausedBy.ShouldBe(Admin);
        job.PausedWhy.ShouldBe("Paused for the holiday.");
    }

    [Fact]
    public void the_system_pauses_without_a_person()
    {
        var (job, _) = JobChanges.Pause(AJob(), null, "You left the room.");

        job!.State.ShouldBe(JobState.Paused);
        job.PausedBy.ShouldBeNull();
        job.PausedWhy.ShouldBe("You left the room.");
    }

    [Theory]
    [InlineData(JobState.Paused)]
    [InlineData(JobState.Done)]
    public void pause_refuses_a_job_that_isnt_on(JobState state)
    {
        var before = AJob(state);

        var (job, refusal) = JobChanges.Pause(before, Admin, "why");

        job.ShouldBeNull();
        refusal.ShouldBe("The job isn't on.");
        before.State.ShouldBe(state);
        before.PausedBy.ShouldBeNull();
    }

    [Fact]
    public void resume_sets_the_next_run_strictly_after_now_with_no_backfill()
    {
        var paused = AJob(JobState.Paused);
        paused.PausedBy = Admin;
        paused.PausedWhy = "why";
        paused.FaultStreak = 5;
        paused.Attempt = 2;
        // Its old next run (Monday the 9th, 12:00Z) is eleven days gone; two Mondays were missed (16th, and the 9th itself).

        var (job, refusal) = JobChanges.Resume(paused, Now);

        refusal.ShouldBeNull();
        job!.State.ShouldBe(JobState.On);
        job.NextRunAt.ShouldBe(Utc(2026, 3, 23, 12));
        job.PausedBy.ShouldBeNull();
        job.PausedWhy.ShouldBeNull();
        job.FaultStreak.ShouldBe(0);
        job.Attempt.ShouldBe(0);
    }

    [Theory]
    [InlineData(JobState.On)]
    [InlineData(JobState.Done)]
    public void resume_refuses_a_job_that_isnt_paused(JobState state)
    {
        var (job, refusal) = JobChanges.Resume(AJob(state), Now);

        job.ShouldBeNull();
        refusal.ShouldBe("The job isn't paused.");
    }

    [Fact]
    public void resume_refuses_a_one_shot_whose_time_has_passed()
    {
        var paused = AJob(JobState.Paused);
        paused.Schedule = new JobSchedule(null, Utc(2026, 3, 10, 12));

        var (job, refusal) = JobChanges.Resume(paused, Now);

        job.ShouldBeNull();
        refusal.ShouldBe("It can't be resumed because its time has already passed. Make a new job to run it again.");
        paused.State.ShouldBe(JobState.Paused);
    }

    [Fact]
    public void run_now_sets_the_run_under_the_manual_id_and_leaves_the_schedule_alone()
    {
        var before = AJob();
        before.NextRunAt = Utc(2026, 3, 23, 12); // Monday, not yet due: only a job that is not due keeps its schedule untouched

        var (job, refusal) = JobChanges.RunNow(before, Now, orgPaused: false);

        refusal.ShouldBeNull();
        job!.Run.ShouldNotBeNull();
        job.Run!.RunId.ShouldBe(JobIds.ManualRunId(job, Now));
        job.Run.RunId.ShouldNotBe(JobIds.RunId(job, Now, 0));
        job.Run.DueAt.ShouldBe(Now);
        job.Run.ClaimedAt.ShouldBe(Now);
        job.Run.ClaimedFirstAt.ShouldBe(Now);
        job.Run.TurnId.ShouldBeNull();
        job.NextRunAt.ShouldBe(Utc(2026, 3, 23, 12));
        job.State.ShouldBe(JobState.On);
    }

    [Fact]
    public void run_now_on_a_due_job_takes_the_due_run_as_a_claim_would_and_moves_the_next_run_on()
    {
        var due = AJob(); // due Monday 9 March 12:00 UTC, never claimed

        var (job, refusal) = JobChanges.RunNow(due, Now, orgPaused: false);

        refusal.ShouldBeNull();
        job!.Run.ShouldNotBeNull();
        job.Run!.RunId.ShouldBe(JobIds.RunId(job, Utc(2026, 3, 9, 12), 0), "the id the tick's claim would have given the same due run");
        job.Run.DueAt.ShouldBe(Utc(2026, 3, 9, 12));
        job.Run.ClaimedAt.ShouldBe(Now);
        job.Run.ClaimedFirstAt.ShouldBe(Now);
        job.NextRunAt.ShouldBe(Utc(2026, 3, 23, 12), "the Monday after now, as a claim would set it");
    }

    [Fact]
    public void run_now_on_a_due_one_shot_takes_its_run_and_leaves_it_no_next_time()
    {
        var once = AJob();
        once.Schedule = new JobSchedule(null, Utc(2026, 3, 9, 12));

        var (job, refusal) = JobChanges.RunNow(once, Now, orgPaused: false);

        refusal.ShouldBeNull();
        job!.NextRunAt.ShouldBeNull("a one-shot whose run is taken has no time left");
        job.Run!.RunId.ShouldBe(JobIds.RunId(job, Utc(2026, 3, 9, 12), 0));
    }

    [Fact]
    public void run_now_refuses_when_jobs_are_paused_for_everyone()
    {
        var (job, refusal) = JobChanges.RunNow(AJob(), Now, orgPaused: true);

        job.ShouldBeNull();
        refusal.ShouldBe("Jobs are paused for everyone.");
    }

    [Fact]
    public void run_now_refuses_a_job_that_is_already_running()
    {
        var running = AJob();
        running.Run = new JobRun(Guid.NewGuid(), Utc(2026, 3, 20, 14), Utc(2026, 3, 20, 14), null, null);

        var (job, refusal) = JobChanges.RunNow(running, Now, orgPaused: false);

        job.ShouldBeNull();
        refusal.ShouldBe("It's already running.");
        running.Run.ClaimedAt.ShouldBe(Utc(2026, 3, 20, 14));
    }

    [Fact]
    public void run_now_refuses_a_paused_job_and_a_finished_one()
    {
        JobChanges.RunNow(AJob(JobState.Paused), Now, false).Refusal.ShouldBe("Resume it first.");
        JobChanges.RunNow(AJob(JobState.Done), Now, false).Refusal.ShouldBe("That job has already run. Make a new one to run it again.");
    }

    [Fact]
    public void run_now_says_the_org_switch_first()
    {
        // A paused, running job in a paused org: the switch is the reason that applies to everyone.
        var running = AJob(JobState.Paused);
        running.Run = new JobRun(Guid.NewGuid(), Utc(2026, 3, 20, 14), Utc(2026, 3, 20, 14), null, null);

        JobChanges.RunNow(running, Now, orgPaused: true).Refusal.ShouldBe("Jobs are paused for everyone.");
        // ...then a run in progress, then the pause.
        JobChanges.RunNow(running, Now, orgPaused: false).Refusal.ShouldBe("It's already running.");
    }
}
