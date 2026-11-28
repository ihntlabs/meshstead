using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox;

/// <summary>
/// Runs the nightly workspace backups (<see cref="WorkspaceBackups"/>) at <see cref="SandboxSettings.BackupHour"/>:30, the sandbox's
/// local time (the container is given the host's <c>/etc/localtime</c>). Registered with the microVM runner only, after it, so it uses
/// the backend the runner's start made. A missed night (the service down at that hour) is not caught up: a catch-up at a restart in
/// the day would freeze machines people are working in. A night that throws is logged and the next one still runs.
/// </summary>
sealed class BackupScheduler(MicroVmSandboxRunner runner, IOptions<SandboxSettings> options, TimeProvider time, ILogger<BackupScheduler> log)
    : BackgroundService
{
    /// <summary>The minute past <see cref="SandboxSettings.BackupHour"/> the nights run at.</summary>
    public const int Minute = 30;

    /// <summary>
    /// The next local <paramref name="hour"/>:30 strictly after <paramref name="now"/>, in <paramref name="zone"/>: a time that does not
    /// exist that day (spring forward) moves to the first valid instant after it; one that happens twice (fall back) is its first.
    /// </summary>
    public static DateTimeOffset NextRun(DateTimeOffset now, TimeZoneInfo zone, int hour)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        for (var day = DateOnly.FromDateTime(local.DateTime); ; day = day.AddDays(1))
        {
            var at = At(day, hour, zone);
            if (at > now) return at;
        }
    }

    private static DateTimeOffset At(DateOnly day, int hour, TimeZoneInfo zone)
    {
        var wall = day.ToDateTime(new TimeOnly(hour, Minute));
        if (zone.IsInvalidTime(wall))
        {
            // The gap's end: the first wall time after it that exists.
            while (zone.IsInvalidTime(wall)) wall = wall.AddMinutes(1);
            return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
        }
        if (zone.IsAmbiguousTime(wall))
        {
            var offsets = zone.GetAmbiguousTimeOffsets(wall);
            return new DateTimeOffset(wall, offsets.Max());
        }
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        var settings = options.Value;
        var backups = runner.Backend.Backups;
        try
        {
            backups.Start();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Workspace backups could not start: {ExceptionType}", e.GetType().Name);
            return;
        }
        log.LogInformation("Workspace backups run nightly at {Hour:00}:{Minute:00} ({Zone})", settings.BackupHour, Minute, TimeZoneInfo.Local.Id);
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var next = NextRun(time.GetUtcNow(), TimeZoneInfo.Local, settings.BackupHour);
                var wait = next - time.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, time, stopping);
                var night = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(next, TimeZoneInfo.Local).DateTime);
                try
                {
                    await backups.RunNightAsync(night, stopping);
                }
                catch (Exception e) when (!stopping.IsCancellationRequested)
                {
                    log.LogWarning("A night of workspace backups failed: {ExceptionType}", e.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }
}
