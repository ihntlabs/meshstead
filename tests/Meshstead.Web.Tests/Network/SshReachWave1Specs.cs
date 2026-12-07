using System.Text.Json;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Network;

[Collection("meshstead")]
public class SshReachWave1Specs(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task process_tool_keeps_egress_window_open_until_killed_and_scrubs_secrets_from_logs()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["terminal", "process"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var secretVal = "super-secret-homelab-token-999";

        await using var scope = f.Host.Services.CreateAsyncScope();
        var secretStore = scope.ServiceProvider.GetRequiredService<UserSecretStore>();
        await secretStore.SaveAsync(new OrgId(orgId), new PersonId(fam.Jeff), "HOMELAB_TOKEN", UserSecretKind.Token,
            "Homelab API token", null, secretVal, DateTimeOffset.UtcNow, default);

        var windows = scope.ServiceProvider.GetRequiredService<EgressWindows>();
        var tracker = scope.ServiceProvider.GetRequiredService<BackgroundProcessEgressTracker>();
        var registry = scope.ServiceProvider.GetRequiredService<ToolRegistry>();
        registry.TryGet(ProcessTool.Name, out var tool).ShouldBeTrue();

        var workspaceKey = WorkspaceKey.ForPerson(fam.Jeff, "jules");
        var ctx = new TurnContext(
            new OrgId(orgId),
            new RoomId(fam.PJ),
            new ThreadId(fam.PJThread),
            new PersonId(fam.Jeff),
            new HashSet<PersonId> { new PersonId(fam.Jeff) },
            new AgentId("jules"),
            null,
            [Initiators.Person(new PersonId(fam.Jeff))],
            new TurnId(Guid.NewGuid()));

        var startRes = await tool!.InvokeAsync(
            new ToolCall("p1", ProcessTool.Name, """{"action":"start","command":"echo $HOMELAB_TOKEN","secrets":["HOMELAB_TOKEN"]}"""),
            ctx, scope.ServiceProvider, default);
        startRes.Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Extract process id ("Started background process p-...")
        var procId = startRes.Content.Split(' ')[3].TrimEnd('.', ',');
        tracker.IsTracked(workspaceKey, procId).ShouldBeTrue();

        // While running, a connection on the workspace key sees an open window (not NoCommand).
        using (var conn = windows.Register(workspaceKey))
        {
            var verdict = conn.Admit(EgressKind.Connect, "example.com", 443, overRate: false, maxOpen: 64);
            verdict.ShouldBeNull();
        }

        // Inject secret into FakeSandbox log output and verify ProcessTool status/logs scrubs it.
        f.Sandbox.SetProcessOutput(procId, stdout: $"token={secretVal}\n");
        var logsRes = await tool.InvokeAsync(
            new ToolCall("p2", ProcessTool.Name, JsonSerializer.Serialize(new { action = "logs", id = procId })),
            ctx, scope.ServiceProvider, default);
        logsRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        logsRes.Content.ShouldNotContain(secretVal);

        // Killing the process releases the tracked egress window.
        var killRes = await tool.InvokeAsync(
            new ToolCall("p3", ProcessTool.Name, JsonSerializer.Serialize(new { action = "kill", id = procId })),
            ctx, scope.ServiceProvider, default);
        killRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        tracker.IsTracked(workspaceKey, procId).ShouldBeFalse();

        using (var afterKill = windows.Register(workspaceKey))
        {
            var verdict = afterKill.Admit(EgressKind.Connect, "example.com", 443, overRate: false, maxOpen: 64);
            verdict?.Refused.ShouldBe(EgressRefusal.NoCommand);
        }
    }

    [Fact]
    public async Task job_manage_supports_secrets_with_approval_card_and_hints_regrant_on_instruction_change()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["terminal", JobTools.Manage, JobTools.List]);
        var orgId = await f.OrgOfAsync(fam.Jeff);

        await using var scope = f.Host.Services.CreateAsyncScope();
        var secretStore = scope.ServiceProvider.GetRequiredService<UserSecretStore>();
        var (_, pub) = SshKeyGen.GenerateEd25519("job-test");
        await secretStore.GenerateSshKeyAsync(new OrgId(orgId), new PersonId(fam.Jeff), "HOMELAB_SSH",
            "Homelab SSH key", "root", DateTimeOffset.UtcNow, default);

        var registry = scope.ServiceProvider.GetRequiredService<ToolRegistry>();
        registry.TryGet(JobTools.Manage, out var manageTool).ShouldBeTrue();
        var turn = Guid.NewGuid();
        var ctx = new TurnContext(
            new OrgId(orgId),
            new RoomId(fam.PJ),
            new ThreadId(fam.PJThread),
            new PersonId(fam.Jeff),
            new HashSet<PersonId> { new PersonId(fam.Jeff) },
            new AgentId("jules"),
            null,
            [Initiators.Person(new PersonId(fam.Jeff))],
            new TurnId(turn));

        var createCall = new ToolCall("j1", JobTools.Manage,
            """{"action":"create","name":"Nightly Patch","cron":"0 3 * * *","instruction":"Patch homelab hosts via SSH.","secrets":["HOMELAB_SSH"]}""");

        // Creating a job with secrets must show an approval card naming the secret.
        var need = await manageTool!.ApprovalNeededAsync(createCall, ctx, scope.ServiceProvider, default);
        need.ShouldNotBeNull();
        need.Reason.ShouldContain("HOMELAB_SSH");

        var createRes = await manageTool.InvokeAsync(createCall, ctx, scope.ServiceProvider, default);
        createRes.Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Load job from Marten and verify Secrets persisted.
        await using var q = f.Query();
        var jobs = await JobStore.MineAsync(q, fam.Jeff, orgId, default);
        var created = jobs.ShouldHaveSingleItem();
        created.Secrets.ShouldBe(["HOMELAB_SSH"]);

        // Updating instruction without passing secrets clears them and returns the re-grant hint.
        var updateWithoutSecrets = new ToolCall("j2", JobTools.Manage,
            JsonSerializer.Serialize(new
            {
                action = "update",
                id = created.Id.ToString(),
                version = created.Version.ToString(),
                name = created.Name,
                cron = created.Schedule.Cron,
                instruction = "Patch homelab hosts and reboot if needed.",
            }));
        var updateRes = await manageTool.InvokeAsync(updateWithoutSecrets, ctx, scope.ServiceProvider, default);
        updateRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        updateRes.Content.ShouldContain("Pass \"secrets\" in job_manage to re-authorize them");

        var afterClear = (await JobStore.MineAsync(q, fam.Jeff, orgId, default)).ShouldHaveSingleItem();
        afterClear.Secrets.ShouldBeEmpty();

        // Updating with secrets re-authorizes them via an approval card.
        var updateWithSecrets = new ToolCall("j3", JobTools.Manage,
            JsonSerializer.Serialize(new
            {
                action = "update",
                id = afterClear.Id.ToString(),
                version = afterClear.Version.ToString(),
                name = afterClear.Name,
                cron = afterClear.Schedule.Cron,
                instruction = afterClear.Instruction,
                secrets = new[] { "HOMELAB_SSH" },
            }));
        var reNeed = await manageTool.ApprovalNeededAsync(updateWithSecrets, ctx, scope.ServiceProvider, default);
        reNeed.ShouldNotBeNull();
        reNeed.Reason.ShouldContain("HOMELAB_SSH");

        var reRes = await manageTool.InvokeAsync(updateWithSecrets, ctx, scope.ServiceProvider, default);
        reRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var restored = (await JobStore.MineAsync(q, fam.Jeff, orgId, default)).ShouldHaveSingleItem();
        restored.Secrets.ShouldBe(["HOMELAB_SSH"]);
    }
}
