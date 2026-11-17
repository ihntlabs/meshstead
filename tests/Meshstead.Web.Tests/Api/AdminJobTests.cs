using System.Text.Json;
using Meshstead.Jobs;
using Meshstead.Orgs;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The admin's table of the org's jobs (<c>GET /api/admin/jobs</c>, authority slice 1, Task 6; owner's ruling 2026-11-17 on decision 5):
/// every job in the caller's org with its operating facts and none of what a job is. Read only. The facts: the job's id, whose it is,
/// the agent, state, schedule in words, time zone, next run, last run (how it ended, when, how late) and tokens today, and whether it can
/// be paused. Never its name, instruction, check, script, output, the reason it last failed or paused, or which chat it posts in.
/// </summary>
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

        var (rows, _) = await ListAsync(w.Admin);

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
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var paused = JobTestData.Weekly(w);
        paused.State = JobState.Paused;
        paused.PausedBy = w.MemberA;
        paused.PausedWhy = "Paused on the Jobs page.";
        var running = JobTestData.Weekly(w);
        running.Run = new JobRun(Guid.NewGuid(), MondayAt8NewYork, MondayAt8NewYork, null, null, ClaimedFirstAt: MondayAt8NewYork);
        await f.InsertJobsAsync(paused, running);

        var (rows, _) = await ListAsync(w.Admin);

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

        var (rows, body) = await ListAsync(w.Admin);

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
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var others = JobTestData.Weekly(w, "OTHERNAMEMARK", "OTHERINSTRUCTIONMARK");
        others.Owner = w.MemberB;
        others.Last = new JobLast(MondayAt8NewYork, MondayAt8NewYork, JobOutcomes.Failed, null, "OTHERERRORMARK");
        var mine = Owned(JobTestData.Weekly(w, "OWNNAMEMARK", "OWNINSTRUCTIONMARK"), w.Admin);
        await f.InsertJobsAsync(others, mine);

        var (rows, body) = await ListAsync(w.Admin);

        rows.Length.ShouldBe(2);
        foreach (var row in rows) row.EnumerateObject().Select(p => p.Name).ShouldBe(RowKeys);
        foreach (var marker in new[] { "OTHERNAMEMARK", "OTHERINSTRUCTIONMARK", "OTHERERRORMARK", "OWNNAMEMARK", "OWNINSTRUCTIONMARK" })
            body.ShouldNotContain(marker);
        RowOf(rows, others.Id).GetProperty("ownerName").GetString().ShouldBe("Member B");
    }

    [Fact]
    public async Task tokens_from_another_day_read_as_none()
    {
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var today = WithTokens(JobTestData.Weekly(w), 700);
        var yesterday = WithTokens(JobTestData.Weekly(w), 9_000, WednesdayDay.AddDays(-1));
        await f.InsertJobsAsync(today, yesterday);

        var (rows, _) = await ListAsync(w.Admin);

        RowOf(rows, today.Id).GetProperty("tokensToday").GetInt64().ShouldBe(700, "control: today's count is told");
        RowOf(rows, yesterday.Id).GetProperty("tokensToday").GetInt64().ShouldBe(0);
    }

    [Fact]
    public async Task the_admin_job_list_is_the_callers_org_alone()
    {
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var mine = JobTestData.Weekly(w);
        var elsewhere = JobTestData.Weekly(w);
        elsewhere.OrgId = Guid.NewGuid();
        elsewhere.Owner = Guid.NewGuid();
        await f.InsertJobsAsync(mine, elsewhere);

        var (rows, body) = await ListAsync(w.Admin);

        rows.Select(r => r.GetProperty("id").GetGuid()).ShouldBe([mine.Id]);
        body.ShouldNotContain(elsewhere.Id.ToString());
        body.ShouldNotContain(elsewhere.Owner.ToString());
    }

    /// <summary>An owner who is gone is "Someone"; the list is still told.</summary>
    [Fact]
    public async Task a_job_whose_owner_is_gone_names_someone()
    {
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var orphan = JobTestData.Weekly(w);
        orphan.Owner = Guid.NewGuid();
        await f.InsertJobsAsync(orphan);

        var (rows, _) = await ListAsync(w.Admin);

        RowOf(rows, orphan.Id).GetProperty("ownerName").GetString().ShouldBe("Someone");
    }

    [Fact]
    public async Task the_list_is_ordered_by_tokens_then_owner_then_id()
    {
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

        var (rows, _) = await ListAsync(w.Admin);

        rows.Select(r => r.GetProperty("id").GetGuid()).ShouldBe([top.Id, tieA1.Id, tieA2.Id, tieB.Id, stale.Id]);
    }

    /// <summary>No job in the org: an empty list, not an error.</summary>
    [Fact]
    public async Task an_org_with_no_jobs_gets_an_empty_list()
    {
        var w = await f.SkillWorldAsync();

        var (rows, body) = await ListAsync(w.Admin);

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
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        await f.InsertJobsAsync(JobTestData.Weekly(w, "NAMEMARK"));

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
}
