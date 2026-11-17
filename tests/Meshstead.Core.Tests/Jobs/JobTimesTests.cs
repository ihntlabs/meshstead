using Meshstead.Jobs;

namespace Meshstead.Core.Tests.Jobs;

/// <summary>A schedule is read in its owner's zone, runs strictly after "now", and never runs faster than the floor.</summary>
public class JobTimesTests
{
    private const string NewYork = "America/New_York";

    // A Tuesday, in standard time; no daylight-saving change within a week of it.
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);

    private static JobSchedule Cron(string expr) => new(expr, null);
    private static DateTimeOffset Utc(int y, int mo, int d, int h, int mi = 0, int s = 0) => new(y, mo, d, h, mi, s, TimeSpan.Zero);

    [Fact]
    public void monday_at_8_in_new_york_is_13_utc_then_12_utc_after_daylight_saving()
    {
        // Daylight saving began on Sunday 2026-03-08: Monday the 2nd is 08:00 EST (13:00Z), Monday the 9th is 08:00 EDT (12:00Z).
        var schedule = Cron("0 8 * * 1");
        var from = Utc(2026, 3, 1, 0);

        JobTimes.NextThree(schedule, NewYork, from).ShouldBe([Utc(2026, 3, 2, 13), Utc(2026, 3, 9, 12), Utc(2026, 3, 16, 12)]);

        // Control: the same expression in UTC does not move.
        JobTimes.Next(schedule, "UTC", from).ShouldBe(Utc(2026, 3, 2, 8));
    }

    [Fact]
    public void next_is_strictly_after_now_so_missed_runs_run_once()
    {
        var schedule = Cron("0 8 * * 1");

        // Exactly on a run time, the next one is the following week's, not the same instant.
        JobTimes.Next(schedule, NewYork, Utc(2026, 3, 2, 13)).ShouldBe(Utc(2026, 3, 9, 12));
        // Control: one second earlier, that instant is the next.
        JobTimes.Next(schedule, NewYork, Utc(2026, 3, 2, 12, 59, 59)).ShouldBe(Utc(2026, 3, 2, 13));
        // Three Mondays missed (Mar 9, 16, 23): from Wednesday the 25th there is one next run, not a backlog.
        JobTimes.NextThree(schedule, NewYork, Utc(2026, 3, 25, 0)).First().ShouldBe(Utc(2026, 3, 30, 12));
    }

    [Theory]
    [InlineData("*/4 9-17 * * 1-5")]
    [InlineData("0,3 0 1 * *")] // two runs three minutes apart, once a month: only a scan that reaches the 1st sees it
    [InlineData("0,3 0 29 2 *")] // the same, once every four years: only a scan that starts from the first run (2028-02-29) sees it
    [InlineData("* * * * *")]
    public void a_cadence_under_five_minutes_is_refused(string cron)
    {
        var (schedule, refusal) = JobTimes.Parse(cron, null, NewYork, Now);

        schedule.ShouldBeNull();
        refusal.ShouldBe("A job can't run more often than every 5 minutes.");
    }

    [Fact]
    public void a_cadence_is_measured_in_the_owners_zone()
    {
        // On Sunday 2027-03-14 clocks in New York go from 02:00 to 03:00: 01:59 EST (06:59Z) is followed by 03:00 EDT (07:00Z), one
        // real minute later. Read in UTC the same expression is never closer than 59 minutes.
        var (schedule, refusal) = JobTimes.Parse("0,59 1,3 * * *", null, NewYork, Now);

        schedule.ShouldBeNull();
        refusal.ShouldBe("A job can't run more often than every 5 minutes.");

        // Control: in a zone with no such change it is accepted.
        JobTimes.Parse("0,59 1,3 * * *", null, "UTC", Now).Refusal.ShouldBeNull();
    }

    [Fact]
    public void a_cadence_of_exactly_five_minutes_is_accepted()
    {
        var (schedule, refusal) = JobTimes.Parse("*/5 9-17 * * 1-5", null, NewYork, Now);

        refusal.ShouldBeNull();
        schedule.ShouldBe(new JobSchedule("*/5 9-17 * * 1-5", null));
    }

    [Theory]
    [InlineData("0 0 8 * * 1", "America/New_York", "A schedule has five fields: minute, hour, day of month, month and day of week.")]
    [InlineData("@daily", "America/New_York", "A schedule has five fields: minute, hour, day of month, month and day of week.")]
    [InlineData("61 8 * * *", "America/New_York", "That schedule isn't one a job can use.")]
    [InlineData("0 8 * * 1", "Mars/Olympus", "Unknown time zone 'Mars/Olympus'.")]
    [InlineData("0 8 * * 1", "", "Unknown time zone ''.")]
    [InlineData("0 8 * * 1", "../etc/passwd", "Unknown time zone '../etc/passwd'.")]
    [InlineData("0 0 31 2 *", "America/New_York", "That schedule never happens.")]
    public void six_field_cron_and_unknown_zones_are_refused(string cron, string zone, string expected)
    {
        var (schedule, refusal) = JobTimes.Parse(cron, null, zone, Now);

        schedule.ShouldBeNull();
        refusal.ShouldBe(expected);
    }

    [Fact]
    public void neither_or_both_of_a_cron_and_a_date_are_refused()
    {
        var once = new DateTimeOffset(2026, 11, 24, 7, 0, 0, TimeSpan.Zero);

        JobTimes.Parse(null, null, NewYork, Now).Refusal.ShouldBe("Give either a repeating schedule or one date and time.");
        JobTimes.Parse("0 8 * * 1", once, NewYork, Now).Refusal.ShouldBe("Give either a repeating schedule or one date and time.");
    }

    [Fact]
    public void a_past_once_is_refused()
    {
        // The clock reading is the owner's wall time (the offset is ignored): 09:00 on the 10th has passed.
        var (schedule, refusal) = JobTimes.Parse(null, new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero), NewYork, Now);

        schedule.ShouldBeNull();
        refusal.ShouldBe("That time has already passed.");

        // Control: a week ahead is accepted, kept as the UTC instant of 07:00 in New York (12:00Z).
        var ahead = JobTimes.Parse(null, new DateTimeOffset(2026, 11, 24, 7, 0, 0, TimeSpan.Zero), NewYork, Now);
        ahead.Refusal.ShouldBeNull();
        ahead.Schedule.ShouldBe(new JobSchedule(null, Utc(2026, 11, 24, 12)));
    }

    [Fact]
    public void a_once_in_the_skipped_daylight_hour_is_refused()
    {
        // Clocks in New York went from 02:00 to 03:00 on 2026-03-08: 02:30 never happened.
        var before = Utc(2026, 3, 1, 0);
        var (schedule, refusal) = JobTimes.Parse(null, new DateTimeOffset(2026, 3, 8, 2, 30, 0, TimeSpan.Zero), NewYork, before);

        schedule.ShouldBeNull();
        refusal.ShouldBe("That time doesn't exist on that day in America/New_York.");

        // Controls: the minutes either side exist (01:30 EST = 06:30Z, 03:30 EDT = 07:30Z).
        JobTimes.Parse(null, new DateTimeOffset(2026, 3, 8, 1, 30, 0, TimeSpan.Zero), NewYork, before).Schedule!.Once.ShouldBe(Utc(2026, 3, 8, 6, 30));
        JobTimes.Parse(null, new DateTimeOffset(2026, 3, 8, 3, 30, 0, TimeSpan.Zero), NewYork, before).Schedule!.Once.ShouldBe(Utc(2026, 3, 8, 7, 30));
    }

    [Fact]
    public void an_hour_that_happens_twice_runs_at_its_first_occurrence()
    {
        // 01:30 on 2026-11-01 in New York happens as 01:30 EDT (05:30Z) and again as 01:30 EST (06:30Z). The reminder is once.
        var (schedule, refusal) = JobTimes.Parse(null, new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.Zero), NewYork, Utc(2026, 10, 1, 0));

        refusal.ShouldBeNull();
        schedule!.Once.ShouldBe(Utc(2026, 11, 1, 5, 30));
    }

    [Fact]
    public void a_once_is_next_until_it_is_spent()
    {
        var schedule = new JobSchedule(null, Utc(2026, 11, 24, 12));

        JobTimes.Next(schedule, NewYork, Utc(2026, 11, 24, 11, 59, 59)).ShouldBe(Utc(2026, 11, 24, 12));
        JobTimes.Next(schedule, NewYork, Utc(2026, 11, 24, 12)).ShouldBeNull();
        JobTimes.NextThree(schedule, NewYork, Utc(2026, 11, 24, 12)).ShouldBeEmpty();
        JobTimes.NextThree(schedule, NewYork, Utc(2026, 11, 20, 0)).ShouldBe([Utc(2026, 11, 24, 12)]);
    }

    [Theory]
    [InlineData("0 8 * * 1", "Mondays at 8:00 · America/New_York")]
    [InlineData("0 8 * * 7", "Sundays at 8:00 · America/New_York")]
    [InlineData("30 13 * * 0", "Sundays at 13:30 · America/New_York")]
    [InlineData("0 8 * * *", "Every day at 8:00 · America/New_York")]
    [InlineData("5 9 * * 1-5", "Weekdays at 9:05 · America/New_York")]
    [InlineData("0 8 * * 1,3", "Mondays and Wednesdays at 8:00 · America/New_York")]
    [InlineData("0 18 * * 5,1,3", "Mondays, Wednesdays and Fridays at 18:00 · America/New_York")]
    [InlineData("*/5 * * * *", "Every 5 minutes · America/New_York")]
    [InlineData("*/15 * * * *", "Every 15 minutes · America/New_York")]
    [InlineData("*/30 9-17 * * 1,3", "Every 30 minutes from 9:00 to 17:59 on Mondays and Wednesdays · America/New_York")]
    [InlineData("*/10 9-17 * * *", "Every 10 minutes from 9:00 to 17:59 · America/New_York")]
    [InlineData("*/10 9-17 * * 1-5", "Every 10 minutes from 9:00 to 17:59 on weekdays · America/New_York")]
    [InlineData("0 7 24 * *", "On day 24 of each month at 7:00 · America/New_York")]
    public void describe_reads_mondays_at_8(string cron, string expected) =>
        JobTimes.Describe(Cron(cron), NewYork).ShouldBe(expected);

    [Fact]
    public void describe_reads_a_once_in_the_owners_clock()
    {
        // 12:00Z on 2026-11-24 is 07:00 in New York.
        JobTimes.Describe(new JobSchedule(null, Utc(2026, 11, 24, 12)), NewYork).ShouldBe("Once, on 24 Nov 2026 at 7:00 · America/New_York");
    }

    [Theory]
    [InlineData("0,3 0 1 * *")]
    [InlineData("0 */2 * * *")]
    [InlineData("0 8 1-7 * 1")]
    [InlineData("0 8 * 3 *")]
    public void describe_falls_back_to_the_expression(string cron) =>
        JobTimes.Describe(Cron(cron), NewYork).ShouldBe($"on the schedule `{cron}` · America/New_York");
}
