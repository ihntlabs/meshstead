using System.Globalization;
using Meshstead.Jobs;

namespace Meshstead.Web.Jobs;

/// <summary>
/// What a run last did, as the page shows it: <paramref name="Outcome"/> is one of <see cref="JobOutcomes"/>, <paramref name="LateSeconds"/>
/// how long after its due time it ran (0 when it was not late), and <paramref name="Reason"/> the plain sentence the engine stored for
/// a run that did not do its work (never text from a page or a model).
/// </summary>
public sealed record JobLastView(string Outcome, DateTimeOffset RanAt, int LateSeconds, string? Reason,
    Guid? RoomId = null, Guid? ThreadId = null, Guid? MessageId = null, long TokensUsed = 0, DateTimeOffset? EndedAt = null);

/// <summary>
/// One job as a person's page shows it. Only what the page shows: never the instruction, the check or its script. <paramref name="State"/>
/// is <c>on</c>, <c>paused</c> or <c>done</c>; <paramref name="Running"/> says a run is under way. <paramref name="NextRunAt"/> is the stored
/// next run: for a job that was due when jobs were paused for everyone, and so was given back, it is still the time it was due. The
/// three <c>Can</c> flags are what the routes would accept for the job as it is now. <paramref name="ResumeRefusal"/> is
/// <see cref="JobChanges.TimePassed"/> for a paused one-shot that cannot be resumed, else null. <paramref name="TimeZone"/> is the
/// zone the job's schedule is in (and the page's times are shown in, so a time and its schedule agree).
/// </summary>
public sealed record WaitingJobApproval(DateTimeOffset RequestedAt, Guid RoomId, Guid ThreadId);

public sealed record JobArrivalView(
    JobArrivalSource Source,
    JobArrivalMode Mode,
    Guid? AccountId,
    string? Folder,
    string? FromFilter,
    string? SubjectFilter,
    bool UnreadOnly,
    int LookaheadHours,
    int PollIntervalMinutes,
    DateTimeOffset? LastCheckedAt,
    Guid? WebhookId = null,
    string? WebhookName = null,
    string? EventFilter = null)
{
    public static JobArrivalView Of(JobArrivalTrigger a, string? webhookName = null) => new(
        a.Source, a.Mode, a.AccountId, a.Folder, a.FromFilter, a.SubjectFilter,
        a.UnreadOnly, a.LookaheadHours, a.PollIntervalMinutes, a.LastCheckedAt,
        a.WebhookId, webhookName, a.EventFilter);
}

public sealed record JobRow(Guid Id, string Name, string Agent, string Schedule, string TimeZone, string State, string? PausedWhy, bool Running,
    DateTimeOffset? NextRunAt, JobLastView? Last, long TokensToday, bool CanPause, bool CanResume, string? ResumeRefusal, bool CanRunNow,
    bool Notify, DateTimeOffset? WaitingForApprovalSince = null, Guid? WaitingRoomId = null, Guid? WaitingThreadId = null,
    bool Yolo = false, IReadOnlyList<string>? Secrets = null, Guid? TargetRoomId = null, string? TargetRoomName = null,
    bool DenyAndCarryOn = false, JobArrivalView? Arrival = null, bool AllowCodeShip = false);

/// <summary>The caller's jobs, by name, with the org's switch and the day's token budget each job is held to.</summary>
public sealed record JobRows(bool JobsPaused, long DailyTokens, IReadOnlyList<JobRow> Jobs);

public static class JobRowView
{
    public static JobRows Of(IReadOnlyList<Job> jobs, bool jobsPaused, long dailyTokens, DateTimeOffset now,
        IReadOnlyDictionary<Guid, WaitingJobApproval>? waiting = null,
        IReadOnlyDictionary<Guid, string>? targetRoomNames = null,
        IReadOnlyDictionary<Guid, string>? webhookNames = null) =>
        new(jobsPaused, dailyTokens, [.. jobs.Select(j => Of(
            j,
            jobsPaused,
            now,
            waiting is not null && waiting.TryGetValue(j.Id, out var w) ? w : null,
            j.TargetRoomId is { } tid && targetRoomNames is not null && targetRoomNames.TryGetValue(tid, out var rn) ? rn : null,
            j.Arrival?.WebhookId is { } wid && webhookNames is not null && webhookNames.TryGetValue(wid, out var wn) ? wn : null))]);

    public static JobRow Of(Job job, bool jobsPaused, DateTimeOffset now, WaitingJobApproval? waiting = null, string? targetRoomName = null, string? webhookName = null) => new(
        job.Id, job.Name, job.Agent, JobTimes.Describe(job), job.TimeZone,
        job.State.ToString().ToLower(CultureInfo.InvariantCulture), job.State == JobState.Paused ? job.PausedWhy : null,
        Running: job.Run is not null, job.NextRunAt,
        job.Last is { } last ? new JobLastView(
            last.Outcome, last.RanAt, Late(last), last.Error,
            last.RoomId, last.ThreadId, last.MessageId, last.TokensUsed, last.EndedAt) : null,
        // Only today's, in the job's own zone: yesterday's count is not today's.
        TokensToday: job.TokensDay == JobRuns.Today(job, now) ? job.TokensToday : 0,
        // What JobChanges would accept (the endpoint tests hold each flag to its route).
        CanPause: job.State == JobState.On,
        CanResume: job.State == JobState.Paused && !SpentOneShot(job, now),
        ResumeRefusal: job.State == JobState.Paused && SpentOneShot(job, now) ? JobChanges.TimePassed : null,
        CanRunNow: !jobsPaused && job.State == JobState.On && job.Run is null && job.Arrival?.Source != JobArrivalSource.Webhook,
        Notify: job.Notify,
        WaitingForApprovalSince: waiting?.RequestedAt,
        WaitingRoomId: waiting?.RoomId,
        WaitingThreadId: waiting?.ThreadId,
        Yolo: job.Yolo,
        Secrets: job.Secrets is { Count: > 0 } ? [.. job.Secrets] : [],
        TargetRoomId: job.TargetRoomId,
        TargetRoomName: targetRoomName,
        DenyAndCarryOn: job.DenyAndCarryOn,
        Arrival: job.Arrival is { } arrival ? JobArrivalView.Of(arrival, webhookName) : null,
        AllowCodeShip: job.AllowCodeShip);

    private static bool SpentOneShot(Job job, DateTimeOffset now) =>
        job.Schedule.Once is not null && JobTimes.Next(job.Schedule, job.TimeZone, now) is null;

    private static int Late(JobLast last) => (int)Math.Max(0, (last.RanAt - last.DueAt).TotalSeconds);
}
