using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Npgsql;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// The org's switch for workspace network, through the real endpoints and the real store: on until an admin turns it off (an org stored
/// before the switch existed included), turned off or on by an admin only, one audit row for a change and none for no change, and a turn-off
/// that is sent for the org in the commit that stores it. What a cut does to a window and its connections is <c>EgressWindows</c>' own
/// tests' (E1-3); until its bodies exist, the cut spec claims the message the handler is given. The other rules of the switch are in <see cref="Api.WorkspaceNetworkTests"/> and <see cref="Api.AdminSandboxTests"/>.
/// </summary>
[BobcatFeature("The org's workspace network")]
public class WorkspaceNetworkSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private Guid _admin;
    private Guid _org;
    private Guid _member;
    private Guid _otherOrg;
    private DateTimeOffset _before;

    // ---------------------------------------------------------------- Default: on

    /// <summary>
    /// A new org, and an org stored before the switch existed (no such field in its stored document), have workspace network, and say so:
    /// the stored field is the inverse, so reading a missing one as "off" would cut every existing org off at the upgrade. Only an org an
    /// admin turned it off for does not.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | stored                   | on    |
        | no field                 | true  |
        | off                      | false |
        """)]
    public async Task an_org_has_workspace_network_until_an_admin_turns_it_off(string stored, bool on)
    {
        // Given an org whose workspace network is stored as {stored}
        await AnOrgWithAnAdmin();
        await TheOrgsWorkspaceNetworkIsStoredAs(stored);

        // When the admin opens the sandbox page's view
        await WhenRequested("the admin reads the sandbox view", _admin, s => s.Get.Url("/api/admin/sandbox"), answers: 200);

        // Then workspace network is {on}, and nobody is named as having changed it
        await TheViewSaysWorkspaceNetworkIsOnAndNobodyChangedIt(on);
    }

    // ---------------------------------------------------------------- Turning it off cuts

    /// <summary>
    /// Floor: turning workspace network off stores it and sends one cut for the admin's org, in the commit that stores it (the message
    /// is handled by the cut handler, which asks the windows to cut that org), and none for another org: another org with its own admin
    /// keeps its network. Claimed from the act's own handled messages, so a cut made by the endpoint itself before the commit, with no
    /// message, is not one. E1-3 upgrades this to real windows: the plan's "and refuses the next connection".
    /// </summary>
    [BobcatSpec]
    public async Task turning_workspace_network_off_sends_one_cut_for_the_org_in_the_commit_and_none_for_another()
    {
        // Given an org whose workspace network is on
        await AnOrgWithAnAdmin();
        // And another org, with an admin of its own, whose workspace network is on
        await AnotherOrgWithWorkspaceNetworkOn();

        // When the admin turns workspace network off
        await TheAdminTurnsWorkspaceNetworkTo(on: false, answers: 204);

        // Then the org's workspace network is off
        await TheOrgsWorkspaceNetworkIs(_org, on: false);
        // And one cut was handled for the org, and none for another org
        TheCutsHandledWereTheOrgsOnly();
        // And the other org still has workspace network
        await TheOrgsWorkspaceNetworkIs(_otherOrg, on: true);
    }

    // ---------------------------------------------------------------- The audit

    /// <summary>
    /// A change leaves one audit row naming the admin and the time, and only turning it off cuts relays; setting it to what it already
    /// is changes nothing: no row, no cut. Each row says what it starts from, what the admin sets, and what then holds.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | before | after | rows                | cuts |
        | on     | off   | WorkspaceNetworkOff | 1    |
        | off    | on    | WorkspaceNetworkOn  | 0    |
        | on     | on    | none                | 0    |
        | off    | off   | none                | 0    |
        """)]
    public async Task turning_it_on_or_off_leaves_one_audit_row_naming_the_admin_and_setting_it_to_what_it_is_leaves_none(
        string before, string after, string rows, int cuts)
    {
        // Given an org whose workspace network is {before}
        await AnOrgWithAnAdmin();
        await TheOrgsWorkspaceNetworkIsStoredAs(before);

        // When the admin sets workspace network {after}
        await TheAdminTurnsWorkspaceNetworkTo(on: after == "on", answers: 204);

        // Then the org's audit holds exactly {rows}, each naming the admin and the time of the change
        await TheOrgsAuditHoldsExactly(rows);
        // And {cuts} cuts were handled for the org
        TheCutsHandledWere(cuts);
    }

    // ---------------------------------------------------------------- Who may

    /// <summary>
    /// Floor: a member cannot turn workspace network off or on (a 403): it stays as it was, no audit row is written and nothing is cut.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | before | tries |
        | on     | off   |
        | off    | on    |
        """)]
    public async Task a_member_cannot_turn_workspace_network_off_or_on(string before, string tries)
    {
        // Given an org whose workspace network is {before}, with a member
        await AnOrgWithAnAdmin();
        await AMemberOfTheOrg();
        await TheOrgsWorkspaceNetworkIsStoredAs(before);

        // When the member tries to turn it {tries}
        await TheMemberTriesToTurnWorkspaceNetworkTo(on: tries == "on");

        // Then workspace network is still {before}
        await TheOrgsWorkspaceNetworkIs(_org, on: before == "on");
        // And no audit row was written
        await NoAuditRowWasWritten();
        // And no cut was handled
        TheCutsHandledWere(0);
    }

    // ---------------------------------------------------------------- Steps

    [Given("an org with an admin")]
    public async Task AnOrgWithAnAdmin()
    {
        _admin = (await F.SetupOrgAsync("Admin")).PersonId;
        _org = await F.OrgOfAsync(_admin);
        _before = F.Clock.GetUtcNow();
    }

    [Given("a member of the org")]
    public async Task AMemberOfTheOrg() => _member = (await F.AddPersonAsync(_admin, "Member")).PersonId;

    [Given("another org, with an admin of its own, whose workspace network is on")]
    public async Task AnotherOrgWithWorkspaceNetworkOn()
    {
        _otherOrg = Guid.NewGuid();
        await using var session = F.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Insert(new Organization { Id = _otherOrg, Name = "Other org" });
        session.Insert(new Person { Id = Guid.NewGuid(), OrgId = _otherOrg, DisplayName = "Other admin", Role = OrgRole.Admin, HasLogin = true });
        await session.SaveChangesAsync();
    }

    /// <summary><c>no field</c> is a stored document with no <c>WorkspaceNetworkOff</c> key at all, as one from before the field was.</summary>
    [Given("the org's workspace network is stored as {stored}")]
    public async Task TheOrgsWorkspaceNetworkIsStoredAs(string stored)
    {
        if (stored == "no field")
        {
            await using var connection = new NpgsqlConnection(F.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"update {F.Host.DocumentStore().Options.DatabaseSchemaName}.mt_doc_organization set data = data - 'WorkspaceNetworkOff' where id = @id", connection);
            command.Parameters.AddWithValue("id", _org);
            Claim(await command.ExecuteNonQueryAsync() == 1, "the org's stored document was changed");
            command.CommandText = $"select data ? 'WorkspaceNetworkOff' from {F.Host.DocumentStore().Options.DatabaseSchemaName}.mt_doc_organization where id = @id";
            Claim(await command.ExecuteScalarAsync() is false, "the stored document has no WorkspaceNetworkOff key");
            return;
        }

        await using var session = F.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var org = (await session.LoadAsync<Organization>(_org)).ShouldNotBeNull();
        org.WorkspaceNetworkOff = stored == "off";
        session.Store(org);
        await session.SaveChangesAsync();
    }

    [When("the admin turns workspace network on: {on}")]
    public Task TheAdminTurnsWorkspaceNetworkTo(bool on, int answers) =>
        WhenRequested($"the admin sets workspace network {(on ? "on" : "off")}", _admin,
            s => s.Put.Json(new { on }).ToUrl("/api/admin/workspace-network"), answers);

    [When("the member tries to turn workspace network on: {on}")]
    public Task TheMemberTriesToTurnWorkspaceNetworkTo(bool on) =>
        WhenRequested($"the member sets workspace network {(on ? "on" : "off")}", _member,
            s => s.Put.Json(new { on }).ToUrl("/api/admin/workspace-network"), answers: 403);

    [Then("the view says workspace network is on: {on}, and nobody is named as having changed it")]
    public async Task TheViewSaysWorkspaceNetworkIsOnAndNobodyChangedIt(bool on)
    {
        using var body = JsonDocument.Parse(await Answered.ShouldNotBeNull().ReadAsTextAsync());
        var network = body.RootElement.GetProperty("network");
        ClaimEqual("on", network.GetProperty("on").GetBoolean(), on);
        ClaimEqual("since", network.GetProperty("since").ValueKind, JsonValueKind.Null);
        ClaimEqual("by", network.GetProperty("byName").ValueKind, JsonValueKind.Null);
    }

    [Then("the org {org}'s workspace network is on: {on}")]
    public async Task TheOrgsWorkspaceNetworkIs(Guid org, bool on)
    {
        await using var session = F.Query();
        ClaimEqual("on", !(await session.LoadAsync<Organization>(org)).ShouldNotBeNull().WorkspaceNetworkOff, on);
    }

    /// <summary>The cut messages the act's tracked session handled (the handler cuts the org each names), as their org ids.</summary>
    private IEnumerable<string> CutsHandled() => LastAct.Session!.Executed.MessagesOf<WorkspaceNetworkTurnedOff>().Select(m => m.OrgId.ToString());

    [Then("exactly one cut was handled, for the org")]
    public void TheCutsHandledWereTheOrgsOnly() => ThenExactly("orgs whose cut was handled", CutsHandled(), _org.ToString());

    [Then("{cuts} cuts were handled for the org")]
    public void TheCutsHandledWere(int cuts) =>
        ThenExactly("orgs whose cut was handled", CutsHandled(), [.. Enumerable.Repeat(_org.ToString(), cuts)]);

    /// <summary>
    /// The org's audit rows, newest first, as "kind by the admin": exactly the kinds <paramref name="rows"/> names (<c>none</c> for no row),
    /// each stamped between the arrangement and now.
    /// </summary>
    [Then("the org's audit holds exactly {rows}, each naming the admin and the time of the change")]
    public async Task TheOrgsAuditHoldsExactly(string rows)
    {
        var audits = await AuditAsync();
        ThenExactly("audit rows", audits.Select(a => $"{a.Kind} by {(a.Actor == _admin ? "the admin" : a.Actor.ToString())}"),
            rows == "none" ? [] : [$"{rows} by the admin"]);
        var now = F.Clock.GetUtcNow();
        Claim(audits.All(a => a.At >= _before && a.At <= now), "each row is stamped between the arrangement and now");
    }

    private async Task<IReadOnlyList<OrgAudit>> AuditAsync()
    {
        await using var session = F.Query();
        return await session.Query<OrgAudit>().Where(a => a.OrgId == _org).OrderByDescending(a => a.At).ToListAsync();
    }

    [Then("no audit row was written")]
    public async Task NoAuditRowWasWritten() => ThenNone("audit rows", (await AuditAsync()).Select(a => a.Kind.ToString()));
}
