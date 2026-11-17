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
        var (id, subject, job, otherOrg) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // An offset that is not UTC, with sub-second digits: how the list writes a time is part of what a client reads.
        var at = new DateTimeOffset(2026, 11, 13, 10, 30, 15, 123, TimeSpan.FromHours(2));
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var paused = OrgAudit.Of(orgId, OrgAuditKind.JobPaused, admin, at, subject, job);
            paused.Id = id;
            s.Insert(paused);
            // Older, with nobody it was done to: its subject and job are written as null, not left out.
            s.Insert(OrgAudit.Of(orgId, OrgAuditKind.JobsPaused, admin, at.AddHours(-1)));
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
        second.GetProperty("subject").GetRawText().ShouldBe("null");
        second.GetProperty("jobId").GetRawText().ShouldBe("null");
    }
}
