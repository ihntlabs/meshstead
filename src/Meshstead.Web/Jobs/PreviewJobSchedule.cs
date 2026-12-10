using Meshstead.Jobs;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Jobs;

public sealed record PreviewScheduleInput(string? Cron, string? Once, string? TimeZone);

public sealed record SchedulePreviewView(
    bool Valid,
    string? Description,
    IReadOnlyList<DateTimeOffset> NextRuns,
    string? Error);

public static class PreviewJobScheduleEndpoint
{
    [WolverinePost("/api/jobs/preview-schedule")]
    public static SchedulePreviewView Post(
        PreviewScheduleInput? input,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        if (input is null)
            return new SchedulePreviewView(false, null, [], "Schedule is required.");

        var zone = !string.IsNullOrWhiteSpace(input.TimeZone)
            ? input.TimeZone.Trim()
            : (!string.IsNullOrWhiteSpace(caller.TimeZone) ? caller.TimeZone : "UTC");

        var now = clock.GetUtcNow();
        var (schedule, refusal) = JobInputValidation.ParseSchedule(input.Cron, input.Once, zone, now);
        if (refusal is not null || schedule is null)
            return new SchedulePreviewView(false, null, [], refusal ?? "Invalid schedule.");

        return new SchedulePreviewView(
            true,
            JobTimes.Describe(schedule, zone),
            JobTimes.NextThree(schedule, zone, now),
            null);
    }
}
