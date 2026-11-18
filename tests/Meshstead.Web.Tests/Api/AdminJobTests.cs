using System.Text.Json;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Marten.Services;
using Meshstead.Rooms;
using Wolverine;
using Wolverine.Tracking;
using Bobcat;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The admin's table of the org's jobs (<c>GET /api/admin/jobs</c>, authority slice 1, Task 6; owner's ruling 2026-11-17 on decision 5):
/// every job in the caller's org with its operating facts and none of what a job is. Read only. The facts: the job's id, whose it is,
/// the agent, state, schedule in words, time zone, next run, last run (how it ended, when, how late) and tokens today, and whether it can
/// be paused. Never its name, instruction, check, script, output, the reason it last failed or paused, or which chat it posts in.
/// </summary>
[BobcatFeature("The admin's view and pause of the org's jobs")]
[Collection("meshstead")]
public class AdminJobTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly DateTimeOffset MondayAt8NewYork = JobTestData.MondayAt8NewYork;
    private static readonly DateTimeOffset NextMondayAt8NewYork = JobTestData.NextMondayAt8NewYork;

    /// <summary>A Wednesday in the middle of the day in New York (UTC 12:00), between two Monday runs.</summary>
    private static readonly DateTimeOffset Wednesday = new(2030, 11, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly WednesdayDay = new(2030, 11, 27);

    private static readonly string[] RowKeys =
        ["id", "owner", "ownerName", "agent", "state", "running", "schedule", "timeZone", "nextRunAt", "last", "tokensToday", "canPause"];
    private static readonly string[] LastKeys = ["outcome", "ranAt", "lateSeconds"];

    private async Task<(int Status, string Body)> GetAsync(Guid person)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/admin/jobs"); s.IgnoreStatusCode(); });
        return (r.Context.Response.StatusCode, await r.ReadAsTextAsync());
    }

    private async Task<(JsonElement[] Rows, string Body)> ListAsync(Guid person)
    {
        var (status, body) = await GetAsync(person);
        status.ShouldBe(200, body);
        return (JsonDocument.Parse(body).RootElement.EnumerateArray().ToArray(), body);
    }

    private static JsonElement RowOf(JsonElement[] rows, Guid id) => rows.Single(r => r.GetProperty("id").GetGuid() == id);

    /// <summary>A job as the weekly one but with its tokens counted for <see cref="WednesdayDay"/>.</summary>
    private static Job WithTokens(Job job, long tokens, DateOnly? day = null)
    {
        job.TokensToday = tokens;
        job.TokensDay = day ?? WednesdayDay;
        return job;
    }

    private static Job Owned(Job job, Guid owner)
    {
        job.Owner = owner;
        return job;
    }

    // ---------------------------------------------------------------- What the row holds

    [Fact]
    public async Task the_admin_job_list_holds_the_operating_facts_and_nothing_else()
    {
        // Given a weekly job of member A's that ran on Monday and spent tokens today, and a one-time job that is done
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var weekly = WithTokens(JobTestData.Weekly(w), 1200);
        weekly.NextRunAt = NextMondayAt8NewYork;
        weekly.Last = new JobLast(MondayAt8NewYork, MondayAt8NewYork.AddMinutes(3), JobOutcomes.Posted, Guid.NewGuid(), null);
        var onceAt = Wednesday.AddDays(-1);
        var done = new Job
        {
            Id = Guid.NewGuid(), OrgId = w.Org, Owner = w.MemberA, Agent = SkillWorld.Agent, Name = "Reminder",
            Schedule = new JobSchedule(null, onceAt), TimeZone = "America/New_York", Instruction = "Remind me.",
            State = JobState.Done, DoneAt = onceAt, NextRunAt = null,
        };
        await f.InsertJobsAsync(weekly, done);

        // When the admin reads the org's job list
        var (rows, _) = await ListAsync(w.Admin);

        // Then each row holds exactly the operating facts, its schedule worded as the owner's own page words it
        rows.Length.ShouldBe(2);
        foreach (var row in rows) row.EnumerateObject().Select(p => p.Name).ShouldBe(RowKeys, "exactly these properties, in this order");
        var w1 = RowOf(rows, weekly.Id);
        w1.GetProperty("last").EnumerateObject().Select(p => p.Name).ShouldBe(LastKeys);
        w1.GetProperty("owner").GetGuid().ShouldBe(w.MemberA);
        w1.GetProperty("ownerName").GetString().ShouldBe("Member A");
        w1.GetProperty("agent").GetString().ShouldBe(SkillWorld.Agent);
        w1.GetProperty("state").GetString().ShouldBe("on");
        w1.GetProperty("running").GetBoolean().ShouldBeFalse();
        w1.GetProperty("timeZone").GetString().ShouldBe("America/New_York");
        w1.GetProperty("nextRunAt").GetDateTimeOffset().ShouldBe(NextMondayAt8NewYork);
        w1.GetProperty("last").GetProperty("outcome").GetString().ShouldBe("posted");
        w1.GetProperty("last").GetProperty("ranAt").GetDateTimeOffset().ShouldBe(MondayAt8NewYork.AddMinutes(3));
        w1.GetProperty("last").GetProperty("lateSeconds").GetInt32().ShouldBe(180);
        w1.GetProperty("tokensToday").GetInt64().ShouldBe(1200);
        w1.GetProperty("canPause").GetBoolean().ShouldBeTrue();

        var d1 = RowOf(rows, done.Id);
        d1.GetProperty("state").GetString().ShouldBe("done");
        d1.GetProperty("canPause").GetBoolean().ShouldBeFalse();
        d1.GetProperty("nextRunAt").ValueKind.ShouldBe(JsonValueKind.Null);
        d1.GetProperty("last").ValueKind.ShouldBe(JsonValueKind.Null);
        d1.GetProperty("tokensToday").GetInt64().ShouldBe(0);

        // One formatter: the schedule is what the owner's own page words, for a repeating job and a one-time one.
        var mine = await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Get.Url("/api/jobs"); s.StatusCodeShouldBe(200); });
        var ownerRows = JsonDocument.Parse(await mine.ReadAsTextAsync()).RootElement.GetProperty("jobs").EnumerateArray().ToArray();
        foreach (var job in new[] { weekly, done })
        {
            var asOwnerSees = ownerRows.Single(r => r.GetProperty("id").GetGuid() == job.Id).GetProperty("schedule").GetString();
            RowOf(rows, job.Id).GetProperty("schedule").GetString().ShouldBe(asOwnerSees);
        }
        RowOf(rows, weekly.Id).GetProperty("schedule").GetString().ShouldBe("Mondays at 8:00 · America/New_York", "control: it is words, not the cron");
    }

    /// <summary>A job that is paused and a run under way read as such, and a paused job cannot be paused again.</summary>
    [Fact]
    public async Task a_paused_job_and_a_running_one_read_as_such()
    {
        // Given a job its owner paused, and a job whose run is under way
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var paused = JobTestData.Weekly(w);
        paused.State = JobState.Paused;
        paused.PausedBy = w.MemberA;
        paused.PausedWhy = "Paused on the Jobs page.";
        var running = JobTestData.Weekly(w);
        running.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, null, null, ClaimedFirstAt: MondayAt8NewYork);
        await f.InsertJobsAsync(paused, running);

        // When the admin reads the org's job list
        var (rows, _) = await ListAsync(w.Admin);

        // Then the paused one reads as paused and cannot be paused again, and the other as on and running
        var p = RowOf(rows, paused.Id);
        (p.GetProperty("state").GetString(), p.GetProperty("canPause").GetBoolean(), p.GetProperty("running").GetBoolean()).ShouldBe(("paused", false, false));
        var r = RowOf(rows, running.Id);
        (r.GetProperty("state").GetString(), r.GetProperty("canPause").GetBoolean(), r.GetProperty("running").GetBoolean()).ShouldBe(("on", true, true));
    }

    /// <summary>
    /// Markers in everything a job is: the body holds none. The error marker is on a failed run's stored reason, the pause marker on
    /// the reason it was paused. Nor does the body hold the id of the run's last message.
    /// </summary>
    [Fact]
    public async Task the_admin_job_list_never_holds_what_a_job_is()
    {
        // Given a paused job that failed, with a marker in its name, instruction, check, script, pause reason and error
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var lastMessage = Guid.NewGuid();
        var job = JobTestData.Weekly(w, "NAMEMARK-summary", "INSTRUCTIONMARK read the inbox");
        job.Check = new JobCheck(["https://example.test/CHECKMARK"], "SCRIPTMARK = 1");
        job.State = JobState.Paused;
        job.PausedBy = w.MemberA;
        job.PausedWhy = "PAUSEMARK the owner stopped it";
        job.Last = new JobLast(MondayAt8NewYork, MondayAt8NewYork.AddMinutes(1), JobOutcomes.Failed, lastMessage, "ERRORMARK the run broke");
        await f.InsertJobsAsync(job);

        // When the admin reads the org's job list
        var (rows, body) = await ListAsync(w.Admin);

        // Then the job is listed, and no marker and no id of the run's last message is in the body
        rows.Length.ShouldBe(1, "control: the job is listed");
        body.ShouldContain(job.Id.ToString(), customMessage: "control: it is the job's row");
        foreach (var marker in new[] { "NAMEMARK", "INSTRUCTIONMARK", "CHECKMARK", "SCRIPTMARK", "PAUSEMARK", "ERRORMARK" })
            body.ShouldNotContain(marker);
        body.ShouldNotContain(lastMessage.ToString());
        rows[0].GetProperty("last").GetProperty("outcome").GetString().ShouldBe("failed", "control: the run's outcome is told, its reason is not");
    }

    /// <summary>
    /// An admin who is also a member sees the same fields for a job in a room they are not in, and for their own job: the route has
    /// one shape, whoever the admin is and wherever the job posts.
    /// </summary>
    [Fact]
    public async Task an_admin_who_is_also_a_member_sees_only_these_fields_of_a_job_in_a_room_they_are_not_in()
    {
        // Given a job of member B's in a room the admin is not in, and a job of the admin's own
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var others = JobTestData.Weekly(w, "OTHERNAMEMARK", "OTHERINSTRUCTIONMARK");
        others.Owner = w.MemberB;
        others.Last = new JobLast(MondayAt8NewYork, MondayAt8NewYork, JobOutcomes.Failed, null, "OTHERERRORMARK");
        var mine = Owned(JobTestData.Weekly(w, "OWNNAMEMARK", "OWNINSTRUCTIONMARK"), w.Admin);
        await f.InsertJobsAsync(others, mine);

        // When the admin reads the org's job list
        var (rows, body) = await ListAsync(w.Admin);

        // Then both rows have the same fields, and neither holds what its job is
        rows.Length.ShouldBe(2);
        foreach (var row in rows) row.EnumerateObject().Select(p => p.Name).ShouldBe(RowKeys);
        foreach (var marker in new[] { "OTHERNAMEMARK", "OTHERINSTRUCTIONMARK", "OTHERERRORMARK", "OWNNAMEMARK", "OWNINSTRUCTIONMARK" })
            body.ShouldNotContain(marker);
        RowOf(rows, others.Id).GetProperty("ownerName").GetString().ShouldBe("Member B");
    }

    [Fact]
    public async Task tokens_from_another_day_read_as_none()
    {
        // Given a job that spent tokens today and one that spent them yesterday
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var today = WithTokens(JobTestData.Weekly(w), 700);
        var yesterday = WithTokens(JobTestData.Weekly(w), 9_000, WednesdayDay.AddDays(-1));
        await f.InsertJobsAsync(today, yesterday);

        // When the admin reads the org's job list
        var (rows, _) = await ListAsync(w.Admin);

        // Then today's count is told, and yesterday's reads as none
        RowOf(rows, today.Id).GetProperty("tokensToday").GetInt64().ShouldBe(700, "control: today's count is told");
        RowOf(rows, yesterday.Id).GetProperty("tokensToday").GetInt64().ShouldBe(0);
    }

    [Fact]
    public async Task the_admin_job_list_is_the_callers_org_alone()
    {
        // Given a job in the admin's org and a job in another org
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var mine = JobTestData.Weekly(w);
        var elsewhere = JobTestData.Weekly(w);
        elsewhere.OrgId = Guid.NewGuid();
        elsewhere.Owner = Guid.NewGuid();
        await f.InsertJobsAsync(mine, elsewhere);

        // When the admin reads the org's job list
        var (rows, body) = await ListAsync(w.Admin);

        // Then only the org's own job is listed, and nothing of the other org's job is in the body
        rows.Select(r => r.GetProperty("id").GetGuid()).ShouldBe([mine.Id]);
        body.ShouldNotContain(elsewhere.Id.ToString());
        body.ShouldNotContain(elsewhere.Owner.ToString());
    }

    /// <summary>An owner who is gone is "Someone"; the list is still told.</summary>
    [Fact]
    public async Task a_job_whose_owner_is_gone_names_someone()
    {
        // Given a job whose owner is no longer anyone in the org
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var orphan = JobTestData.Weekly(w);
        orphan.Owner = Guid.NewGuid();
        await f.InsertJobsAsync(orphan);

        // When the admin reads the org's job list
        var (rows, _) = await ListAsync(w.Admin);

        // Then its owner is named Someone
        RowOf(rows, orphan.Id).GetProperty("ownerName").GetString().ShouldBe("Someone");
    }

    [Fact]
    public async Task the_list_is_ordered_by_tokens_then_owner_then_id()
    {
        // Given jobs that tie on tokens, of two owners whose names and ids sort opposite ways, and a job whose tokens are yesterday's
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        Job Make(Guid owner, long tokens, string id, long staleTokens = 0)
        {
            var j = Owned(WithTokens(JobTestData.Weekly(w), tokens), owner);
            j.Id = Guid.Parse(id);
            if (staleTokens > 0) (j.TokensToday, j.TokensDay) = (staleTokens, WednesdayDay.AddDays(-1));
            return j;
        }
        var top = Make(w.MemberB, 900, "00000000-0000-0000-0000-0000000000b1");
        var tieA2 = Make(w.MemberA, 500, "00000000-0000-0000-0000-0000000000a2");
        var tieA1 = Make(w.MemberA, 500, "00000000-0000-0000-0000-0000000000a1");
        // Member B's id sorts BEFORE Member A's: only the owner name puts B after A, so dropping that ordering turns this red.
        var tieB = Make(w.MemberB, 500, "00000000-0000-0000-0000-0000000000a0");
        // Yesterday's count sorts as none: this job's 5,000 is not today's.
        var stale = Make(w.MemberA, 0, "00000000-0000-0000-0000-0000000000c1", staleTokens: 5_000);
        await f.InsertJobsAsync(stale, tieB, tieA2, top, tieA1);

        // When the admin reads the org's job list
        var (rows, _) = await ListAsync(w.Admin);

        // Then the most tokens today come first, then the owner's name, then the id
        rows.Select(r => r.GetProperty("id").GetGuid()).ShouldBe([top.Id, tieA1.Id, tieA2.Id, tieB.Id, stale.Id]);
    }

    /// <summary>No job in the org: an empty list, not an error.</summary>
    [Fact]
    public async Task an_org_with_no_jobs_gets_an_empty_list()
    {
        // Given an org with no jobs
        var w = await f.SkillWorldAsync();

        // When the admin reads the org's job list
        var (rows, body) = await ListAsync(w.Admin);

        // Then the list is empty, not an error
        rows.ShouldBeEmpty();
        body.ShouldBe("[]");
    }

    // ---------------------------------------------------------------- Who may ask

    /// <summary>
    /// Only an admin of the org: a member, a guest and a person who is nobody in the org are 403, and no one signed in is 401, all by
    /// the admin policy before the endpoint runs (so a job's existence is told to no one else). Control: the admin is told.
    /// </summary>
    [Fact]
    public async Task only_an_admin_of_the_org_may_read_the_job_list()
    {
        // Given an org with a job
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        await f.InsertJobsAsync(JobTestData.Weekly(w, "NAMEMARK"));

        // When the admin, a member, a guest, a stranger and no one signed in each ask for the job list
        // Then the admin is told, every other caller is refused by the admin policy, and no refusal names the job
        (await GetAsync(w.Admin)).Status.ShouldBe(200, "control: the admin is told");
        foreach (var (who, person) in new[] { ("a member", w.MemberA), ("a guest", w.Guest), ("a stranger", Guid.NewGuid()) })
        {
            var (status, body) = await GetAsync(person);
            status.ShouldBe(403, who);
            body.ShouldNotContain("NAMEMARK");
        }
        var anonymous = await f.Host.Scenario(s => { s.Get.Url("/api/admin/jobs"); s.StatusCodeShouldBe(401); });
        (await anonymous.ReadAsTextAsync()).ShouldNotContain("NAMEMARK");
    }

    // ---------------------------------------------------------------- The pause (Task 7)

    /// <summary>Saturday before <see cref="MondayAt8NewYork"/>: the weekly job is on and not yet due.</summary>
    private static readonly DateTimeOffset Saturday = MondayAt8NewYork.AddDays(-2);

    private const string RepeatingNotice = "An admin paused Weekly summary. It won't run until it's resumed, which can be done on the Jobs page.";
    private const string OnceNotice =
        "An admin paused Reminder. It can be resumed on the Jobs page. If its time passes while it is paused, it won't run; a new one can be made instead.";

    private sealed record Paused(int Status, string Body, string? ContentType, ITrackedSession Tracked);

    /// <summary>The admin's pause of <paramref name="jobId"/>, as <paramref name="person"/>, waiting for everything it set going (the notice).</summary>
    private async Task<Paused> PauseAsync(Guid person, Guid jobId, bool exceptionsExpected = false)
    {
        (int Status, string Body, string? Type) reply = (0, "", null);
        var tracking = f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout);
        if (exceptionsExpected) tracking = tracking.DoNotAssertOnExceptionsDetected();
        var tracked = await tracking.ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url($"/api/admin/jobs/{jobId}/pause"); s.IgnoreStatusCode(); });
            reply = (r.Context.Response.StatusCode, await r.ReadAsTextAsync(), r.Context.Response.ContentType);
        }));
        return new Paused(reply.Status, reply.Body, reply.Type, tracked);
    }

    private async Task<ITrackedSession> InvokeAsync(object message) =>
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(message);

    /// <summary>Every message stored anywhere, of any author.</summary>
    private async Task<List<MessageRecord>> AllMessagesAsync()
    {
        await using var q = f.Query();
        return [.. await q.Query<MessageRecord>().ToListAsync()];
    }

    private async Task<List<MessageRecord>> JobMessagesAsync() => [.. (await AllMessagesAsync()).Where(m => m.AuthorKind == AuthorKind.Job)];

    private async Task<List<OrgAudit>> AuditAsync(Guid org)
    {
        await using var q = f.Query();
        return [.. await q.Query<OrgAudit>().Where(a => a.OrgId == org).ToListAsync()];
    }

    private async Task<Room> RoomAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Room>(id)).ShouldNotBeNull();
    }

    private async Task ChangeRoomAsync(Guid id, Action<Room> change)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var room = (await session.LoadAsync<Room>(id)).ShouldNotBeNull();
        change(room);
        session.Store(room);
        await session.SaveChangesAsync();
    }

    /// <summary>Member A's one-time job "Reminder", due at <paramref name="at"/>.</summary>
    private static Job Once(SkillWorld w, DateTimeOffset at) => new()
    {
        Id = Guid.NewGuid(), OrgId = w.Org, Owner = w.MemberA, Agent = SkillWorld.Agent, Name = "Reminder",
        Schedule = new JobSchedule(null, at), TimeZone = "America/New_York", Instruction = "Remind me.",
        State = JobState.On, NextRunAt = at,
    };

    /// <summary>
    /// The admin pauses member A's job: 204 with no body; the job is paused by the admin with the fixed sentence; member A's Briefs chat
    /// gets one notice (a job's notice, scoped to the room, with the job as its author); one audit row says who, whose and which job.
    /// </summary>
    [Fact]
    public async Task an_admin_pauses_a_members_job_and_its_owner_is_told()
    {
        // Given a weekly job of member A's, on and not yet due
        var w = await f.SkillWorldAsync();
        f.ClockAt(Saturday);
        var job = JobTestData.Weekly(w);
        await f.InsertJobsAsync(job);

        // When the admin pauses it
        var paused = await PauseAsync(w.Admin, job.Id);

        // Then the job is paused by the admin, member A's Briefs chat has one notice, and one audit row says who paused whose job
        (paused.Status, paused.Body).ShouldBe((204, ""));
        var after = await f.JobAsync(job.Id);
        (after.State, after.PausedBy, after.PausedWhy).ShouldBe((JobState.Paused, (Guid?)w.Admin, (string?)"Paused by an admin."));
        after.NextRunAt.ShouldBe(MondayAt8NewYork, "a pause keeps the schedule");

        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull("the notice made the owner's Briefs chat");
        var notice = (await JobMessagesAsync()).ShouldHaveSingleItem();
        (notice.ThreadId, notice.RoomId, notice.OrgId, notice.AuthorId).ShouldBe((briefs, w.PrivateA, w.Org, job.Id.ToString()));
        notice.Job.ShouldNotBeNull().Part.ShouldBe(JobPart.Notice);
        notice.Job.ActsFor.ShouldBe(w.MemberA);
        notice.Scope.ShouldBe(Scope.Room(new RoomId(w.PrivateA)).ToString());
        notice.Text.ShouldBe(RepeatingNotice);
        notice.Id.ShouldBe(JobIds.AdminPauseNoticeId(job.Id, paused.Tracked.Sent.SingleMessage<JobPausedByAdmin>().At));

        var audit = (await AuditAsync(w.Org)).ShouldHaveSingleItem();
        (audit.Kind, audit.Actor, audit.Subject, audit.JobId).ShouldBe((OrgAuditKind.JobPaused, w.Admin, (Guid?)w.MemberA, (Guid?)job.Id));
        audit.At.ShouldBe(paused.Tracked.Sent.SingleMessage<JobPausedByAdmin>().At, "the audit row and the notice are of one pause");
    }

    /// <summary>A repeating job's notice says it waits to be resumed; a one-time job's says that once its time passes it will not run.</summary>
    [Theory]
    [InlineData("repeating")]
    [InlineData("one-time")]
    public async Task the_notice_is_worded_by_the_kind_of_job(string kind)
    {
        // Given a repeating or a one-time job of member A's
        var w = await f.SkillWorldAsync();
        f.ClockAt(Saturday);
        var job = kind == "repeating" ? JobTestData.Weekly(w) : Once(w, MondayAt8NewYork);
        await f.InsertJobsAsync(job);

        // When the admin pauses it
        (await PauseAsync(w.Admin, job.Id)).Status.ShouldBe(204);

        // Then the one notice is worded for that kind of job
        (await JobMessagesAsync()).ShouldHaveSingleItem().Text.ShouldBe(kind == "repeating" ? RepeatingNotice : OnceNotice);
    }

    /// <summary>
    /// The notice goes into the owner's private room with the job's agent and nowhere else: into the Briefs chat it already has, or, with
    /// none, into a new one there. No other room of the org gets a message.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_notice_goes_to_the_owners_briefs_chat_and_nowhere_else(bool hasBriefs)
    {
        // Given member A's private room, with a Briefs chat or without one, and a job of theirs
        var w = await f.SkillWorldAsync();
        f.ClockAt(Saturday);
        Guid? existing = null;
        if (hasBriefs)
        {
            var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA, "Briefs & alerts");
            await ChangeRoomAsync(w.PrivateA, r => r.BriefsThreadId = thread);
            existing = thread;
        }
        var job = JobTestData.Weekly(w);
        await f.InsertJobsAsync(job);
        var before = (await AllMessagesAsync()).Select(m => m.Id).ToHashSet();

        // When the admin pauses the job
        (await PauseAsync(w.Admin, job.Id)).Status.ShouldBe(204);

        // Then one message was added in the whole org: the notice, in that room's Briefs chat
        var added = (await AllMessagesAsync()).Where(m => !before.Contains(m.Id)).ToList();
        var notice = added.ShouldHaveSingleItem("one message, anywhere in the org");
        notice.RoomId.ShouldBe(w.PrivateA);
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        notice.ThreadId.ShouldBe(briefs);
        if (existing is { } open) briefs.ShouldBe(open, "the Briefs chat it already had");
    }

    /// <summary>
    /// The owner is no longer in their private room with the agent (straight into the store): the pause and its audit row still happen,
    /// and nothing is posted anywhere (a notice goes only where a job may post, JobRuns.WhyPause).
    /// </summary>
    [Fact]
    public async Task a_pause_when_the_owner_has_left_their_private_chat_posts_nothing()
    {
        // Given member A, who has left their private room with the agent, and a job of theirs
        var w = await f.SkillWorldAsync();
        f.ClockAt(Saturday);
        await ChangeRoomAsync(w.PrivateA, r => r.People.Remove(w.MemberA));
        var job = JobTestData.Weekly(w);
        await f.InsertJobsAsync(job);
        var before = (await AllMessagesAsync()).Count;

        // When the admin pauses the job
        var paused = await PauseAsync(w.Admin, job.Id);

        // Then the job is paused and audited, and nothing is posted anywhere
        paused.Status.ShouldBe(204);
        paused.Tracked.Sent.MessagesOf<JobPausedByAdmin>().ShouldHaveSingleItem("control: the owner was to be told");
        (await f.JobAsync(job.Id)).State.ShouldBe(JobState.Paused);
        (await AuditAsync(w.Org)).ShouldHaveSingleItem().Kind.ShouldBe(OrgAuditKind.JobPaused);
        (await AllMessagesAsync()).Count.ShouldBe(before, "no message anywhere");
        (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldBeNull("no Briefs chat was made");
    }

    /// <summary>
    /// The pause loses its version check: a claim of the job commits first (held until the pause has loaded the job and reached its own
    /// commit). The answer is the app's 409 for a lost check; the job is as the claim left it; there is no audit row and no notice, because
    /// the audit row and the message are in the pause's one commit.
    /// </summary>
    [Fact]
    public async Task a_pause_that_loses_the_version_check_changes_nothing()
    {
        // Given a claim of a due job, held at its commit until the pause has loaded the job
        var w = await f.SkillWorldAsync();
        f.ClockAt(MondayAt8NewYork.AddSeconds(5));
        var job = JobTestData.Weekly(w);
        await f.InsertJobsAsync(job);

        f.JobSaveGate.Arm();
        await using var claim = f.Host.DocumentStore().LightweightSession();
        var claimed = (await claim.LoadAsync<Job>(job.Id)).ShouldNotBeNull();
        var run = JobChanges.TakeDue(claimed, MondayAt8NewYork.AddSeconds(5));
        claim.Store(claimed);
        var claiming = claim.SaveChangesAsync();
        await f.JobSaveGate.FirstHeld;

        // When the admin pauses the job, and the claim commits first
        var paused = await PauseAsync(w.Admin, job.Id, exceptionsExpected: true);
        await claiming;

        // Then the pause answers 409, the job is as the claim left it, and there is no audit row and no notice
        f.JobSaveGate.Held.ShouldBe(2, "the pause loaded the job before the claim committed");
        (paused.Status, paused.ContentType).ShouldBe((409, "application/problem+json"), paused.Body);
        JsonDocument.Parse(paused.Body).RootElement.GetProperty("detail").GetString().ShouldBe(Refusals.ConcurrencyConflictDetail);
        var after = await f.JobAsync(job.Id);
        (after.State, after.PausedBy, after.PausedWhy, after.Run).ShouldBe((JobState.On, (Guid?)null, (string?)null, (JobRun?)run));
        (await AuditAsync(w.Org)).ShouldBeEmpty();
        paused.Tracked.Sent.MessagesOf<JobPausedByAdmin>().ShouldBeEmpty();
        (await JobMessagesAsync()).ShouldBeEmpty();
    }

    /// <summary>
    /// An id that names no job and another org's job are each the fixed 404, byte for byte the same; a job that is not on is a 409 with
    /// JobChanges' sentence; a member is 403 by the admin policy. None changes a job or leaves an audit row. The admin's pause of an on job
    /// is the control.
    /// </summary>
    [Fact]
    public async Task an_admin_pause_says_nothing_about_a_job_it_cannot_name()
    {
        // Given a job in another org, a job that is paused, and a job that is on
        var w = await f.SkillWorldAsync();
        f.ClockAt(Saturday);
        var elsewhere = JobTestData.Weekly(w);
        elsewhere.OrgId = Guid.NewGuid();
        elsewhere.Owner = Guid.NewGuid();
        var off = JobTestData.Weekly(w);
        off.State = JobState.Paused;
        off.PausedBy = w.MemberA;
        off.PausedWhy = "Paused on the Jobs page.";
        var on = JobTestData.Weekly(w);
        await f.InsertJobsAsync(elsewhere, off, on);
        var before = await f.AllJobsAsync();

        // When the admin pauses an id that names no job, the other org's job and the paused job, and a member pauses the one that is on
        foreach (var (row, id) in new[] { ("no such job", Guid.NewGuid()), ("another org's job", elsewhere.Id) })
        {
            var reply = await PauseAsync(w.Admin, id);
            (reply.Status, reply.Body).ShouldBe((404, ProblemBodies.NotFound), row);
            reply.ContentType.ShouldNotBeNull().ShouldStartWith(ProblemBodies.ContentType);
        }
        var notOn = await PauseAsync(w.Admin, off.Id);
        notOn.Status.ShouldBe(409, notOn.Body);
        JsonDocument.Parse(notOn.Body).RootElement.GetProperty("title").GetString().ShouldBe("The job isn't on.");
        (await PauseAsync(w.MemberB, on.Id)).Status.ShouldBe(403, "a member");

        // Then no job changed, and there is no audit row and no notice
        foreach (var (was, now) in before.Zip(await f.AllJobsAsync()))
            (now.Id, now.State, now.Version).ShouldBe((was.Id, was.State, was.Version));
        (await AuditAsync(w.Org)).ShouldBeEmpty();
        (await AuditAsync(elsewhere.OrgId)).ShouldBeEmpty();
        (await JobMessagesAsync()).ShouldBeEmpty();

        // Control: the job that is on is paused.
        (await PauseAsync(w.Admin, on.Id)).Status.ShouldBe(204);
    }

    /// <summary>An admin who pauses their own job is not told about it; the audit row is still written.</summary>
    [Fact]
    public async Task an_admin_pausing_their_own_job_posts_no_notice()
    {
        // Given a job of the admin's own
        var w = await f.SkillWorldAsync();
        f.ClockAt(Saturday);
        var mine = Owned(JobTestData.Weekly(w), w.Admin);
        await f.InsertJobsAsync(mine);

        // When the admin pauses it
        var paused = await PauseAsync(w.Admin, mine.Id);

        // Then the job is paused and audited, and no notice is posted
        paused.Status.ShouldBe(204);
        var after = await f.JobAsync(mine.Id);
        (after.State, after.PausedBy, after.PausedWhy).ShouldBe((JobState.Paused, (Guid?)w.Admin, (string?)"Paused by an admin."));
        var audit = (await AuditAsync(w.Org)).ShouldHaveSingleItem();
        (audit.Kind, audit.Actor, audit.Subject, audit.JobId).ShouldBe((OrgAuditKind.JobPaused, w.Admin, (Guid?)w.Admin, (Guid?)mine.Id));
        paused.Tracked.Sent.MessagesOf<JobPausedByAdmin>().ShouldBeEmpty();
        (await JobMessagesAsync()).ShouldBeEmpty();
    }

    /// <summary>
    /// The notice is only for a pause that still stands: for a job that is on again (the owner resumed it before the notice was handled),
    /// or paused by someone else since (the owner), nothing is posted. Control: the same message for a job the admin's pause still holds.
    /// </summary>
    [Fact]
    public async Task a_pause_the_owner_already_undid_posts_no_notice()
    {
        // Given a job its owner resumed, one its owner paused again, and one the admin's pause still holds
        var w = await f.SkillWorldAsync();
        f.ClockAt(Saturday);
        var resumed = JobTestData.Weekly(w);
        var ownersOwn = JobTestData.Weekly(w);
        ownersOwn.State = JobState.Paused;
        ownersOwn.PausedBy = w.MemberA;
        ownersOwn.PausedWhy = "Paused on the Jobs page.";
        var stands = JobTestData.Weekly(w);
        stands.State = JobState.Paused;
        stands.PausedBy = w.Admin;
        stands.PausedWhy = JobChanges.PausedByAdmin;
        await f.InsertJobsAsync(resumed, ownersOwn, stands);
        var at = f.Clock.GetUtcNow();

        // When the notice of an admin's pause is handled for the first two
        await InvokeAsync(new JobPausedByAdmin(resumed.Id, w.Admin, at));
        await InvokeAsync(new JobPausedByAdmin(ownersOwn.Id, w.Admin, at));

        // Then nothing is posted
        (await JobMessagesAsync()).ShouldBeEmpty();

        // And for the pause that still holds, the notice is posted (the control)
        await InvokeAsync(new JobPausedByAdmin(stands.Id, w.Admin, at));
        (await JobMessagesAsync()).ShouldHaveSingleItem("control: a pause that stands is told").AuthorId.ShouldBe(stands.Id.ToString());
    }

    /// <summary>
    /// The same message handled twice (a redelivery) posts its notice once: the handler finds the notice it already stored. Counted in the
    /// chat's own stream, where a second post would be a second <see cref="MessagePosted"/> (the stored message, projected by id, would
    /// read as one either way), and in the broadcasts sent.
    /// </summary>
    [Fact]
    public async Task a_pause_notice_handled_twice_is_posted_once()
    {
        // Given an admin's pause of a job, whose notice was posted
        var w = await f.SkillWorldAsync();
        f.ClockAt(Saturday);
        var job = JobTestData.Weekly(w);
        await f.InsertJobsAsync(job);
        var paused = await PauseAsync(w.Admin, job.Id);
        var message = paused.Tracked.Sent.SingleMessage<JobPausedByAdmin>();
        var notice = (await JobMessagesAsync()).ShouldHaveSingleItem("control: the first handling posted it");

        // When the same notice message is handled again
        var again = await InvokeAsync(message);

        // Then nothing is sent to open pages again, and the chat's stream holds the post once
        again.Sent.MessagesOf<Meshstead.Turns.BroadcastMessage>().ShouldBeEmpty("nothing is sent to open pages again");
        await using var q = f.Query();
        var events = await q.Events.FetchStreamAsync(notice.ThreadId);
        events.Select(e => e.Data).OfType<MessagePosted>().Where(p => p.MessageId == notice.Id).ShouldHaveSingleItem();
    }

    /// <summary>The number of times the chat <paramref name="thread"/>'s own stream holds the post <paramref name="messageId"/>.</summary>
    private async Task<int> PostsInStreamAsync(Guid thread, Guid messageId)
    {
        await using var q = f.Query();
        return (await q.Events.FetchStreamAsync(thread)).Select(e => e.Data).OfType<MessagePosted>().Count(p => p.MessageId == messageId);
    }

    /// <summary>A job of member A's that the admin has paused, as the pause leaves it.</summary>
    private static Job PausedByTheAdmin(SkillWorld w)
    {
        var job = JobTestData.Weekly(w);
        job.State = JobState.Paused;
        job.PausedBy = w.Admin;
        job.PausedWhy = JobChanges.PausedByAdmin;
        return job;
    }

    /// <summary>
    /// Two handlings of one message at once (review 1, F1): the first is held at its commit, holding the Briefs chat's lock with its
    /// notice not yet stored; the second is let go only once it waits on that lock. It must read whether the notice is stored under the
    /// lock, so it finds the first one's notice and posts nothing: the chat's stream holds the post once. (Read before the lock, both
    /// handlings find no notice and the post is appended twice.)
    /// </summary>
    [Fact]
    public async Task two_handlings_of_one_notice_at_once_post_it_once()
    {
        // Given member A's Briefs chat, and a job the admin paused
        var w = await f.SkillWorldAsync();
        f.ClockAt(Saturday);
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA, "Briefs & alerts");
        await ChangeRoomAsync(w.PrivateA, r => r.BriefsThreadId = thread);
        var job = PausedByTheAdmin(w);
        await f.InsertJobsAsync(job);
        var message = new JobPausedByAdmin(job.Id, w.Admin, Saturday);
        var noticeId = JobIds.AdminPauseNoticeId(job.Id, message.At);
        var runtime = f.Host.GetRuntime();

        // When two handlings of one notice run at once, the first held at its commit until the second waits on the chat's lock
        var held = f.CommitFailure.HoldNextCommit(u => u.Streams().Any(st => st.Events.Any(e => e.Data is MessagePosted p && p.MessageId == noticeId)));
        var first = new Wolverine.Runtime.MessageBus(runtime).InvokeAsync(message);
        await held.Reached;
        var second = new Wolverine.Runtime.MessageBus(runtime).InvokeAsync(message);
        await f.UntilWaitingOnLockAsync("the second handling waiting on the Briefs chat's lock", orDone: second);
        second.IsCompleted.ShouldBeFalse("control: the second handling reached the lock the first one holds");
        held.Release();
        await Task.WhenAll(first, second);

        // Then the chat's stream holds the post once
        (await PostsInStreamAsync(thread, noticeId)).ShouldBe(1);
    }

    /// <summary>
    /// The handler's retry (review 1, F2): with no Briefs chat yet, another writer makes the chat (a run's trigger, say) after the handler
    /// read the room and before it commits. Its commit then loses the room's version check and is tried again from the top: the retry finds
    /// the chat that won and posts the notice into it, once. Without the retry the message fails and the owner is never told.
    /// </summary>
    [Fact]
    public async Task a_notice_that_loses_the_new_chat_to_another_writer_is_tried_again_and_posted_into_that_chat()
    {
        // Given a job the admin paused, and no Briefs chat yet
        var w = await f.SkillWorldAsync();
        f.ClockAt(Saturday);
        var job = PausedByTheAdmin(w);
        await f.InsertJobsAsync(job);
        var message = new JobPausedByAdmin(job.Id, w.Admin, Saturday);
        var noticeId = JobIds.AdminPauseNoticeId(job.Id, message.At);
        (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldBeNull("control: no Briefs chat yet");

        // When another writer makes the Briefs chat while the notice's handler is held at its commit
        var held = f.CommitFailure.HoldNextCommit(u => u.Streams().Any(st => st.Events.Any(e => e.Data is MessagePosted p && p.MessageId == noticeId)));
        var handling = new Wolverine.Runtime.MessageBus(f.Host.GetRuntime()).InvokeAsync(message);
        await held.Reached;
        var won = await f.StartThreadAsync(w.MemberA, w.PrivateA, "Briefs & alerts");
        await ChangeRoomAsync(w.PrivateA, r => r.BriefsThreadId = won);
        held.Release();
        await handling;

        // Then the retry posts the notice once, into the chat that won
        (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldBe(won, "the chat the other writer made stays the Briefs chat");
        (await PostsInStreamAsync(won, noticeId)).ShouldBe(1, "the retry posted the notice into the chat that won");
        (await JobMessagesAsync()).ShouldHaveSingleItem().ThreadId.ShouldBe(won);
    }

    /// <summary>
    /// A pause never clears a run under way (as an owner's does not): a run whose turn has started keeps its run, so its turn finishes and
    /// its end closes it.
    /// </summary>
    [Fact]
    public async Task a_pause_leaves_a_started_run_to_finish()
    {
        // Given a job whose run's turn has started
        var w = await f.SkillWorldAsync();
        f.ClockAt(MondayAt8NewYork.AddMinutes(1));
        var job = JobTestData.Weekly(w);
        var run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, TurnId: Guid.NewGuid(), SeenDigest: null, ClaimedFirstAt: MondayAt8NewYork);
        job.Run = run;
        await f.InsertJobsAsync(job);

        // When the admin pauses the job
        (await PauseAsync(w.Admin, job.Id)).Status.ShouldBe(204);

        // Then the job is paused and keeps its run
        var after = await f.JobAsync(job.Id);
        (after.State, after.Run).ShouldBe((JobState.Paused, (JobRun?)run));
    }

    /// <summary>
    /// A run that has not started is dropped by its start (RunJob stops for a job that is not on): no trigger, no turn. A run still waiting
    /// on its check is let go when the check answers (JobRuns.Checked: a job no longer on clears its run), and nothing is posted for it.
    /// </summary>
    [Fact]
    public async Task a_run_not_yet_started_or_waiting_on_its_check_is_dropped_after_a_pause()
    {
        // Given a job whose run has not started, paused by the admin
        var w = await f.SkillWorldAsync(provider: "fake");
        f.ClockAt(MondayAt8NewYork.AddSeconds(30));
        var job = JobTestData.Weekly(w);
        var runId = Guid.NewGuid();
        job.Run = new JobRun(runId, MondayAt8NewYork, MondayAt8NewYork, TurnId: null, SeenDigest: null, ClaimedFirstAt: MondayAt8NewYork);
        job.NextRunAt = NextMondayAt8NewYork;
        await f.InsertJobsAsync(job);
        (await PauseAsync(w.Admin, job.Id)).Status.ShouldBe(204);
        var notices = (await JobMessagesAsync()).Count;

        // When the run's start is handled
        await InvokeAsync(new RunJob(job.Id, runId));

        // Then the run does not start
        (await f.JobAsync(job.Id)).Run.ShouldNotBeNull().TurnId.ShouldBeNull("the run did not start");
        f.Model.Calls.ShouldBeEmpty();

        // When its check answers
        await InvokeAsync(new CheckDone(job.Id, runId, "Something new"));

        // Then the run is let go, and nothing is posted for it
        var after = await f.JobAsync(job.Id);
        (after.State, after.Run).ShouldBe((JobState.Paused, (JobRun?)null));
        (await JobMessagesAsync()).Count.ShouldBe(notices, "no trigger and no output were posted");
        f.Model.Calls.ShouldBeEmpty();
    }

    /// <summary>A job an admin paused is not claimed when its time comes: the tick takes only jobs that are on.</summary>
    [Fact]
    public async Task an_admin_pause_survives_a_tick()
    {
        // Given a job the admin paused, and a job that is on
        var w = await f.SkillWorldAsync(provider: "fake");
        f.ClockAt(Saturday);
        var job = JobTestData.Weekly(w);
        var control = JobTestData.Weekly(w, "Control");
        await f.InsertJobsAsync(job, control);
        (await PauseAsync(w.Admin, job.Id)).Status.ShouldBe(204);
        f.Model.Script(new FakeStep("Here is your week."));

        // When the jobs tick at their time
        var tracked = await f.TickJobsAsync(MondayAt8NewYork.AddSeconds(5));

        // Then only the job that is on is claimed, and the paused one stays paused
        tracked.Sent.MessagesOf<ClaimJob>().Select(c => c.JobId).ShouldBe([control.Id], "control: the job that is on is claimed");
        var after = await f.JobAsync(job.Id);
        (after.State, after.PausedWhy, after.Run).ShouldBe((JobState.Paused, (string?)JobChanges.PausedByAdmin, (JobRun?)null));
    }

    /// <summary>
    /// The org's switch and an admin's pause of one job are separate: a job can be paused while the switch is on, and turning the switch
    /// off does not turn that job back on.
    /// </summary>
    [Fact]
    public async Task the_switch_and_an_admin_pause_are_independent()
    {
        // Given a job of member A's
        var w = await f.SkillWorldAsync();
        f.ClockAt(Saturday);
        var job = JobTestData.Weekly(w);
        await f.InsertJobsAsync(job);

        async Task SwitchAsync(bool paused) => await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Json(new { paused }).ToUrl("/api/admin/jobs-paused");
            s.StatusCodeShouldBe(204);
        });

        // When the switch pauses every job, the admin pauses this one, and the switch is turned back on
        await SwitchAsync(true);
        (await PauseAsync(w.Admin, job.Id)).Status.ShouldBe(204, "a job can be paused while every job is");
        await SwitchAsync(false);

        // Then the job stays paused by the admin, and the audit holds the three changes
        var after = await f.JobAsync(job.Id);
        (after.State, after.PausedBy, after.PausedWhy).ShouldBe((JobState.Paused, (Guid?)w.Admin, (string?)JobChanges.PausedByAdmin));
        (await AuditAsync(w.Org)).Select(a => a.Kind).Order().ShouldBe([OrgAuditKind.JobsPaused, OrgAuditKind.JobsResumed, OrgAuditKind.JobPaused]);
    }
}
