using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Npgsql;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// The org's switch for workspace network, through the real endpoints and the real store: on until an admin turns it off (an org stored
/// before the switch existed included), turned off or on by an admin only, one audit row for a change and none for no change, and a turn-off
/// that cuts the org's open connections through the real windows (<see cref="EgressWindows"/>, the host's own) and refuses the next one. The
/// other rules of the switch are in <see cref="Api.WorkspaceNetworkTests"/> and <see cref="Api.AdminSandboxTests"/>.
/// </summary>
[BobcatFeature("The org's workspace network")]
public class WorkspaceNetworkSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private Guid _admin;
    private Guid _org;
    private Guid _member;
    private Guid _otherOrg;
    private Guid _otherAdmin;
    private DateTimeOffset _before;
    private readonly List<IDisposable> _open = [];
    private EgressWindow? _running;
    private EgressConnection? _tunnel, _dialling, _theirTunnel;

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
    /// Floor: turning workspace network off stores it and sends one cut for the admin's org, in the commit that stores it, and the cut
    /// handler cuts that org's connections through the host's real windows: a tunnel open in the admin's private chat (one that a command
    /// which has since ended counted too, and which the command still running counts), and one still dialling. The next connection of the
    /// command still running is refused as off. Another org with its own admin keeps its network, its tunnel and its next connection. The
    /// cuts are claimed from the act's own handled messages, so a cut made by the endpoint itself before the commit, with no message, is not
    /// one.
    /// </summary>
    [BobcatSpec]
    public async Task turning_workspace_network_off_cuts_the_orgs_connections_and_refuses_the_next_and_leaves_another_org_alone()
    {
        try
        {
            // Given an org whose workspace network is on
            await AnOrgWithAnAdmin();
            // And a command running in the admin's private chat, with a tunnel open that a command which has since ended counted too
            await ACommandInTheAdminsPrivateChatHasATunnelOpen();
            // And a connection of that workspace still dialling
            AConnectionOfTheAdminsWorkspaceIsDialling();
            // And another org, with an admin of its own, whose workspace network is on
            await AnotherOrgWithWorkspaceNetworkOn();
            // And a command of the other admin's workspace has a tunnel open
            await TheOtherAdminsCommandHasATunnelOpen();

            // When the admin turns workspace network off
            await TheAdminTurnsWorkspaceNetworkTo(on: false, answers: 204);

            // Then the org's workspace network is off
            await TheOrgsWorkspaceNetworkIs(_org, on: false);
            // And one cut was handled for the org, and none for another org
            TheCutsHandledWereTheOrgsOnly();
            // And the org's tunnel and its dialling connection were cut as turned off
            TheOrgsConnectionsWereCut();
            // And the next connection of the command still running is refused: workspace network is off
            TheNextConnectionOfTheRunningCommandIsRefusedAsOff();
            // And the other org still has workspace network, its tunnel and its next connection
            await TheOrgsWorkspaceNetworkIs(_otherOrg, on: true);
            TheOtherOrgsTunnelIsOpenAndItsNextConnectionIsLetThrough();
        }
        finally
        {
            foreach (var open in _open) open.Dispose();
        }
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
        _otherAdmin = Guid.NewGuid();
        session.Insert(new Person { Id = _otherAdmin, OrgId = _otherOrg, DisplayName = "Other admin", Role = OrgRole.Admin, HasLogin = true });
        await session.SaveChangesAsync();
    }

    [Given("a command running in the admin's private chat, with a tunnel open that a command which has since ended counted too")]
    public async Task ACommandInTheAdminsPrivateChatHasATunnelOpen()
    {
        var key = WorkspaceKey.ForPerson(_admin, "helper");
        var room = await PrivateChatAsync(_org, _admin);
        var ended = Keep(await Windows.OpenAsync(key, new OrgId(_org), room, default));
        _running = Keep(await Windows.OpenAsync(key, new OrgId(_org), room, default));
        _tunnel = OpenedIn(key);
        ended.Dispose();
        Claim(!_tunnel.Cut.IsCancellationRequested, "the tunnel is still open while the second command runs");
    }

    [Given("a connection of the admin's workspace still dialling")]
    public void AConnectionOfTheAdminsWorkspaceIsDialling()
    {
        _dialling = Keep(Windows.Register(WorkspaceKey.ForPerson(_admin, "helper")));
        Claim(_dialling.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64) is null, "the connection was let through to its dial");
    }

    [Given("a command of the other admin's workspace has a tunnel open")]
    public async Task TheOtherAdminsCommandHasATunnelOpen()
    {
        var key = WorkspaceKey.ForPerson(_otherAdmin, "helper");
        Keep(await Windows.OpenAsync(key, new OrgId(_otherOrg), await PrivateChatAsync(_otherOrg, _otherAdmin), default));
        _theirTunnel = OpenedIn(key);
    }

    [Then("the org's tunnel and its dialling connection were cut as turned off")]
    public void TheOrgsConnectionsWereCut()
    {
        Claim(_tunnel!.Cut.IsCancellationRequested, "the tunnel was cut");
        ClaimEqual("the tunnel's end", _tunnel.End, EgressEnd.SwitchedOff);
        Claim(_dialling!.Cut.IsCancellationRequested, "the dialling connection was cut");
        ClaimEqual("the dialling connection's answer after its dial", Says(_dialling.Open()), "NO Off");
    }

    [Then("the next connection of the command still running is refused: workspace network is off")]
    public void TheNextConnectionOfTheRunningCommandIsRefusedAsOff()
    {
        Claim(_running!.Policy == EgressPolicy.Off, "the running command's window is off");
        using var next = Windows.Register(WorkspaceKey.ForPerson(_admin, "helper"));
        ClaimEqual("the next connection's answer", Says(next.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64)), "NO Off");
    }

    [Then("the other org's tunnel is open and its next connection is let through")]
    public void TheOtherOrgsTunnelIsOpenAndItsNextConnectionIsLetThrough()
    {
        Claim(!_theirTunnel!.Cut.IsCancellationRequested, "the other org's tunnel is open");
        using var next = Windows.Register(WorkspaceKey.ForPerson(_otherAdmin, "helper"));
        ClaimEqual("the other org's next connection", Says(next.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64)), "let through");
    }

    private EgressWindows Windows => F.Host.Services.GetRequiredService<EgressWindows>();

    private T Keep<T>(T open) where T : IDisposable
    {
        _open.Add(open);
        return open;
    }

    /// <summary>A connection of <paramref name="key"/> let through, dialled and opened, as the gate's listener does.</summary>
    private EgressConnection OpenedIn(string key)
    {
        var c = Keep(Windows.Register(key));
        Claim(c.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64) is null && c.Open().Refused is null, "the tunnel was opened");
        return c;
    }

    private static string Says(EgressAnswer? answer) => answer is null ? "let through" : System.Text.Encoding.ASCII.GetString(EgressWire.FormatAnswer(answer)).TrimEnd('\n');

    /// <summary>A private chat of <paramref name="person"/> in <paramref name="org"/>, stored as the policy source reads it.</summary>
    private async Task<RoomId> PrivateChatAsync(Guid org, Guid person)
    {
        var room = new Room { Id = Guid.NewGuid(), OrgId = org, Kind = RoomKind.Private, Name = "Private chat", People = [person] };
        await using var session = F.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(room);
        await session.SaveChangesAsync();
        return new RoomId(room.Id);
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
