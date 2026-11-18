using System.Text.Json;
using Meshstead.Orgs;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The org's audit of an admin's job acts: the switch for all jobs leaves a row when it changes (<c>PUT /api/admin/jobs-paused</c>),
/// and an admin reads the rows (<c>GET /api/admin/org-audit</c>): whose they are, what they hold, and the JSON a client reads.
/// </summary>
[Collection("meshstead")]
public class AdminOrgAuditTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task PutSwitchAsync(Guid person, bool paused) =>
        await f.Host.Scenario(s => { s.AsPerson(person); s.Put.Json(new { paused }).ToUrl("/api/admin/jobs-paused"); s.StatusCodeShouldBe(204); });

    private async Task<JsonElement[]> ListAsync(Guid person)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/admin/org-audit"); s.StatusCodeShouldBe(200); });
        return JsonDocument.Parse(await r.ReadAsTextAsync()).RootElement.EnumerateArray().ToArray();
    }

    [Fact]
    public async Task turning_jobs_off_for_everyone_and_on_again_leaves_two_audit_rows_with_who_and_when()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;

        var beforeOff = f.Clock.GetUtcNow();
        await PutSwitchAsync(admin, true);
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        var beforeOn = f.Clock.GetUtcNow();
        await PutSwitchAsync(admin, false);
        var afterOn = f.Clock.GetUtcNow();

        var rows = await ListAsync(admin);

        // Newest first: the resume, then the pause.
        rows.Select(r => r.GetProperty("kind").GetString()).ShouldBe(["JobsResumed", "JobsPaused"]);
        rows.ShouldAllBe(r => r.GetProperty("actor").GetGuid() == admin);
        rows.ShouldAllBe(r => r.GetProperty("subject").ValueKind == JsonValueKind.Null && r.GetProperty("jobId").ValueKind == JsonValueKind.Null);
        // The time is the clock's at the PUT (the clock only moves forward, so each lies between the readings around its call).
        rows[0].GetProperty("at").GetDateTimeOffset().ShouldBeInRange(beforeOn, afterOn);
        rows[1].GetProperty("at").GetDateTimeOffset().ShouldBeInRange(beforeOff, beforeOff.AddMinutes(5));
    }

    /// <summary>
    /// Control for the change check: a PUT that sets the switch to what it already is changes nothing, so it adds no row. Counted
    /// against the rows there already were, so it holds whether or not the change before it left one.
    /// </summary>
    [Fact]
    public async Task setting_the_switch_to_what_it_already_is_leaves_no_row()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;

        await PutSwitchAsync(admin, false);   // jobs run already
        var afterNoChange = (await ListAsync(admin)).Length;
        afterNoChange.ShouldBe(0, "turning on what is on leaves no row");

        await PutSwitchAsync(admin, true);
        var afterChange = (await ListAsync(admin)).Length;
        await PutSwitchAsync(admin, true);    // off already
        (await ListAsync(admin)).Length.ShouldBe(afterChange, "turning off what is off adds no row");
    }

    [Fact]
    public async Task the_org_audit_is_the_callers_org_alone_and_keeps_its_json()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        // The older row is another admin's: the list is the org's, not the caller's own acts.
        var otherAdmin = (await f.AddPersonAsync(admin, "Other admin", OrgRole.Admin)).PersonId;
        var (id, subject, job, otherOrg) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // An offset that is not UTC, with sub-second digits: how the list writes a time is part of what a client reads.
        var at = new DateTimeOffset(2026, 11, 13, 10, 30, 15, 123, TimeSpan.FromHours(2));
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var paused = OrgAudit.Of(orgId, OrgAuditKind.JobPaused, admin, at, subject, job);
            paused.Id = id;
            s.Insert(paused);
            // Older, by another admin of the org, with nobody it was done to: its subject and job are written as null, not left out.
            s.Insert(OrgAudit.Of(orgId, OrgAuditKind.JobsPaused, otherAdmin, at.AddHours(-1)));
            // Another org's row, newer than both: never listed.
            s.Insert(OrgAudit.Of(otherOrg, OrgAuditKind.JobsResumed, Guid.NewGuid(), at.AddHours(1)));
            await s.SaveChangesAsync();
        }

        var rows = await ListAsync(admin);

        // Only this org's two rows, newest first; each has exactly these properties, in this order, and no other.
        rows.Length.ShouldBe(2);
        foreach (var row in rows)
            row.EnumerateObject().Select(p => p.Name).ShouldBe(["id", "kind", "actor", "subject", "jobId", "at"]);
        var (first, second) = (rows[0], rows[1]);
        first.GetProperty("id").GetGuid().ShouldBe(id);
        first.GetProperty("actor").GetGuid().ShouldBe(admin);
        first.GetProperty("subject").GetGuid().ShouldBe(subject);
        first.GetProperty("jobId").GetGuid().ShouldBe(job);
        // The raw tokens: an enum is its name, and a time is ISO 8601 with its offset.
        first.GetProperty("kind").GetRawText().ShouldBe("\"JobPaused\"");
        first.GetProperty("at").GetRawText().ShouldBe("\"2026-11-13T10:30:15.123+02:00\"");
        second.GetProperty("kind").GetRawText().ShouldBe("\"JobsPaused\"");
        second.GetProperty("actor").GetGuid().ShouldBe(otherAdmin, "an admin reads the org's acts, not only their own");
        second.GetProperty("subject").GetRawText().ShouldBe("null");
        second.GetProperty("jobId").GetRawText().ShouldBe("null");
    }

    /// <summary>The list holds at most 200 rows, the newest.</summary>
    [Fact]
    public async Task the_org_audit_lists_the_newest_200_rows()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        var start = new DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.Zero);
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            for (var i = 0; i < 201; i++) s.Insert(OrgAudit.Of(orgId, OrgAuditKind.JobsPaused, admin, start.AddMinutes(i)));
            await s.SaveChangesAsync();
        }

        var rows = await ListAsync(admin);

        rows.Length.ShouldBe(200);
        rows[0].GetProperty("at").GetDateTimeOffset().ShouldBe(start.AddMinutes(200));
        rows[^1].GetProperty("at").GetDateTimeOffset().ShouldBe(start.AddMinutes(1), "only the oldest row is left out");
    }

    // ---------------------------------------------------------------- Races on the org document

    private async Task<(int Status, string Body)> PutAsync(Guid person, string url, object body)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Put.Json(body).ToUrl(url); s.IgnoreStatusCode(); });
        return (r.Context.Response.StatusCode, await r.ReadAsTextAsync());
    }

    private async Task<Organization> OrgAsync(Guid orgId)
    {
        await using var q = f.Host.DocumentStore().QuerySession();
        return (await q.LoadAsync<Organization>(orgId))!;
    }

    /// <summary>
    /// Two identical requests that both loaded the org as "on" before either saved are one change, not two. The org's version check
    /// makes the second one lose: it answers 409 and adds no row. (A request that arrives after the first has committed reads the
    /// org as "off" and is a no-op, see <see cref="setting_the_switch_to_what_it_already_is_leaves_no_row"/>.) The gate holds the first
    /// save until the second has loaded and reached its save, so the overlap is certain.
    /// </summary>
    [Fact]
    public async Task two_simultaneous_identical_switch_requests_leave_one_row_and_the_loser_gets_a_409()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        f.OrgGate.Arm();

        var first = PutAsync(admin, "/api/admin/jobs-paused", new { paused = true });
        await f.OrgGate.FirstHeld;
        var second = PutAsync(admin, "/api/admin/jobs-paused", new { paused = true });
        var (a, b) = (await first, await second);

        f.OrgGate.Held.ShouldBe(2, "both requests loaded the org and reached their save");
        (await ListAsync(admin)).Select(r => r.GetProperty("kind").GetString()).ShouldBe(["JobsPaused"], "one change leaves one row");
        (await OrgAsync(orgId)).JobsPaused.ShouldBeTrue();
        a.Status.ShouldBe(204, a.Body);
        b.Status.ShouldBe(409, b.Body);
    }

    /// <summary>
    /// A lost version check answers one fixed sentence, never the exception's text (which names the document's type and its id and would
    /// reach a person's toast). The title stays "Conflict": the Jobs page tells a lost race by it. The sentence is pinned here as a
    /// literal, so a change to it is a decision.
    /// </summary>
    [Fact]
    public async Task a_lost_version_check_answers_one_fixed_sentence_with_no_type_name_or_id()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        f.OrgGate.Arm();

        var first = PutAsync(admin, "/api/admin/jobs-paused", new { paused = true });
        await f.OrgGate.FirstHeld;
        var second = PutAsync(admin, "/api/admin/jobs-paused", new { paused = true });
        await first;
        var (status, body) = await second;

        status.ShouldBe(409, body);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("title").GetString().ShouldBe("Conflict");
        json.RootElement.GetProperty("status").GetInt32().ShouldBe(409);
        json.RootElement.GetProperty("detail").GetString().ShouldBe("This changed while it was being saved. Reload and try again.");
        body.ShouldNotContain("Organization");
        body.ShouldNotContain("Meshstead");
        body.ShouldNotContain("Optimistic");
        body.ShouldNotContain(orgId.ToString());
    }

    /// <summary>
    /// A save of another org setting that loaded the org before the switch was turned off cannot write the old value back over it:
    /// the audit's last row would then say "paused" while jobs run. Its stale save is a 409 and the switch stays as the row says.
    /// </summary>
    [Fact]
    public async Task an_org_setting_saved_from_an_older_read_cannot_undo_the_switch_behind_its_audit_row()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        f.OrgGate.Arm();

        var pausing = PutAsync(admin, "/api/admin/jobs-paused", new { paused = true });
        await f.OrgGate.FirstHeld;
        var settings = PutAsync(admin, "/api/org/tag-rules", new[] { new { tag = "work", visibleOnlyTo = new[] { admin } } });
        var (p, s) = (await pausing, await settings);

        f.OrgGate.Held.ShouldBe(2, "both requests loaded the org and reached their save");
        var org = await OrgAsync(orgId);
        var last = (await ListAsync(admin)).First().GetProperty("kind").GetString();
        (last == "JobsPaused").ShouldBe(org.JobsPaused, "the last audit row says what the switch is");
        org.JobsPaused.ShouldBeTrue();
        org.TagRules.ShouldBeEmpty("the stale save wrote nothing");
        p.Status.ShouldBe(204, p.Body);
        s.Status.ShouldBe(409, s.Body);
    }
}
