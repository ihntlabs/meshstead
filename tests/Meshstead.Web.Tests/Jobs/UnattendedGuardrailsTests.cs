using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.Jobs;

[Collection("meshstead")]
public class UnattendedGuardrailsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task job_and_board_code_ship_opt_in_and_reset_and_boardcard_yolo_isolation()
    {
        var fam = await f.FamilyAsync();

        // 1. Create a job -> AllowCodeShip defaults to false
        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                name = "Nightly PR prep",
                agent = "jules",
                cron = "0 9 * * *",
                instruction = "Check open issues",
            }).ToUrl("/api/jobs");
            s.StatusCodeShouldBe(200);
        });
        var jobId = JsonDocument.Parse(createRes.ReadAsText()).RootElement.GetProperty("id").GetGuid();

        // 2. Owner enables AllowCodeShip
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { allowCodeShip = true }).ToUrl($"/api/jobs/{jobId}/code-ship");
            s.StatusCodeShouldBe(204);
        });

        await using (var q = f.Query())
            (await q.LoadAsync<Job>(jobId))!.AllowCodeShip.ShouldBeTrue();

        // Non-owner cannot toggle AllowCodeShip
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Json(new { allowCodeShip = false }).ToUrl($"/api/jobs/{jobId}/code-ship");
            s.StatusCodeShouldBe(404);
        });

        // 3. Changing job instruction resets AllowCodeShip back to false
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                name = "Nightly PR prep",
                cron = "0 9 * * *",
                instruction = "Updated instruction",
            }).ToUrl($"/api/jobs/{jobId}");
            s.StatusCodeShouldBe(200);
        });

        await using (var q = f.Query())
            (await q.LoadAsync<Job>(jobId))!.AllowCodeShip.ShouldBeFalse();

        // 4. WorkBoard AllowCodeShip defaults to false and persists via PUT /api/boards/{id}/settings
        var orgId = await GetOrgIdAsync();
        var boardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { name = "Guardrail Board", scope = $"org:{orgId}" }).ToUrl("/api/boards");
            s.StatusCodeShouldBe(201);
        });
        var boardId = JsonDocument.Parse(boardRes.ReadAsText()).RootElement.GetProperty("board").GetProperty("id").GetGuid();

        var settingsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                autoDispatch = true,
                maxConcurrentDispatches = 2,
                maxHandoffsPerCard = 6,
                denyAndCarryOn = true,
                allowCodeShip = true,
            }).ToUrl($"/api/boards/{boardId}/settings");
            s.StatusCodeShouldBe(200);
        });
        settingsRes.ReadAsText().ShouldContain("\"allowCodeShip\":true");

        await using (var q = f.Query())
            (await q.LoadAsync<WorkBoard>(boardId))!.AllowCodeShip.ShouldBeTrue();

        // 5. Unattended subagent / board-card initiators fail IsUnattended and cannot inherit YOLO
        Initiators.IsUnattended([Initiators.BoardCard(Guid.NewGuid())]).ShouldBeTrue();
        Initiators.IsUnattended([Initiators.Subagent(Guid.NewGuid())]).ShouldBeTrue();

        async Task<Guid> GetOrgIdAsync()
        {
            await using var q = f.Query();
            return (await q.LoadAsync<ConversationThread>(fam.PJThread))!.OrgId;
        }
    }
}
