using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Admin;

namespace Meshstead.Web.Tests.Admin;

/// <summary>
/// The agent's container checkbox on <c>PUT /api/agents/{id}</c> (the agent-machine plan, Task 4, rows 6-8): off by default, admin only,
/// one <see cref="AgentAudit"/> row per change in the same commit, refused while the sandbox cannot take containers, and another org's
/// agent is a 404. The sandbox is the fixture's <see cref="FakeSandbox"/>, a current one unless a row says otherwise.
/// </summary>
[Collection("meshstead")]
public class UpdateAgentMachineTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static object Body(bool? containers = null, string name = "Jules") =>
        containers is null
            ? new { displayName = name, soul = "# Jules", provider = "echo", model = "echo-1" }
            : new { displayName = name, soul = "# Jules", provider = "echo", model = "echo-1", containers };

    private async Task<Guid> AdminWithJulesAsync()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { id = "jules", displayName = "Jules", soul = "# Jules", provider = "echo", model = "echo-1" }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });
        return setup.PersonId;
    }

    private async Task<(int Status, string Body)> PutAsync(Guid person, object body)
    {
        var result = await f.Host.Scenario(s => { s.AsPerson(person); s.Put.Json(body).ToUrl("/api/agents/jules"); s.IgnoreStatusCode(); });
        return (result.Context.Response.StatusCode, await result.ReadAsTextAsync());
    }

    private async Task<bool> StoredAsync()
    {
        await using var q = f.Query();
        return (await q.LoadAsync<AgentDefinition>("jules"))!.MachineContainers;
    }

    private async Task<IReadOnlyList<AgentAudit>> AuditAsync()
    {
        await using var q = f.Query();
        return await q.Query<AgentAudit>().OrderBy(a => a.At).ToListAsync();
    }

    private static string? TitleOf(string problem) => JsonDocument.Parse(problem).RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;

    // ---- 6. off by default, and one audit row per change ------------------------------------------------------

    [Fact]
    public async Task containers_default_off()
    {
        var admin = await AdminWithJulesAsync();
        var amanda = (await f.AddPersonAsync(admin, "Amanda")).PersonId;

        (await StoredAsync()).ShouldBeFalse("a new agent may run containers");
        var view = JsonDocument.Parse(await (await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url("/api/agents"); })).ReadAsTextAsync());
        view.RootElement[0].GetProperty("containers").GetBoolean().ShouldBeFalse();
        // A member's view has id and name only.
        var members = JsonDocument.Parse(await (await f.Host.Scenario(s => { s.AsPerson(amanda); s.Get.Url("/api/agents"); })).ReadAsTextAsync());
        members.RootElement[0].TryGetProperty("containers", out _).ShouldBeFalse();

        // A save that does not say leaves it off, and leaves no row.
        (await PutAsync(admin, Body(name: "Jules II"))).Status.ShouldBe(204);
        (await StoredAsync()).ShouldBeFalse();
        (await AuditAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ticking_writes_one_audit_row()
    {
        var admin = await AdminWithJulesAsync();
        Guid org;
        await using (var q = f.Query()) org = (await q.LoadAsync<AgentDefinition>("jules"))!.OrgId;

        var before = f.Clock.GetUtcNow();
        (await PutAsync(admin, Body(containers: true))).Status.ShouldBe(204);
        (await StoredAsync()).ShouldBeTrue();
        var on = (await AuditAsync()).ShouldHaveSingleItem();
        (on.OrgId, on.AgentId, on.Kind, on.Actor).ShouldBe((org, "jules", AgentAuditKind.ContainersOn, admin));
        on.At.ShouldBeInRange(before, f.Clock.GetUtcNow());

        // The same value again, and a save that does not say: no row. A save of other fields with it on never asks the sandbox.
        (await PutAsync(admin, Body(containers: true))).Status.ShouldBe(204);
        f.Sandbox.Down = true;
        (await PutAsync(admin, Body(name: "Jules II"))).Status.ShouldBe(204);
        (await StoredAsync()).ShouldBeTrue("a save that did not say turned containers off");
        (await AuditAsync()).Count.ShouldBe(1, "a repeat wrote a row");

        // Unticking (even with the sandbox down) writes ContainersOff; again, nothing.
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        var offAt = f.Clock.GetUtcNow();
        (await PutAsync(admin, Body(containers: false))).Status.ShouldBe(204);
        (await PutAsync(admin, Body(containers: false))).Status.ShouldBe(204);
        (await StoredAsync()).ShouldBeFalse();
        (await AuditAsync()).Select(a => a.Kind).ShouldBe([AgentAuditKind.ContainersOn, AgentAuditKind.ContainersOff]);
        (await AuditAsync())[1].At.ShouldBeInRange(offAt, f.Clock.GetUtcNow());
    }

    // ---- 7. refused while the sandbox cannot take containers; another org's agent ------------------------------

    [Fact]
    public async Task ticking_is_refused_over_an_old_image()
    {
        var admin = await AdminWithJulesAsync();
        foreach (var (case_, arrange, title) in new (string, Action, string)[]
        {
            ("an image without the label", () => f.Sandbox.Machine = FakeSandbox.CurrentMachine with { ImageHasContainers = false },
                "The sandbox's runtime image is from before containers; rebuild it (see the README) to turn them on."),
            ("no machine settings at all", () => f.Sandbox.Machine = null,
                "The sandbox's runtime image is from before containers; rebuild it (see the README) to turn them on."),
            ("a sandbox before protocol 3", () => f.Sandbox.Protocol = SandboxProtocol.Current - 1, "Update the sandbox to turn on containers."),
            ("a sandbox that does not answer", () => f.Sandbox.Down = true, "The sandbox can't be reached, so containers can't be turned on."),
        })
        {
            f.Sandbox.Reset();
            arrange();
            var (status, body) = await PutAsync(admin, Body(containers: true));
            status.ShouldBe(409, case_ + ": " + body);
            TitleOf(body).ShouldBe(title, case_);
            (await StoredAsync()).ShouldBeFalse(case_);
            (await AuditAsync()).ShouldBeEmpty(case_);
        }

        // Control: a current sandbox takes it.
        f.Sandbox.Reset();
        (await PutAsync(admin, Body(containers: true))).Status.ShouldBe(204);
        (await StoredAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task another_orgs_agent_is_404()
    {
        await AdminWithJulesAsync();
        var otherOrg = Guid.NewGuid();
        var otherAdmin = Guid.NewGuid();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Insert(new Organization { Id = otherOrg, Name = "Other org" });
            session.Insert(new Person { Id = otherAdmin, OrgId = otherOrg, DisplayName = "Other admin", Role = OrgRole.Admin, HasLogin = true });
            await session.SaveChangesAsync();
        }

        var (status, body) = await PutAsync(otherAdmin, Body(containers: true, name: "Taken"));
        var missing = await f.Host.Scenario(s => { s.AsPerson(otherAdmin); s.Put.Json(Body(containers: true)).ToUrl("/api/agents/nobody"); s.IgnoreStatusCode(); });

        status.ShouldBe(404);
        missing.Context.Response.StatusCode.ShouldBe(404);
        body.ShouldBe(await missing.ReadAsTextAsync(), "another org's agent must not be told apart from one that does not exist");
        (await StoredAsync()).ShouldBeFalse();
        await using var q = f.Query();
        (await q.LoadAsync<AgentDefinition>("jules"))!.DisplayName.ShouldBe("Jules");
        (await AuditAsync()).ShouldBeEmpty();
    }

    // ---- 8. the agent cannot tick its own box ------------------------------------------------------------------

    /// <summary>
    /// Only an admin's PUT changes the stored field, and the stored field is all the core reads for the header (<see cref="MartenMachineFlags"/>,
    /// which <c>MachineFlagWiringTests</c> pins as the host's, on the wire). A member, the person an agent acts for, gets a 403.
    /// </summary>
    [Fact]
    public async Task an_agent_cannot_tick_its_own_box()
    {
        var admin = await AdminWithJulesAsync();
        var amanda = (await f.AddPersonAsync(admin, "Amanda")).PersonId;
        var flags = new MartenMachineFlags(f.Host.DocumentStore());
        var amandasKey = WorkspaceKey.ForPerson(amanda, "jules");

        (await PutAsync(amanda, Body(containers: true))).Status.ShouldBe(403);
        (await StoredAsync()).ShouldBeFalse();
        (await AuditAsync()).ShouldBeEmpty();
        (await flags.ForKeyAsync(amandasKey, default)).ShouldBe(false, "the core would send n=1 without the stored field");

        // Control: the admin's tick is what the core sends for that key.
        (await PutAsync(admin, Body(containers: true))).Status.ShouldBe(204);
        (await flags.ForKeyAsync(amandasKey, default)).ShouldBe(true);
    }
}
