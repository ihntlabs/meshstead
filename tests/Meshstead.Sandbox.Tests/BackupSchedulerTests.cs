using Meshstead.Sandbox.MicroVm;

namespace Meshstead.Sandbox.Tests;

/// <summary>When the nightly workspace backups run: the next local hour:30 that exists, once a night, across daylight saving.</summary>
public sealed class BackupSchedulerTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static DateTimeOffset At(int year, int month, int day, int hour, int minute, TimeSpan offset) => new(year, month, day, hour, minute, 0, offset);

    [Fact]
    public void An_ordinary_day_runs_at_half_past_the_hour_today_or_tomorrow()
    {
        BackupScheduler.NextRun(At(2026, 11, 28, 2, 0, TimeSpan.Zero), London, 3).ShouldBe(At(2026, 11, 28, 3, 30, TimeSpan.Zero));
        BackupScheduler.NextRun(At(2026, 11, 28, 4, 0, TimeSpan.Zero), London, 3).ShouldBe(At(2026, 11, 29, 3, 30, TimeSpan.Zero));
        // Exactly at the run time: the next one (a run that just finished is not repeated by a restart).
        BackupScheduler.NextRun(At(2026, 11, 28, 3, 30, TimeSpan.Zero), London, 3).ShouldBe(At(2026, 11, 29, 3, 30, TimeSpan.Zero));
    }

    [Fact]
    public void Daylight_saving_neither_skips_nor_doubles_a_night()
    {
        // Spring forward (29 March 2026, 01:00 GMT becomes 02:00 BST): 01:30 does not exist; the first valid instant after it.
        var spring = BackupScheduler.NextRun(At(2026, 3, 29, 0, 0, TimeSpan.Zero), London, 1);
        spring.ShouldBe(At(2026, 3, 29, 2, 0, TimeSpan.FromHours(1)));
        // Fall back (25 October 2026, 02:00 BST becomes 01:00 GMT): 01:30 happens twice; the first, and once only.
        var first = BackupScheduler.NextRun(At(2026, 10, 25, 0, 0, TimeSpan.FromHours(1)), London, 1);
        first.ShouldBe(At(2026, 10, 25, 1, 30, TimeSpan.FromHours(1)));
        BackupScheduler.NextRun(first, London, 1).ShouldBe(At(2026, 10, 26, 1, 30, TimeSpan.Zero));
        // Started between the two 01:30s: the second is not a new night.
        BackupScheduler.NextRun(At(2026, 10, 25, 1, 45, TimeSpan.FromHours(1)), London, 1).ShouldBe(At(2026, 10, 26, 1, 30, TimeSpan.Zero));
    }
}
