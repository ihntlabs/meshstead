using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Admin;
using Meshstead.Web.Lifecycle;
using Wolverine;
using Wolverine.Tracking;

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

    /// <summary>
    /// The PUT, and everything it sets going (an untick's stops): waited for, so no stop of this test reaches the fixture's sandbox while a
    /// later test looks at it.
    /// </summary>
    private async Task<(int Status, string Body)> PutAsync(Guid person, object body)
    {
        (int, string) answer = default;
        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var result = await f.Host.Scenario(s => { s.AsPerson(person); s.Put.Json(body).ToUrl("/api/agents/jules"); s.IgnoreStatusCode(); });
            answer = (result.Context.Response.StatusCode, await result.ReadAsTextAsync());
        }));
        return answer;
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
            ("a sandbox before protocol 3", () => f.Sandbox.Protocol = UpdateAgentEndpoint.ContainersProtocol - 1, "Update the sandbox to turn on containers."),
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

        // Control: a sandbox at the protocol that brought the flag (3) takes it, and so does a later one: the check is not tied to the core's
        // own protocol (while Current is 3 the two are the same; the protocol-3 case goes red the day Current moves on, were it tied).
        UpdateAgentEndpoint.ContainersProtocol.ShouldBe(3);
        foreach (var protocol in new[] { UpdateAgentEndpoint.ContainersProtocol, SandboxProtocol.Current + 1 })
        {
            f.Sandbox.Reset();
            f.Sandbox.Protocol = protocol;
            (await PutAsync(admin, Body(containers: true))).Status.ShouldBe(204, $"protocol {protocol}");
            (await StoredAsync()).ShouldBeTrue();
            (await PutAsync(admin, Body(containers: false))).Status.ShouldBe(204);
        }
    }

    // ---- an untick ends what runs at once ----------------------------------------------------------------------

    /// <summary>
    /// Turning containers off stops each person's own workspace with the agent (the stop removes the machine; the next command makes one
    /// with the normal seal). Turning them on, a repeat and a save that does not say stop nothing; another org's people are not touched.
    /// </summary>
    [Fact]
    public async Task unticking_stops_each_persons_workspace_with_the_agent()
    {
        var admin = await AdminWithJulesAsync();
        var amanda = (await f.AddPersonAsync(admin, "Amanda")).PersonId;
        var outsider = Guid.NewGuid();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var otherOrg = Guid.NewGuid();
            session.Insert(new Organization { Id = otherOrg, Name = "Other org" });
            session.Insert(new Person { Id = outsider, OrgId = otherOrg, DisplayName = "Outsider", Role = OrgRole.Admin, HasLogin = true });
            await session.SaveChangesAsync();
        }
        // The stops of this test's people (the fixture's sandbox is shared by every test of the collection).
        string[] keys = [WorkspaceKey.ForPerson(admin, "jules"), WorkspaceKey.ForPerson(amanda, "jules"), WorkspaceKey.ForPerson(outsider, "jules")];
        List<string> Stopped() => [.. f.Sandbox.Stopped.Where(keys.Contains)];

        (await PutAsync(admin, Body(containers: true))).Status.ShouldBe(204);
        Stopped().ShouldBeEmpty("ticking stopped a workspace");

        (await PutAsync(admin, Body(containers: false))).Status.ShouldBe(204);
        Stopped().ShouldBe([keys[0], keys[1]], ignoreOrder: true);

        f.Sandbox.Stopped.Clear();
        (await PutAsync(admin, Body(containers: false))).Status.ShouldBe(204);
        (await PutAsync(admin, Body(name: "Jules II"))).Status.ShouldBe(204);
        Stopped().ShouldBeEmpty("a save that changed nothing stopped a workspace");
    }

    /// <summary>The decision itself, as a pure function: which stops each change returns.</summary>
    [Fact]
    public void put_returns_a_stop_per_person_only_when_containers_go_off()
    {
        var caller = new Person { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Role = OrgRole.Admin };
        var people = new AgentOrgPeople([caller.Id, Guid.NewGuid()]);
        var rooms = new AgentRooms([], new HashSet<string>());
        AgentDefinition Agent(bool on) => new() { Id = "jules", OrgId = caller.OrgId, DisplayName = "Jules", Provider = "echo", Model = "echo-1", MachineContainers = on };
        var clock = TimeProvider.System;
        var off = new UpdateAgent("Jules", "", "echo", "echo-1", Containers: false);
        var on = new UpdateAgent("Jules", "", "echo", "echo-1", Containers: true);
        var unsaid = new UpdateAgent("Jules", "", "echo", "echo-1");

        var (_, _, stops) = UpdateAgentEndpoint.Put(off, Agent(true), people, rooms, caller, clock);
        stops.ShouldBe(people.Ids.Select(p => (object)new StopWorkspace(WorkspaceKey.ForPerson(p, "jules"))).ToList());
        UpdateAgentEndpoint.Put(on, Agent(false), people, rooms, caller, clock).Item3.ShouldBeEmpty("ticking returned stops");
        UpdateAgentEndpoint.Put(off, Agent(false), people, rooms, caller, clock).Item3.ShouldBeEmpty("an untick of an unticked agent returned stops");
        UpdateAgentEndpoint.Put(unsaid, Agent(true), people, rooms, caller, clock).Item3.ShouldBeEmpty("a save that did not say returned stops");
    }

    /// <summary>
    /// Turning an agent's containers off stops the machine of each shared room that lists it and whose flag turns off with it: no other
    /// agent of the room has containers (Task 6). A room that still has another ticked agent keeps its machine, as does a room that does not
    /// list the agent, and another org's room that lists an agent of the same id is not touched. Ticking stops nothing.
    /// </summary>
    [Fact]
    public async Task unticking_stops_the_machines_of_the_rooms_it_was_the_last_ticked_agent_of()
    {
        var admin = await AdminWithJulesAsync();
        Guid org;
        await using (var q = f.Query()) org = (await q.LoadAsync<Person>(admin))!.OrgId;
        Room NewRoom(Guid inOrg, params string[] agents) => new() { Id = Guid.NewGuid(), OrgId = inOrg, Kind = RoomKind.Shared, Name = "r", Agents = [.. agents] };
        var alone = NewRoom(org, "jules");
        var withPlain = NewRoom(org, "jules", "plain");
        var withBoxy = NewRoom(org, "jules", "boxy");
        var without = NewRoom(org, "boxy");
        var outsiders = NewRoom(Guid.NewGuid(), "jules");
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new AgentDefinition { Id = "boxy", OrgId = org, DisplayName = "Boxy", Provider = "echo", Model = "echo-1", MachineContainers = true });
            session.Store(new AgentDefinition { Id = "plain", OrgId = org, DisplayName = "Plain", Provider = "echo", Model = "echo-1" });
            session.Store(alone, withPlain, withBoxy, without, outsiders);
            await session.SaveChangesAsync();
        }
        string[] keys = [.. new[] { alone, withPlain, withBoxy, without, outsiders }.Select(r => WorkspaceKey.ForRoom(r.Id))];
        List<string> Stopped() => [.. f.Sandbox.Stopped.Where(keys.Contains)];

        (await PutAsync(admin, Body(containers: true))).Status.ShouldBe(204);
        Stopped().ShouldBeEmpty("ticking stopped a room's machine");

        (await PutAsync(admin, Body(containers: false))).Status.ShouldBe(204);
        Stopped().ShouldBe([WorkspaceKey.ForRoom(alone.Id), WorkspaceKey.ForRoom(withPlain.Id)], ignoreOrder: true);
    }

    /// <summary>The rooms' part of the decision, as a pure function: a stop for each room whose flag turns off with the agent's.</summary>
    [Fact]
    public void put_stops_a_room_only_when_no_other_agent_of_it_has_containers()
    {
        var caller = new Person { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Role = OrgRole.Admin };
        var people = new AgentOrgPeople([]);
        AgentRoom alone = new(Guid.NewGuid(), ["jules"]), withPlain = new(Guid.NewGuid(), ["plain", "jules"]), withBoxy = new(Guid.NewGuid(), ["boxy", "jules"]);
        var rooms = new AgentRooms([alone, withPlain, withBoxy], new HashSet<string> { "jules", "boxy" });
        var agent = new AgentDefinition { Id = "jules", OrgId = caller.OrgId, DisplayName = "Jules", Provider = "echo", Model = "echo-1", MachineContainers = true };

        var (_, _, stops) = UpdateAgentEndpoint.Put(new UpdateAgent("Jules", "", "echo", "echo-1", Containers: false), agent, people, rooms, caller, TimeProvider.System);
        stops.ShouldBe(new List<object> { new StopWorkspace(WorkspaceKey.ForRoom(alone.Id)), new StopWorkspace(WorkspaceKey.ForRoom(withPlain.Id)) });
        var unchanged = new AgentDefinition { Id = "jules", OrgId = caller.OrgId, DisplayName = "Jules", Provider = "echo", Model = "echo-1", MachineContainers = false };
        UpdateAgentEndpoint.Put(new UpdateAgent("Jules", "", "echo", "echo-1", Containers: true), unchanged, people, rooms, caller, TimeProvider.System).Item3
            .ShouldBeEmpty("ticking returned stops");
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
