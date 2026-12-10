using System.Text.Json;
using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A person's Jobs page and the admin's switch (scheduling S1, Task 7): the list, pause, resume, run now and delete of a person's
/// own jobs, and the org's pause-all. A job is its owner's alone: another person's job, an admin's view of a member's, another
/// org's and a job that is not there all answer the one fixed RFC 404 body, and a refusal changes nothing. The refusal sentences
/// are <see cref="JobChanges"/>'s own, shown as they are.
/// </summary>
[Collection("meshstead")]
public class JobEndpointTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly DateTimeOffset MondayAt8NewYork = JobTestData.MondayAt8NewYork;
    private static readonly DateTimeOffset NextMondayAt8NewYork = JobTestData.NextMondayAt8NewYork;

    /// <summary>A Wednesday in the middle of the day in New York (UTC 12:00): between two Monday runs.</summary>
    private static readonly DateTimeOffset Wednesday = new(2030, 11, 27, 12, 0, 0, TimeSpan.Zero);

    private IDocumentStore Store => f.Host.DocumentStore();

    public enum Act { Pause, Resume, Run, Delete }

    private sealed record Reply(int Status, string Body, string? ContentType, string? Location);

    private async Task<Reply> SendAsync(Act act, Guid person, Guid job)
    {
        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            switch (act)
            {
                case Act.Pause: s.Post.Url($"/api/jobs/{job}/pause"); break;
                case Act.Resume: s.Post.Url($"/api/jobs/{job}/resume"); break;
                case Act.Run: s.Post.Url($"/api/jobs/{job}/run"); break;
                default: s.Delete.Url($"/api/jobs/{job}"); break;
            }
            s.IgnoreStatusCode();
        });
        var response = result.Context.Response;
        return new Reply(response.StatusCode, await result.ReadAsTextAsync(), response.ContentType, response.Headers.Location.ToString());
    }

    private async Task<Reply> ListAsync(Guid person)
    {
        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url("/api/jobs");
            s.IgnoreStatusCode();
        });
        var response = result.Context.Response;
        return new Reply(response.StatusCode, await result.ReadAsTextAsync(), response.ContentType, null);
    }

    private async Task<JsonElement> RowsAsync(Guid person)
    {
        var reply = await ListAsync(person);
        reply.Status.ShouldBe(200, reply.Body);
        return JsonDocument.Parse(reply.Body).RootElement;
    }

    private static JsonElement RowOf(JsonElement rows, Guid id) =>
        rows.GetProperty("jobs").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == id);

    private Task InsertAsync(params Job[] jobs) => f.InsertJobsAsync(jobs);
    private Task<Job> JobAsync(Guid id) => f.JobAsync(id);

    private static Job Weekly(SkillWorld w, Guid? owner = null, string name = "Weekly summary") =>
        Owned(JobTestData.Weekly(w, name), owner ?? w.MemberA);

    private static Job Owned(Job job, Guid owner)
    {
        job.Owner = owner;
        return job;
    }

    /// <summary>A one-shot of member A's, due at <paramref name="at"/>.</summary>
    private static Job Once(SkillWorld w, DateTimeOffset at, string name = "Reminder") => new()
    {
        Id = Guid.NewGuid(), OrgId = w.Org, Owner = w.MemberA, Agent = SkillWorld.Agent, Name = name,
        Schedule = new JobSchedule(null, at), TimeZone = "America/New_York", Instruction = "Remind me.",
        State = JobState.On, NextRunAt = at,
    };

    private static Job Pause(Job job)
    {
        job.State = JobState.Paused;
        job.PausedBy = job.Owner;
        job.PausedWhy = "Paused on the Jobs page.";
        return job;
    }

    private static Job Running(Job job)
    {
        job.Run = new JobRun(Guid.NewGuid(), job.NextRunAt!.Value, job.NextRunAt!.Value, null, null, ClaimedFirstAt: job.NextRunAt);
        return job;
    }

    private async Task<string> JobsAsJsonAsync()
    {
        await using var q = Store.QuerySession();
        var jobs = await q.Query<Job>().ToListAsync();
        return JsonSerializer.Serialize(jobs.OrderBy(j => j.Id));
    }

    private async Task SetOrgPausedAsync(Guid org, bool paused)
    {
        await using var session = Store.LightweightSession();
        var o = (await session.LoadAsync<Organization>(org)).ShouldNotBeNull();
        o.JobsPaused = paused;
        session.Store(o);
        await session.SaveChangesAsync();
    }

    private async Task<bool> OrgPausedAsync(Guid org)
    {
        await using var q = Store.QuerySession();
        return (await q.LoadAsync<Organization>(org)).ShouldNotBeNull().JobsPaused;
    }

    /// <summary>Runs <paramref name="act"/> and waits for everything it set going (a run now starts a turn).</summary>
    private async Task<(Reply Reply, ITrackedSession Tracked)> SendTrackedAsync(Act act, Guid person, Guid job)
    {
        Reply? reply = null;
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ => reply = await SendAsync(act, person, job)));
        return (reply!, tracked);
    }

    // ---------------------------------------------------------------- Whose job it is

    /// <summary>
    /// For each route: another member, the admin (who may not touch a member's job through these routes), a person of another org, and
    /// an id that is not there all get the one fixed 404 body, byte for byte, and change nothing. The owner is the control: the same
    /// request from them is the success the route says (so the 404 is the gate's answer and not a route that is not there).
    /// </summary>
    [Theory]
    [InlineData(Act.Pause, 204)]
    [InlineData(Act.Resume, 204)]
    [InlineData(Act.Run, 202)]
    [InlineData(Act.Delete, 204)]
    public async Task another_persons_job_is_a_404_with_the_fixed_body(Act act, int allowed)
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var outsider = Guid.NewGuid();
        await using (var session = Store.LightweightSession())
        {
            session.Store(new Person { Id = outsider, OrgId = Guid.NewGuid(), Role = OrgRole.Admin, DisplayName = "Outsider" });
            await session.SaveChangesAsync();
        }
        var job = Weekly(w);
        if (act == Act.Resume) Pause(job);
        await InsertAsync(job, Weekly(w, w.MemberB, "B's summary"));
        f.ClockAt(MondayAt8NewYork.AddDays(-2));
        var before = await JobsAsJsonAsync();

        foreach (var (who, person) in new[] { ("member B", w.MemberB), ("the admin", w.Admin), ("a person of another org", outsider) })
        {
            var reply = await SendAsync(act, person, job.Id);
            (reply.Status, reply.Body).ShouldBe((404, ProblemBodies.NotFound), $"{who} is not the owner");
            reply.ContentType.ShouldStartWith(ProblemBodies.ContentType);
        }
        var missing = await SendAsync(act, w.MemberA, Guid.NewGuid());
        (missing.Status, missing.Body).ShouldBe((404, ProblemBodies.NotFound), "an id that is not there reads the same");
        (await JobsAsJsonAsync()).ShouldBe(before, "a refusal changes nothing");

        // Control: the owner passes, as themselves.
        f.Model.Script(new FakeStep("Here is your week."));
        var (owner, _) = await SendTrackedAsync(act, w.MemberA, job.Id);
        owner.Status.ShouldBe(allowed, owner.Body);
    }

    /// <summary>
    /// The id audit for the admin's job table (authority slice 1, Task 7; R1: a job's id is now on an admin's screen). The admin owns a job
    /// of their own and reads member A's job id from <c>GET /api/admin/jobs</c>. Every owner route answers that id with the fixed 404, byte
    /// for byte, and changes nothing. Control: the same route on the admin's own job succeeds, so the 404 is the owner gate's answer.
    /// </summary>
    [Theory]
    [InlineData(Act.Pause, 204)]
    [InlineData(Act.Resume, 204)]
    [InlineData(Act.Run, 202)]
    [InlineData(Act.Delete, 204)]
    public async Task an_admin_who_owns_jobs_gets_the_fixed_404_on_another_persons_job_through_every_owner_route(Act act, int allowed)
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var members = Weekly(w);
        var admins = Weekly(w, w.Admin, "Admin's summary");
        if (act == Act.Resume) { Pause(members); Pause(admins); }
        await InsertAsync(members, admins);
        f.ClockAt(MondayAt8NewYork.AddDays(-2));

        var table = await f.Host.Scenario(s => { s.AsPerson(w.Admin); s.Get.Url("/api/admin/jobs"); s.StatusCodeShouldBe(200); });
        var ids = JsonDocument.Parse(await table.ReadAsTextAsync()).RootElement.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();
        ids.ShouldBe([members.Id, admins.Id], ignoreOrder: true, "the admin reads both ids from the table");
        var before = await JobsAsJsonAsync();

        var reply = await SendAsync(act, w.Admin, members.Id);
        (reply.Status, reply.Body).ShouldBe((404, ProblemBodies.NotFound), "the admin is not the owner, whatever they have read");
        reply.ContentType.ShouldStartWith(ProblemBodies.ContentType);
        (await JobsAsJsonAsync()).ShouldBe(before, "a refusal changes nothing");

        // Control: the same route on the admin's own job.
        f.Model.Script(new FakeStep("Here is your week."));
        var (own, _) = await SendTrackedAsync(act, w.Admin, admins.Id);
        own.Status.ShouldBe(allowed, own.Body);
    }

    /// <summary>The caller arrives (the middleware ran): a blank caller is in no org and would be told 404 for its own job.</summary>
    [Fact]
    public async Task the_caller_arrives_on_a_jobs_route()
    {
        var w = await f.SkillWorldAsync();
        var mine = Weekly(w);
        var theirs = Weekly(w, w.MemberB, "B's summary");
        await InsertAsync(mine, theirs);

        var rows = await RowsAsync(w.MemberA);
        rows.GetProperty("jobs").EnumerateArray().Select(r => r.GetProperty("name").GetString()).ShouldBe(["Weekly summary"], "only the caller's own job");

        (await SendAsync(Act.Pause, w.MemberA, mine.Id)).Status.ShouldBe(204, "the caller's own job is found, so the caller was loaded");
        (await JobAsync(mine.Id)).State.ShouldBe(JobState.Paused);

        var stranger = await ListAsync(Guid.NewGuid());
        stranger.Status.ShouldBe(403, "a signed-in id that is nobody in this org");
    }

    // ---------------------------------------------------------------- The switch

    [Fact]
    public async Task only_an_admin_pauses_jobs_for_everyone()
    {
        var w = await f.SkillWorldAsync();

        async Task<int> PutAsync(Guid person, bool paused)
        {
            var result = await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                s.Put.Json(new { paused }).ToUrl("/api/admin/jobs-paused");
                s.IgnoreStatusCode();
            });
            return result.Context.Response.StatusCode;
        }

        (await PutAsync(w.MemberA, true)).ShouldBe(403);
        (await OrgPausedAsync(w.Org)).ShouldBeFalse("a member's request changes nothing");

        (await PutAsync(w.Admin, true)).ShouldBe(204);
        (await OrgPausedAsync(w.Org)).ShouldBeTrue();
        (await RowsAsync(w.MemberA)).GetProperty("jobsPaused").GetBoolean().ShouldBeTrue("every member's page says so");

        (await PutAsync(w.MemberA, false)).ShouldBe(403);
        (await OrgPausedAsync(w.Org)).ShouldBeTrue("a member cannot turn them back on");
        (await PutAsync(w.Admin, false)).ShouldBe(204);
        (await OrgPausedAsync(w.Org)).ShouldBeFalse();
    }

    private async Task<(Guid Org, Guid Admin)> OtherOrgAsync()
    {
        var (org, admin) = (Guid.NewGuid(), Guid.NewGuid());
        await using var session = Store.LightweightSession();
        session.Store(new Organization { Id = org, Name = "Other org" });
        session.Store(new Person { Id = admin, OrgId = org, Role = OrgRole.Admin, DisplayName = "Other admin" });
        await session.SaveChangesAsync();
        return (org, admin);
    }

    private async Task<Reply> PutSwitchAsync(Guid person, object body)
    {
        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(body).ToUrl("/api/admin/jobs-paused");
            s.IgnoreStatusCode();
        });
        return new Reply(result.Context.Response.StatusCode, await result.ReadAsTextAsync(), result.Context.Response.ContentType, null);
    }

    /// <summary>The switch is the caller's own org's: another org's admin pauses only their org, and cannot turn this one off.</summary>
    [Fact]
    public async Task the_switch_is_the_callers_own_orgs_only()
    {
        var w = await f.SkillWorldAsync();
        var (otherOrg, otherAdmin) = await OtherOrgAsync();

        (await PutSwitchAsync(otherAdmin, new { paused = true })).Status.ShouldBe(204);
        (await OrgPausedAsync(otherOrg)).ShouldBeTrue("their own org is paused");
        (await OrgPausedAsync(w.Org)).ShouldBeFalse("this org is not");

        (await PutSwitchAsync(w.Admin, new { paused = true })).Status.ShouldBe(204);
        (await PutSwitchAsync(otherAdmin, new { paused = false })).Status.ShouldBe(204);
        (await OrgPausedAsync(w.Org)).ShouldBeTrue("another org's admin cannot turn this org's jobs back on");
        (await OrgPausedAsync(otherOrg)).ShouldBeFalse();
    }

    /// <summary>The JSON literal <c>null</c> is a body that does not say either: a plain 400, never a failure of the endpoint (a 500).</summary>
    [Fact]
    public async Task a_null_body_to_the_switch_is_the_same_plain_400()
    {
        var w = await f.SkillWorldAsync();
        (await PutSwitchAsync(w.Admin, new { paused = true })).Status.ShouldBe(204);

        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Text("null").ToUrl("/api/admin/jobs-paused");
            s.ConfigureHttpContext(c => c.Request.ContentType = "application/json");
            s.IgnoreStatusCode();
        });
        var body = await result.ReadAsTextAsync();

        result.Context.Response.StatusCode.ShouldBe(400, body);
        JsonDocument.Parse(body).RootElement.GetProperty("title").GetString().ShouldBe("Say whether jobs are paused.");
        (await OrgPausedAsync(w.Org)).ShouldBeTrue("a refusal leaves the switch as it was");
    }

    /// <summary>A body that does not say whether is refused (a missing value must not read as "off"): the switch is left as it was.</summary>
    [Fact]
    public async Task a_switch_request_that_does_not_say_which_way_is_refused_and_changes_nothing()
    {
        var w = await f.SkillWorldAsync();
        (await PutSwitchAsync(w.Admin, new { paused = true })).Status.ShouldBe(204);

        foreach (var body in new object[] { new { }, new { paused = (bool?)null } })
        {
            var reply = await PutSwitchAsync(w.Admin, body);
            reply.Status.ShouldBe(400, reply.Body);
            JsonDocument.Parse(reply.Body).RootElement.GetProperty("title").GetString().ShouldBe("Say whether jobs are paused.");
            (await OrgPausedAsync(w.Org)).ShouldBeTrue("a refusal leaves the switch as it was");
        }

        // Control: saying so is accepted, either way.
        (await PutSwitchAsync(w.Admin, new { paused = false })).Status.ShouldBe(204);
        (await OrgPausedAsync(w.Org)).ShouldBeFalse();
    }

    /// <summary>The org's switch refuses a run now with the sentence from <see cref="JobChanges"/>, and nothing is sent.</summary>
    [Fact]
    public async Task a_paused_org_refuses_run_now()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        await InsertAsync(job);
        f.ClockAt(MondayAt8NewYork.AddDays(-2));
        await SetOrgPausedAsync(w.Org, true);

        var (refused, tracked) = await SendTrackedAsync(Act.Run, w.MemberA, job.Id);
        (refused.Status, refused.ContentType).ShouldBe((409, "application/problem+json"), refused.Body);
        JsonDocument.Parse(refused.Body).RootElement.GetProperty("title").GetString().ShouldBe("Jobs are paused for everyone.");
        tracked.Sent.MessagesOf<RunJob>().ShouldBeEmpty();
        (await JobAsync(job.Id)).Run.ShouldBeNull();
        RowOf(await RowsAsync(w.MemberA), job.Id).GetProperty("canRunNow").GetBoolean().ShouldBeFalse("the page does not offer it");

        // Control: with the switch off the same request is accepted.
        await SetOrgPausedAsync(w.Org, false);
        f.Model.Script(new FakeStep("Here is your week."));
        var (accepted, _) = await SendTrackedAsync(Act.Run, w.MemberA, job.Id);
        accepted.Status.ShouldBe(202, accepted.Body);
    }

    // ---------------------------------------------------------------- Run now

    [Fact]
    public async Task run_now_while_running_is_a_409()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var running = Running(Weekly(w));
        var idle = Weekly(w, name: "Idle summary");
        await InsertAsync(running, idle);
        f.ClockAt(MondayAt8NewYork.AddDays(-2));
        var before = await JobAsync(running.Id);

        var (refused, tracked) = await SendTrackedAsync(Act.Run, w.MemberA, running.Id);
        refused.Status.ShouldBe(409, refused.Body);
        JsonDocument.Parse(refused.Body).RootElement.GetProperty("title").GetString().ShouldBe("It's already running.");
        tracked.Sent.MessagesOf<RunJob>().ShouldBeEmpty("no second run");
        (await JobAsync(running.Id)).Run.ShouldBe(before.Run, "the run under way is left as it was");

        // Control: a job with no run under way is accepted.
        f.Model.Script(new FakeStep("Here is your week."));
        var (accepted, _) = await SendTrackedAsync(Act.Run, w.MemberA, idle.Id);
        accepted.Status.ShouldBe(202, accepted.Body);
    }

    /// <summary>
    /// "Run now" runs the job there and then, as its owner, in the Briefs chat, and leaves its schedule alone: the next Monday run is
    /// still due.
    /// </summary>
    [Fact]
    public async Task run_now_runs_the_job_and_leaves_its_schedule_alone()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var job = Weekly(w);
        await InsertAsync(job);
        f.ClockAt(MondayAt8NewYork.AddDays(-2));
        f.Model.Script(new FakeStep("Here is your week.", InputTokens: 1200, OutputTokens: 300));

        var (accepted, tracked) = await SendTrackedAsync(Act.Run, w.MemberA, job.Id);

        accepted.Status.ShouldBe(202, accepted.Body);
        accepted.Location.ShouldBe("/api/jobs");
        JsonDocument.Parse(accepted.Body).RootElement.GetProperty("jobId").GetGuid().ShouldBe(job.Id);
        tracked.Sent.MessagesOf<RunJob>().ShouldHaveSingleItem().JobId.ShouldBe(job.Id);
        var after = await JobAsync(job.Id);
        after.Run.ShouldBeNull("the run has ended");
        after.State.ShouldBe(JobState.On);
        after.NextRunAt.ShouldBe(MondayAt8NewYork, "run now does not move the schedule");
        after.Last.ShouldNotBeNull().Outcome.ShouldBe(JobOutcomes.Posted);
        f.Model.Calls.ShouldHaveSingleItem();
    }

    /// <summary>
    /// A one-shot whose own time is still ahead is run now like any other job: it is not "done", so it is not refused with the
    /// finished-one-shot sentence, the page shows it On with its own time, and it still runs then. A finished one is the control.
    /// </summary>
    [Fact]
    public async Task run_now_on_a_one_shot_still_ahead_is_accepted_and_it_stays_on()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var ahead = Once(w, MondayAt8NewYork);
        var finished = Once(w, MondayAt8NewYork.AddDays(-30), "Finished reminder");
        finished.State = JobState.Done;
        finished.NextRunAt = null;
        finished.DoneAt = MondayAt8NewYork.AddDays(-30);
        await InsertAsync(ahead, finished);
        f.ClockAt(MondayAt8NewYork.AddDays(-2));
        f.Model.Script(new FakeStep("Remember."));

        var (accepted, _) = await SendTrackedAsync(Act.Run, w.MemberA, ahead.Id);
        accepted.Status.ShouldBe(202, accepted.Body);
        var after = await JobAsync(ahead.Id);
        (after.State, after.NextRunAt).ShouldBe((JobState.On, (DateTimeOffset?)MondayAt8NewYork));
        var rows = await RowsAsync(w.MemberA);
        var row = RowOf(rows, ahead.Id);
        row.GetProperty("state").GetString().ShouldBe("on");
        row.GetProperty("nextRunAt").GetDateTimeOffset().ShouldBe(MondayAt8NewYork);
        row.GetProperty("canRunNow").GetBoolean().ShouldBeTrue();
        rows.GetRawText().ShouldNotContain("isn't run again", Case.Insensitive, "a one-shot that has not run yet is not said to have");
        rows.GetRawText().ShouldNotContain("already run", Case.Insensitive);

        // Control: the finished one is refused with the finished-one-shot sentence, and is not offered.
        var (refused, _) = await SendTrackedAsync(Act.Run, w.MemberA, finished.Id);
        refused.Status.ShouldBe(409, refused.Body);
        JsonDocument.Parse(refused.Body).RootElement.GetProperty("title").GetString().ShouldBe("That job has already run. Make a new one to run it again.");
        RowOf(rows, finished.Id).GetProperty("canRunNow").GetBoolean().ShouldBeFalse();
    }

    /// <summary>
    /// A job that is "Due now" (its time has come and no tick has claimed it) is run now by taking its due run, as a claim would: one
    /// run in all, not the manual one and then the tick's. A one-shot is then done; a recurring job's next run moves on.
    /// </summary>
    [Fact]
    public async Task run_now_on_a_job_that_is_due_takes_the_due_run_so_a_tick_does_not_run_it_again()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var reminder = Once(w, MondayAt8NewYork, "Due reminder");
        var weekly = Weekly(w, name: "Given back summary"); // due Monday 8:00 and never claimed, as a job given back under the switch is
        await InsertAsync(reminder, weekly);
        f.ClockAt(MondayAt8NewYork.AddSeconds(20));
        f.Model.Script(new FakeStep("Remember."), new FakeStep("Here is your week."), new FakeStep("A second run that must not happen."));

        (await SendTrackedAsync(Act.Run, w.MemberA, reminder.Id)).Reply.Status.ShouldBe(202);
        (await SendTrackedAsync(Act.Run, w.MemberA, weekly.Id)).Reply.Status.ShouldBe(202);
        f.Model.Calls.Count.ShouldBe(2, "one run each");

        await f.TickJobsAsync(MondayAt8NewYork.AddSeconds(50));

        f.Model.Calls.Count.ShouldBe(2, "the tick found nothing left due: the due run was the one run now took");
        var done = await JobAsync(reminder.Id);
        (done.State, done.NextRunAt, done.Last!.Outcome).ShouldBe((JobState.Done, null, JobOutcomes.Posted));
        var again = await JobAsync(weekly.Id);
        (again.State, again.NextRunAt, again.Last!.Outcome).ShouldBe((JobState.On, NextMondayAt8NewYork, JobOutcomes.Posted));
    }

    /// <summary>
    /// A one-shot still ahead, over today's budget, run now: the stored reason must not say it is not run again, because it is: it
    /// stays On and runs at its own time. EXPECTED RED on this branch until Task 6's fix to <c>JobRuns.WhatNext</c>/<c>IsOnce</c> (a one-shot
    /// is "not run again" only when its <c>NextRunAt</c> is null) merges: Task 7 must merge after Task 6. Review 1, I2.
    /// </summary>
    [Fact]
    public async Task over_budget_run_now_on_a_one_shot_still_ahead_does_not_say_it_is_not_run_again()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var ahead = Once(w, MondayAt8NewYork);
        ahead.TokensDay = new DateOnly(2030, 11, 23);
        ahead.TokensToday = 1_000_000;
        await InsertAsync(ahead);
        f.ClockAt(MondayAt8NewYork.AddDays(-2)); // Saturday 23 November in New York

        var (accepted, _) = await SendTrackedAsync(Act.Run, w.MemberA, ahead.Id);

        accepted.Status.ShouldBe(202, accepted.Body);
        var after = await JobAsync(ahead.Id);
        (after.State, after.NextRunAt).ShouldBe((JobState.On, (DateTimeOffset?)MondayAt8NewYork), "it is still ahead, so it is still on");
        after.Last.ShouldNotBeNull().Outcome.ShouldBe(JobOutcomes.OverBudget);
        after.Last!.Error.ShouldNotBeNull().ShouldNotContain("isn't run again", Case.Insensitive, "it will run at its own time");
        (await ListAsync(w.MemberA)).Body.ShouldNotContain("isn't run again", Case.Insensitive);
    }

    /// <summary>
    /// A one-shot that failed and is waiting on its retry rung (due 13:00, retry 13:05) is run now at 13:02: that IS the retry. It runs
    /// once, as the one-shot's own run (due 13:00), and is then Done; the rung's time finds nothing left to run (review 1, R-I1).
    /// </summary>
    [Fact]
    public async Task run_now_on_a_one_shot_waiting_on_its_retry_is_the_retry_and_it_runs_once()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        var ladder = Once(w, MondayAt8NewYork, "Reminder on its ladder");
        ladder.Attempt = 1;
        ladder.NextRunAt = MondayAt8NewYork.AddMinutes(5);
        ladder.Last = new JobLast(MondayAt8NewYork, MondayAt8NewYork, JobOutcomes.Failed, null, "The run didn't finish.");
        await InsertAsync(ladder);
        f.ClockAt(MondayAt8NewYork.AddMinutes(2));
        f.Model.Script(new FakeStep("Remember."), new FakeStep("A second post that must not happen."));

        var (accepted, _) = await SendTrackedAsync(Act.Run, w.MemberA, ladder.Id);

        accepted.Status.ShouldBe(202, accepted.Body);
        f.Model.Calls.Count.ShouldBe(1);
        var after = await JobAsync(ladder.Id);
        (after.State, after.NextRunAt, after.Last!.Outcome, after.Last.DueAt).ShouldBe((JobState.Done, null, JobOutcomes.Posted, MondayAt8NewYork),
            "done, and its lateness is from its own time");

        await f.TickJobsAsync(MondayAt8NewYork.AddMinutes(5).AddSeconds(10));

        f.Model.Calls.Count.ShouldBe(1, "the rung's time found nothing to retry");
    }

    // ---------------------------------------------------------------- Pause and resume

    [Fact]
    public async Task pause_turns_the_job_off_and_says_who_paused_it()
    {
        var w = await f.SkillWorldAsync();
        var job = Weekly(w);
        var paused = Pause(Weekly(w, name: "Already paused"));
        await InsertAsync(job, paused);

        (await SendAsync(Act.Pause, w.MemberA, job.Id)).Status.ShouldBe(204);
        var after = await JobAsync(job.Id);
        (after.State, after.PausedBy, after.PausedWhy).ShouldBe((JobState.Paused, (Guid?)w.MemberA, "Paused on the Jobs page."));

        // Control: a job that is not on is refused with JobChanges' sentence, and left as it was.
        var before = await JobAsync(paused.Id);
        var refused = await SendAsync(Act.Pause, w.MemberA, paused.Id);
        refused.Status.ShouldBe(409, refused.Body);
        JsonDocument.Parse(refused.Body).RootElement.GetProperty("title").GetString().ShouldBe("The job isn't on.");
        (await JobAsync(paused.Id)).Version.ShouldBe(before.Version);
    }

    /// <summary>
    /// Resume sets the next run from the clock, not from the old next run: a job paused for months and resumed on a Wednesday runs next
    /// Monday at 8:00 in New York, and what came due meanwhile is not run.
    /// </summary>
    [Fact]
    public async Task resume_recomputes_from_now()
    {
        var w = await f.SkillWorldAsync();
        var job = Pause(Weekly(w));
        job.NextRunAt = MondayAt8NewYork.AddDays(-84);
        job.FaultStreak = 3;
        await InsertAsync(job);
        f.ClockAt(Wednesday);

        (await SendAsync(Act.Resume, w.MemberA, job.Id)).Status.ShouldBe(204);

        var after = await JobAsync(job.Id);
        (after.State, after.PausedBy, after.PausedWhy, after.FaultStreak).ShouldBe((JobState.On, null, null, 0));
        after.NextRunAt.ShouldBe(new DateTimeOffset(2030, 12, 2, 13, 0, 0, TimeSpan.Zero), "Monday 2 December, 8:00 in New York: the first Monday after Wednesday 27 November");
        after.Run.ShouldBeNull();
    }

    /// <summary>
    /// A paused one-shot whose time has passed cannot be resumed: the route refuses with JobChanges' sentence and the page offers no
    /// Resume. A paused one-shot still ahead is the control, and a paused job of any kind says why in its own words.
    /// </summary>
    [Fact]
    public async Task a_spent_one_shot_is_not_offered_resume_and_is_refused_it()
    {
        var w = await f.SkillWorldAsync();
        var spent = Pause(Once(w, Wednesday.AddDays(-3), "Spent reminder"));
        var ahead = Pause(Once(w, Wednesday.AddDays(3), "Reminder ahead"));
        await InsertAsync(spent, ahead);
        f.ClockAt(Wednesday);

        var rows = await RowsAsync(w.MemberA);
        RowOf(rows, spent.Id).GetProperty("canResume").GetBoolean().ShouldBeFalse();
        RowOf(rows, spent.Id).GetProperty("resumeRefusal").GetString()
            .ShouldBe("It can't be resumed because its time has already passed. Make a new job to run it again.", "the page shows the server's own sentence");
        RowOf(rows, ahead.Id).GetProperty("canResume").GetBoolean().ShouldBeTrue();
        RowOf(rows, ahead.Id).GetProperty("resumeRefusal").ValueKind.ShouldBe(JsonValueKind.Null);

        var before = await JobAsync(spent.Id);
        var refused = await SendAsync(Act.Resume, w.MemberA, spent.Id);
        refused.Status.ShouldBe(409, refused.Body);
        JsonDocument.Parse(refused.Body).RootElement.GetProperty("title").GetString()
            .ShouldBe("It can't be resumed because its time has already passed. Make a new job to run it again.");
        (await JobAsync(spent.Id)).Version.ShouldBe(before.Version);

        (await SendAsync(Act.Resume, w.MemberA, ahead.Id)).Status.ShouldBe(204);
        (await JobAsync(ahead.Id)).NextRunAt.ShouldBe(Wednesday.AddDays(3));
    }

    /// <summary>
    /// A job an admin paused (authority slice 1, Task 7; decision 5): its owner's page shows "Paused by an admin." and offers Resume, and the
    /// owner's resume turns it on at once, clearing who paused it and why, as for any pause.
    /// </summary>
    [Fact]
    public async Task the_owner_resumes_an_admin_paused_job_at_once()
    {
        var w = await f.SkillWorldAsync();
        var job = Weekly(w);
        await InsertAsync(job);
        f.ClockAt(MondayAt8NewYork.AddDays(-2));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(w.Admin); s.Post.Url($"/api/admin/jobs/{job.Id}/pause"); s.StatusCodeShouldBe(204); })));

        var row = RowOf(await RowsAsync(w.MemberA), job.Id);
        (row.GetProperty("state").GetString(), row.GetProperty("pausedWhy").GetString(), row.GetProperty("canResume").GetBoolean())
            .ShouldBe(("paused", "Paused by an admin.", true));

        (await SendAsync(Act.Resume, w.MemberA, job.Id)).Status.ShouldBe(204);
        var after = await JobAsync(job.Id);
        (after.State, after.PausedBy, after.PausedWhy).ShouldBe((JobState.On, (Guid?)null, (string?)null));
        after.NextRunAt.ShouldBe(MondayAt8NewYork);
    }

    /// <summary>
    /// Accepted (R2): a one-time job an admin paused, whose time then passes, cannot be resumed; its owner gets JobChanges' sentence (the
    /// notice said so in advance).
    /// </summary>
    [Fact]
    public async Task a_paused_one_time_job_whose_time_passed_cannot_be_resumed()
    {
        var w = await f.SkillWorldAsync();
        var once = Once(w, Wednesday);
        await InsertAsync(once);
        f.ClockAt(Wednesday.AddDays(-1));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(w.Admin); s.Post.Url($"/api/admin/jobs/{once.Id}/pause"); s.StatusCodeShouldBe(204); })));
        f.ClockAt(Wednesday.AddHours(1));

        var refused = await SendAsync(Act.Resume, w.MemberA, once.Id);
        refused.Status.ShouldBe(409, refused.Body);
        JsonDocument.Parse(refused.Body).RootElement.GetProperty("title").GetString().ShouldBe(JobChanges.TimePassed);
        (await JobAsync(once.Id)).State.ShouldBe(JobState.Paused);
    }

    // ---------------------------------------------------------------- Delete

    /// <summary>
    /// Delete removes the job (and only that one). A run in flight is not stopped: when its turn ends, its end finds no job and
    /// does nothing (no failure, nothing written).
    /// </summary>
    [Fact]
    public async Task delete_removes_the_job_and_a_run_in_flight_finds_nothing_to_end()
    {
        var w = await f.SkillWorldAsync();
        var job = Running(Weekly(w));
        var other = Weekly(w, name: "Other summary");
        await InsertAsync(job, other);

        (await SendAsync(Act.Delete, w.MemberA, job.Id)).Status.ShouldBe(204);

        await using (var q = Store.QuerySession())
        {
            var names = (await q.Query<Job>().ToListAsync()).Select(j => j.Name).ToList();
            names.ShouldBe(["Other summary"]);
        }
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new JobRunEnded(job.Id, Guid.NewGuid(), JobEndings.Completed));
        (await ListAsync(w.MemberA)).Status.ShouldBe(200);
    }

    // ---------------------------------------------------------------- The list

    /// <summary>What a job holds that a person's page has no use for stays on the server: the script, the fetched addresses, the instruction.</summary>
    [Fact]
    public async Task the_list_never_holds_the_script()
    {
        var w = await f.SkillWorldAsync();
        var job = Weekly(w, name: "Price page");
        job.Instruction = "INSTRUCTION-TEXT-ONLY-THE-MODEL-SEES";
        job.Check = new JobCheck(["https://example.test/FETCHED-ADDRESS"], "print('SCRIPT-TEXT-OF-THE-CHECK')");
        await InsertAsync(job);

        var reply = await ListAsync(w.MemberA);

        reply.Status.ShouldBe(200);
        reply.Body.ShouldContain("Price page", Case.Sensitive, "control: the row is there");
        reply.Body.ShouldNotContain("SCRIPT-TEXT-OF-THE-CHECK");
        reply.Body.ShouldNotContain("FETCHED-ADDRESS");
        reply.Body.ShouldNotContain("INSTRUCTION-TEXT-ONLY-THE-MODEL-SEES");
    }

    /// <summary>
    /// The row says what really happened: the state, whether a run is under way, the stored last run with its outcome and its plain
    /// reason, how late it ran, the schedule in words, and the day's tokens (only today's, in the job's own zone). A run that was
    /// given back (nothing ran while jobs were paused) is On, with its next run still at the time it was due.
    /// </summary>
    [Fact]
    public async Task the_list_says_what_really_happened()
    {
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);
        var due = Wednesday.AddHours(-30);

        var posted = Weekly(w, name: "A posted");
        posted.NextRunAt = NextMondayAt8NewYork;
        posted.Last = new JobLast(MondayAt8NewYork.AddDays(-2), MondayAt8NewYork.AddDays(-2).AddMinutes(6), JobOutcomes.Posted, Guid.NewGuid(), null);
        posted.TokensToday = 1234;
        posted.TokensDay = new DateOnly(2030, 11, 27);

        var quiet = Weekly(w, name: "B nothing new");
        quiet.Last = new JobLast(due, due, JobOutcomes.NothingNew, null, null);
        quiet.TokensToday = 777;
        quiet.TokensDay = new DateOnly(2030, 11, 26); // yesterday in New York: not today's

        var failed = Weekly(w, name: "C failed");
        failed.Last = new JobLast(due, due.AddMinutes(1), JobOutcomes.Failed, null, "The run didn't finish. The job runs again at its next time.");

        var running = Running(Weekly(w, name: "D running"));

        var paused = Pause(Weekly(w, name: "E paused"));
        paused.PausedWhy = "Paused because its agent is no longer in the private chat. It won't run unless it is resumed.";
        paused.PausedBy = null;

        var done = Once(w, Wednesday.AddDays(-5), "F done");
        done.State = JobState.Done;
        done.NextRunAt = null;
        done.DoneAt = Wednesday.AddDays(-5);
        done.Last = new JobLast(Wednesday.AddDays(-5), Wednesday.AddDays(-5), JobOutcomes.Posted, Guid.NewGuid(), null);

        var givenBack = Weekly(w, name: "G given back");
        givenBack.NextRunAt = due; // due, not run: jobs were paused for everyone when its run started

        await InsertAsync(posted, quiet, failed, running, paused, done, givenBack);

        var rows = await RowsAsync(w.MemberA);

        rows.GetProperty("dailyTokens").GetInt64().ShouldBe(1_000_000);
        rows.GetProperty("jobs").EnumerateArray().Select(r => r.GetProperty("name").GetString())
            .ShouldBe(["A posted", "B nothing new", "C failed", "D running", "E paused", "F done", "G given back"], "by name");

        var p = RowOf(rows, posted.Id);
        p.GetProperty("agent").GetString().ShouldBe(SkillWorld.Agent);
        p.GetProperty("timeZone").GetString().ShouldBe("America/New_York", "the zone its schedule and its times are read in");
        p.GetProperty("schedule").GetString().ShouldBe("Mondays at 8:00 · America/New_York");
        (p.GetProperty("state").GetString(), p.GetProperty("running").GetBoolean()).ShouldBe(("on", false));
        p.GetProperty("last").GetProperty("outcome").GetString().ShouldBe("posted");
        p.GetProperty("last").GetProperty("lateSeconds").GetInt32().ShouldBe(360);
        p.GetProperty("last").GetProperty("reason").ValueKind.ShouldBe(JsonValueKind.Null);
        p.GetProperty("tokensToday").GetInt64().ShouldBe(1234);
        p.GetProperty("nextRunAt").GetDateTimeOffset().ShouldBe(NextMondayAt8NewYork);

        var q = RowOf(rows, quiet.Id);
        q.GetProperty("last").GetProperty("outcome").GetString().ShouldBe("nothing-new");
        q.GetProperty("tokensToday").GetInt64().ShouldBe(0, "yesterday's tokens are not today's");

        var x = RowOf(rows, failed.Id);
        x.GetProperty("last").GetProperty("outcome").GetString().ShouldBe("failed");
        x.GetProperty("last").GetProperty("reason").GetString().ShouldBe("The run didn't finish. The job runs again at its next time.");
        x.GetProperty("last").GetProperty("lateSeconds").GetInt32().ShouldBe(60);

        var r = RowOf(rows, running.Id);
        (r.GetProperty("state").GetString(), r.GetProperty("running").GetBoolean()).ShouldBe(("on", true));
        (r.GetProperty("canPause").GetBoolean(), r.GetProperty("canRunNow").GetBoolean()).ShouldBe((true, false), "a run is under way");
        r.GetProperty("last").ValueKind.ShouldBe(JsonValueKind.Null);

        var s = RowOf(rows, paused.Id);
        s.GetProperty("state").GetString().ShouldBe("paused");
        s.GetProperty("pausedWhy").GetString().ShouldBe(paused.PausedWhy);
        (s.GetProperty("canPause").GetBoolean(), s.GetProperty("canResume").GetBoolean(), s.GetProperty("canRunNow").GetBoolean()).ShouldBe((false, true, false));
        s.GetProperty("resumeRefusal").ValueKind.ShouldBe(JsonValueKind.Null, "a job that can be resumed has nothing to say about it");

        var d = RowOf(rows, done.Id);
        d.GetProperty("state").GetString().ShouldBe("done");
        d.GetProperty("schedule").GetString().ShouldStartWith("Once, on ");
        d.GetProperty("nextRunAt").ValueKind.ShouldBe(JsonValueKind.Null);
        (d.GetProperty("canPause").GetBoolean(), d.GetProperty("canResume").GetBoolean(), d.GetProperty("canRunNow").GetBoolean()).ShouldBe((false, false, false));

        var g = RowOf(rows, givenBack.Id);
        (g.GetProperty("state").GetString(), g.GetProperty("running").GetBoolean()).ShouldBe(("on", false));
        g.GetProperty("nextRunAt").GetDateTimeOffset().ShouldBe(due, "still due at the time it was due");
        g.GetProperty("last").ValueKind.ShouldBe(JsonValueKind.Null);
        g.GetProperty("canRunNow").GetBoolean().ShouldBeTrue();
    }

    /// <summary>
    /// What a row offers is what its route does: for every kind of job, a flag that is true is a success, and one that is false is a
    /// 409 with a sentence, never the other way about. A Run now that is offered is sent, and must be accepted (202).
    /// </summary>
    [Fact]
    public async Task the_rows_flags_match_what_the_routes_do()
    {
        var w = await f.SkillWorldAsync();
        f.ClockAt(Wednesday);

        Job[] Kinds(string tag) =>
        [
            Weekly(w, name: $"{tag} on"),
            Running(Weekly(w, name: $"{tag} running")),
            Pause(Weekly(w, name: $"{tag} paused")),
            Pause(Once(w, Wednesday.AddDays(-3), $"{tag} spent")),
            Pause(Once(w, Wednesday.AddDays(3), $"{tag} ahead")),
            Once(w, Wednesday.AddDays(3), $"{tag} one-shot on"),
            Done(Once(w, Wednesday.AddDays(-3), $"{tag} done")),
        ];
        static Job Done(Job job)
        {
            job.State = JobState.Done;
            job.NextRunAt = null;
            return job;
        }

        var pauses = Kinds("pause");
        var resumes = Kinds("resume");
        var runs = Kinds("run");
        await InsertAsync([.. pauses, .. resumes, .. runs]);
        var rows = await RowsAsync(w.MemberA);

        var checks = 0;
        foreach (var (act, flag, jobs) in new[] { (Act.Pause, "canPause", pauses), (Act.Resume, "canResume", resumes), (Act.Run, "canRunNow", runs) })
        {
            foreach (var job in jobs)
            {
                var offered = RowOf(rows, job.Id).GetProperty(flag).GetBoolean();
                // A run now that is offered is sent for real (it starts a turn, so the model is scripted and the run waited for): an
                // offer the route then refuses is the one case this test exists for.
                if (act == Act.Run && offered) f.Model.Script(new FakeStep("Here it is."));
                var reply = act == Act.Run ? (await SendTrackedAsync(act, w.MemberA, job.Id)).Reply : await SendAsync(act, w.MemberA, job.Id);
                (reply.Status is 204 or 202).ShouldBe(offered, $"{job.Name}: {flag} is {offered}, the route answered {reply.Status} {reply.Body}");
                if (!offered) reply.Status.ShouldBe(409, job.Name);
                checks++;
            }
        }
        checks.ShouldBeGreaterThan(15, "control: the flags were compared with the routes");
    }

    [Fact]
    public async Task create_update_detail_and_schedule_preview_endpoints_work_and_keep_list_script_free()
    {
        var w = await f.SkillWorldAsync();

        // Schedule preview
        var previewRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { cron = "0 9 * * 1-5", timeZone = "America/New_York" }).ToUrl("/api/jobs/preview-schedule");
            s.StatusCodeShouldBe(200);
        });
        using var previewDoc = JsonDocument.Parse(previewRes.ReadAsText());
        previewDoc.RootElement.GetProperty("valid").GetBoolean().ShouldBeTrue();
        previewDoc.RootElement.GetProperty("nextRuns").GetArrayLength().ShouldBe(3);

        // Invalid <5 min schedule returns valid: false
        var badPreview = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { cron = "* * * * *", timeZone = "UTC" }).ToUrl("/api/jobs/preview-schedule");
            s.StatusCodeShouldBe(200);
        });
        using var badDoc = JsonDocument.Parse(badPreview.ReadAsText());
        badDoc.RootElement.GetProperty("valid").GetBoolean().ShouldBeFalse();

        // Create job via POST /api/jobs
        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new
            {
                name = "Weekday Digest",
                agent = SkillWorld.Agent,
                cron = "0 9 * * 1-5",
                timeZone = "America/New_York",
                instruction = "SECRET-JOB-PROMPT-TEXT",
                notify = true,
                denyAndCarryOn = true,
            }).ToUrl("/api/jobs");
            s.StatusCodeShouldBe(200);
        });
        using var createDoc = JsonDocument.Parse(createRes.ReadAsText());
        var jobId = createDoc.RootElement.GetProperty("id").GetGuid();

        // List still never leaks instruction
        var listReply = await ListAsync(w.MemberA);
        listReply.Status.ShouldBe(200);
        listReply.Body.ShouldContain("Weekday Digest");
        listReply.Body.ShouldNotContain("SECRET-JOB-PROMPT-TEXT");

        // Owner GET /api/jobs/{id} returns instruction + nextRuns + recentRuns
        var detailRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Get.Url($"/api/jobs/{jobId}");
            s.StatusCodeShouldBe(200);
        });
        using var detailDoc = JsonDocument.Parse(detailRes.ReadAsText());
        detailDoc.RootElement.GetProperty("instruction").GetString().ShouldBe("SECRET-JOB-PROMPT-TEXT");
        detailDoc.RootElement.GetProperty("nextRuns").GetArrayLength().ShouldBe(3);

        // Stranger gets 404 on detail and update
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberB);
            s.Get.Url($"/api/jobs/{jobId}");
            s.StatusCodeShouldBe(404);
        });

        // Enable yolo, then edit instruction -> resets yolo
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Put.Json(new { yolo = true }).ToUrl($"/api/jobs/{jobId}/yolo");
            s.StatusCodeShouldBe(204);
        });

        var updateRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Put.Json(new
            {
                name = "Updated Digest",
                cron = "30 9 * * 1-5",
                timeZone = "America/New_York",
                instruction = "UPDATED-PROMPT",
                targetRoomId = w.Shared,
            }).ToUrl($"/api/jobs/{jobId}");
            s.StatusCodeShouldBe(200);
        });
        using var updateDoc = JsonDocument.Parse(updateRes.ReadAsText());
        updateDoc.RootElement.GetProperty("name").GetString().ShouldBe("Updated Digest");
        updateDoc.RootElement.GetProperty("yolo").GetBoolean().ShouldBeFalse();
    }
}
