using System.Text.Json;
using Marten;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.Mcp;

[Collection("meshstead")]
public class McpElicitationTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task elicitation_endpoints_enforce_authority_validation_conflict_and_stop_cancellation()
    {
        var fam = await f.FamilyAsync();
        Guid orgId;
        await using (var q = f.Query())
            orgId = (await q.LoadAsync<ConversationThread>(fam.GThread))!.OrgId;

        var coordinator = f.Host.Services.GetRequiredService<IMcpElicitationCoordinator>();
        var schema = new McpElicitationSchema(
            [new McpElicitationField("env", "string", "Environment", null, true, null, null, null, ["staging", "prod"], null, null, null, null)],
            ["env"]);

        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Slug = "deploy_mcp",
            Name = "Deploy MCP",
            Transport = McpTransportKind.Http,
            Url = "https://mcp.example.com/mcp",
            Trust = McpTrustLevel.Trusted,
        };
        var spec = new McpToolSpec("deploy", "mcp_deploy_mcp_deploy", "Deploy", "{}", ToolEffect.Write, true, false);
        var turnId = Guid.NewGuid();
        var ctx = new TurnContext(
            new OrgId(orgId),
            new RoomId(fam.G),
            new ThreadId(fam.GThread),
            new PersonId(fam.Jeff),
            new HashSet<PersonId> { new PersonId(fam.Jeff), new PersonId(fam.Amanda) },
            new AgentId("jules"),
            null,
            [Initiators.Person(new PersonId(fam.Jeff))],
            new TurnId(turnId));
        var scope = new ToolCallScope { TurnId = turnId, CallId = "call-el-1", Budget = TimeSpan.FromSeconds(60) };

        var pendingTask = coordinator.RequestAsync(server, spec, ctx, scope, "Select target environment", schema, CancellationToken.None);

        // Poll briefly until coordinator registers the pending entry
        Guid elicitationId = Guid.Empty;
        for (var i = 0; i < 40; i++)
        {
            var list = coordinator.ListForThread(fam.GThread);
            if (list.Count > 0)
            {
                elicitationId = list[0].Id;
                break;
            }
            await Task.Delay(25);
        }
        elicitationId.ShouldNotBe(Guid.Empty);

        // 1. GET lists the pending elicitation for room members with correct per-viewer authority
        var listJeff = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/mcp-elicitations");
            s.StatusCodeShouldBe(200);
        });
        listJeff.ReadAsText().ShouldContain("\"canAccept\":true");
        listJeff.ReadAsText().ShouldContain("\"serverName\":\"Deploy MCP\"");

        var listAmanda = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/mcp-elicitations");
            s.StatusCodeShouldBe(200);
        });
        listAmanda.ReadAsText().ShouldContain("\"canAccept\":false");

        // Non-member (Gus) gets 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Json(new { action = "decline" })
                .ToUrl($"/api/mcp-elicitations/{elicitationId}/respond");
            s.StatusCodeShouldBe(404);
        });

        // 2. Non-target (Amanda) cannot accept -> 403
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { action = "accept", content = new { env = "prod" } })
                .ToUrl($"/api/mcp-elicitations/{elicitationId}/respond");
            s.StatusCodeShouldBe(403);
        });

        // 3. Invalid content (enum mismatch) -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { action = "accept", content = new { env = "invalid" } })
                .ToUrl($"/api/mcp-elicitations/{elicitationId}/respond");
            s.StatusCodeShouldBe(400);
        });

        // 4. Target (Jeff) accepts with valid content -> 200 and unblocks waiting tool call
        var okRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { action = "accept", content = new { env = "prod" } })
                .ToUrl($"/api/mcp-elicitations/{elicitationId}/respond");
            s.StatusCodeShouldBe(200);
        });
        okRes.ReadAsText().ShouldContain("\"status\":\"accepted\"");
        okRes.ReadAsText().ShouldNotContain("\"content\""); // Never echoes submitted answer content in response view

        var resolution = await pendingTask;
        resolution.Action.ShouldBe(McpElicitationAction.Accept);
        resolution.Content!["env"].GetString().ShouldBe("prod");

        // 5. Second respond returns 409 Conflict
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { action = "decline" })
                .ToUrl($"/api/mcp-elicitations/{elicitationId}/respond");
            s.StatusCodeShouldBe(409);
        });

        // 6. StopTurn cancels an active elicitation on that turn
        var turn2Id = Guid.NewGuid();
        var ctx2 = ctx with { Turn = new TurnId(turn2Id) };
        var scope2 = new ToolCallScope { TurnId = turn2Id, CallId = "call-el-2", Budget = TimeSpan.FromSeconds(60) };
        var pending2 = coordinator.RequestAsync(server, spec, ctx2, scope2, "Confirm?", schema, CancellationToken.None);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/turns/{turn2Id}/stop");
            s.StatusCodeShouldBe(204);
        });

        var res2 = await pending2;
        res2.Action.ShouldBe(McpElicitationAction.Cancel);
    }
}
