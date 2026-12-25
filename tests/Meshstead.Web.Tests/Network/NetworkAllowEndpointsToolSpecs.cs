using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Network;

[Collection("meshstead")]
public class NetworkAllowEndpointsToolSpecs(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task admin_chat_proposal_prompts_org_approval_and_saves_lan_and_public_endpoints()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["terminal", NetworkAllowEndpointsTool.Name]);
        var orgId = await f.OrgOfAsync(fam.Jeff);

        // Non-admin (Amanda) is refused immediately without an approval card.
        var nonAdminTurn = Guid.NewGuid();
        var nonAdminTracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(
            new ExecuteTool(
                fam.PJThread, nonAdminTurn, 1,
                new ToolCall("c_nonadmin", NetworkAllowEndpointsTool.Name, """{"endpoints":["10.0.0.12:22"]}"""),
                new TurnContextWire(orgId, fam.PJ, fam.PJThread, fam.Amanda, [fam.Amanda], "jules", nonAdminTurn, [Initiators.Person(new PersonId(fam.Amanda))]),
                DateTimeOffset.UtcNow.AddMinutes(1)));
        var nonAdminReply = nonAdminTracked.Sent.AllMessages().Concat(nonAdminTracked.NoRoutes.AllMessages())
            .OfType<ToolExecuted>().ShouldHaveSingleItem();
        nonAdminReply.Outcome.ShouldBe(ToolOutcome.Failed);
        nonAdminReply.Content.ShouldContain("Only an org admin");

        // Scheduled job cannot propose network changes even for an admin owner.
        var jobTurn = Guid.NewGuid();
        var jobTracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(
            new ExecuteTool(
                fam.PJThread, jobTurn, 1,
                new ToolCall("c_job", NetworkAllowEndpointsTool.Name, """{"endpoints":["10.0.0.12:22"]}"""),
                new TurnContextWire(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", jobTurn, [Initiators.Job(Guid.NewGuid())]),
                DateTimeOffset.UtcNow.AddMinutes(1)));
        var jobReply = jobTracked.Sent.AllMessages().Concat(jobTracked.NoRoutes.AllMessages())
            .OfType<ToolExecuted>().ShouldHaveSingleItem();
        jobReply.Outcome.ShouldBe(ToolOutcome.Failed);
        jobReply.Content.ShouldContain("Scheduled jobs");

        // Admin proposes mixed LAN SSH + external public Postgres endpoints -> org-scoped approval card.
        var turn1 = Guid.NewGuid();
        var cmd = new ExecuteTool(
            fam.PJThread, turn1, 1,
            new ToolCall("c1", NetworkAllowEndpointsTool.Name,
                """{"endpoints":["10.0.0.12","10.0.0.15:2222","93.184.216.34:5432"],"default_port":22,"note":"Daily patch hosts + reporting DB"}"""),
            new TurnContextWire(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn1, [Initiators.Person(new PersonId(fam.Jeff))]),
            DateTimeOffset.UtcNow.AddMinutes(1));

        var tracked1 = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        var need = tracked1.Sent.AllMessages().Concat(tracked1.NoRoutes.AllMessages())
            .OfType<ToolApprovalNeeded>().ShouldHaveSingleItem();
        need.Target.ShouldBe(Scope.Org(new OrgId(orgId)).ToString());
        need.Reason.ShouldContain("10.0.0.12:22 (LAN, pinned to 10.0.0.12)");
        need.Reason.ShouldContain("10.0.0.15:2222 (LAN, pinned to 10.0.0.15)");
        need.Reason.ShouldContain("93.184.216.34:5432 (External public host)");
        need.Reason.ShouldContain("Note: Daily patch hosts + reporting DB");

        // Direct InvokeAsync (simulating post-approval run) persists destinations and audits cleanly.
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var registry = scope.ServiceProvider.GetRequiredService<ToolRegistry>();
            registry.TryGet(NetworkAllowEndpointsTool.Name, out var tool).ShouldBeTrue();
            var ctx = new TurnContext(
                new OrgId(orgId),
                new RoomId(fam.PJ),
                new ThreadId(fam.PJThread),
                new PersonId(fam.Jeff),
                new HashSet<PersonId> { new PersonId(fam.Jeff) },
                new AgentId("jules"),
                null,
                [Initiators.Person(new PersonId(fam.Jeff))],
                new TurnId(turn1));
            var result = await tool!.InvokeAsync(cmd.Call, ctx, scope.ServiceProvider, default);
            result.Outcome.ShouldBe(ToolOutcome.Succeeded);
            var json = JsonDocument.Parse(result.Content).RootElement;
            json.GetProperty("added").GetArrayLength().ShouldBe(3);

            var listed = await scope.ServiceProvider.GetRequiredService<InternalDestinations>().ListAsync(new OrgId(orgId), default);
            listed.Select(d => $"{d.Host}:{d.Port}").ShouldBe(["10.0.0.12:22", "10.0.0.15:2222", "93.184.216.34:5432"]);
            listed[0].Addresses.ShouldBe(["10.0.0.12"]);
            listed[0].FromThread.ShouldBe(fam.PJThread);
            listed[2].Addresses.ShouldBeEmpty();

            // Calling again with already-allowed endpoints requires no approval card.
            var reNeed = await tool.ApprovalNeededAsync(cmd.Call, ctx, scope.ServiceProvider, default);
            reNeed.ShouldBeNull();
        }
    }

    [Fact]
    public async Task admin_chat_proposal_supports_structured_hosts_and_self_host_opt_in()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["terminal"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var turn = Guid.NewGuid();
        var cmd = new ExecuteTool(
            fam.PJThread, turn, 1,
            new ToolCall("c_self", NetworkAllowEndpointsTool.Name,
                """{"hosts":[{"endpoint":"192.168.1.20:22","alias":"build-box","ssh_user":"root","notes":"Host server"}],"allow_self_host":true}"""),
            new TurnContextWire(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
            DateTimeOffset.UtcNow.AddMinutes(1));

        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        var need = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .OfType<ToolApprovalNeeded>().ShouldHaveSingleItem();
        need.Reason.ShouldContain("THIS MESHSTEAD SERVER");
        need.Reason.ShouldContain("alias: build-box");
        need.Reason.ShouldContain("user: root");
    }
}
