using Meshstead.Scheduling;

namespace Meshstead.Core.Tests.Jobs;

/// <summary>
/// A run's ids are derived, so a redelivered or retried step finds its own earlier work instead of doing it twice. The literals
/// pin the derivation (SHA-256 of a tagged string, version 8): changing it would orphan the trigger of a run already under way.
/// </summary>
public class JobIdsTests
{
    private static readonly Job AJob = new() { Id = Guid.Parse("33333333-3333-3333-3333-333333333333") };
    private static readonly DateTimeOffset Due = new(2026, 3, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void the_ids_of_a_run_are_pinned()
    {
        var run = JobIds.RunId(AJob, Due, 0);

        run.ShouldBe(Guid.Parse("93791e88-3170-81d1-a00c-d33cd8063a90"));
        JobIds.ManualRunId(AJob, Due).ShouldBe(Guid.Parse("c42188dc-caae-8758-859d-5edde13ec66d"));
        JobIds.TriggerId(run).ShouldBe(Guid.Parse("5c2a9fad-671a-8b3f-9f0d-3a677774137c"));
        JobIds.BriefsThreadId(run).ShouldBe(Guid.Parse("444538fa-4293-8fa6-bec2-f88479f6e362"));
        JobIds.CheckArtifactId(new TurnId(Guid.Parse("55555555-5555-5555-5555-555555555555"))).ShouldBe(Guid.Parse("13e0d3b0-5c0f-82e0-9993-5a3482b375f3"));
    }

    [Fact]
    public void a_retry_a_later_due_time_and_another_job_each_get_their_own_run()
    {
        JobIds.RunId(AJob, Due, 1).ShouldBe(Guid.Parse("f651492f-2b06-8f0e-b246-13d50f49624e"));
        JobIds.RunId(AJob, Due.AddHours(1), 0).ShouldBe(Guid.Parse("2ff55900-acf5-861d-b648-5ffd44e72a1a"));
        JobIds.RunId(new Job { Id = Guid.Parse("44444444-4444-4444-4444-444444444444") }, Due, 0)
            .ShouldBe(Guid.Parse("1ae39b55-8003-8984-a80b-76c1ded9f78b"));
    }

    [Fact]
    public void the_same_due_time_in_another_offset_is_the_same_run()
    {
        // 08:00 in New York in daylight time is the same instant as 12:00Z: a run is identified by the moment, not how it is written.
        JobIds.RunId(AJob, new DateTimeOffset(2026, 3, 9, 8, 0, 0, TimeSpan.FromHours(-4)), 0).ShouldBe(JobIds.RunId(AJob, Due, 0));
    }

    [Fact]
    public void ids_made_from_one_value_are_kept_apart_by_what_they_are_for()
    {
        var run = JobIds.RunId(AJob, Due, 0);

        new[] { run, JobIds.TriggerId(run), JobIds.BriefsThreadId(run), JobIds.ManualRunId(AJob, Due) }.Distinct().Count().ShouldBe(4);
    }
}
