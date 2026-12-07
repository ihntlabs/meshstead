using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Connections;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class UserSecretsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task crud_secrets_token_and_login_preserve_password_and_isolate_people()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);

        // Save Token
        var tokenRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "token", description = "Paperless API", value = "tok-very-secret-123" })
                .ToUrl("/api/me/secrets/paperless_token");
            s.StatusCodeShouldBe(200);
        });
        var tokenJson = JsonDocument.Parse(await tokenRes.ReadAsTextAsync()).RootElement;
        tokenJson.GetProperty("name").GetString().ShouldBe("PAPERLESS_TOKEN");
        tokenJson.GetProperty("kind").GetString().ShouldBe("token");
        tokenJson.GetProperty("envVars").EnumerateArray().Select(x => x.GetString()).ShouldBe(["PAPERLESS_TOKEN"]);
        (await tokenRes.ReadAsTextAsync()).ShouldNotContain("tok-very-secret-123");

        // Save Login
        var loginRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "login", description = "NAS", username = "jeff-nas", value = "pw-initial-999" })
                .ToUrl("/api/me/secrets/nas_login");
            s.StatusCodeShouldBe(200);
        });
        var loginJson = JsonDocument.Parse(await loginRes.ReadAsTextAsync()).RootElement;
        loginJson.GetProperty("kind").GetString().ShouldBe("login");
        loginJson.GetProperty("username").GetString().ShouldBe("jeff-nas");
        loginJson.GetProperty("envVars").EnumerateArray().Select(x => x.GetString()).ShouldBe(["NAS_LOGIN_USERNAME", "NAS_LOGIN_PASSWORD"]);
        (await loginRes.ReadAsTextAsync()).ShouldNotContain("pw-initial-999");

        // Edit Login description without re-entering value -> existing password stays intact
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "login", description = "Local Synology NAS", username = "jeff-nas" })
                .ToUrl("/api/me/secrets/NAS_LOGIN");
            s.StatusCodeShouldBe(200);
        });

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<UserSecretStore>();
            var (env, raw, missing) = await store.ResolveEnvironmentAsync(
                new OrgId(orgId), new PersonId(fam.Jeff), ["PAPERLESS_TOKEN", "NAS_LOGIN"], CancellationToken.None);
            missing.ShouldBeNull();
            env["PAPERLESS_TOKEN"].ShouldBe("tok-very-secret-123");
            env["NAS_LOGIN_USERNAME"].ShouldBe("jeff-nas");
            env["NAS_LOGIN_PASSWORD"].ShouldBe("pw-initial-999");
            raw.ShouldBe(["tok-very-secret-123", "pw-initial-999"]);
        }

        // Another person (Amanda) sees none and cannot delete Jeff's secret
        var amandaList = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me/secrets");
            s.StatusCodeShouldBe(200);
        });
        JsonDocument.Parse(await amandaList.ReadAsTextAsync()).RootElement.GetProperty("secrets").GetArrayLength().ShouldBe(0);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Delete.Url("/api/me/secrets/PAPERLESS_TOKEN");
            s.StatusCodeShouldBe(404);
        });

        // Jeff deletes PAPERLESS_TOKEN
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url("/api/me/secrets/PAPERLESS_TOKEN");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
        {
            (await q.Query<UserSecret>().Where(s => s.OrgId == orgId && s.Owner == fam.Jeff && s.Name == "PAPERLESS_TOKEN").AnyAsync())
                .ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData("PATH", """{"kind":"token","value":"abc"}""")]
    [InlineData("MY_LOGIN", """{"kind":"login","username":"","value":"pw"}""")]
    [InlineData("BRAND_NEW", """{"kind":"token","description":"missing secret"}""")]
    public async Task invalid_secret_requests_return_400(string name, string body)
    {
        var setup = await f.SetupOrgAsync("Jeff");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(JsonDocument.Parse(body).RootElement).ToUrl($"/api/me/secrets/{name}");
            s.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task terminal_and_execute_code_gate_inject_and_scrub_secrets_including_unattended_jobs()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["terminal", "execute_code"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "login", description = "Backup NAS", username = "jeff", value = "nas-secret-token-777" })
                .ToUrl("/api/me/secrets/NAS_BACKUP");
            s.StatusCodeShouldBe(200);
        });

        // 1. Private chat request without approval -> asks approval naming secret
        var turn1 = Guid.NewGuid();
        var privateCmd = new ExecuteTool(
            fam.PJThread,
            turn1,
            1,
            new ToolCall("c1", "terminal", """{"command":"echo $NAS_BACKUP_PASSWORD","secrets":["NAS_BACKUP"]}"""),
            new TurnContextWire(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn1),
            DateTimeOffset.UtcNow.AddMinutes(1),
            BudgetSeconds: 225);

        var tracked1 = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(privateCmd);
        var need = tracked1.Sent.AllMessages().Concat(tracked1.NoRoutes.AllMessages())
            .OfType<ToolApprovalNeeded>()
            .ShouldHaveSingleItem();
        need.Reason.ShouldContain("Uses saved secret(s): NAS_BACKUP");
        need.StandingKey.ShouldBe("secret:NAS_BACKUP");

        // 2. Shared room request -> refused
        var turn2 = Guid.NewGuid();
        var sharedCmd = new ExecuteTool(
            fam.GThread,
            turn2,
            1,
            new ToolCall("c2", "execute_code", """{"language":"python","code":"print('hi')","secrets":["NAS_BACKUP"]}"""),
            new TurnContextWire(orgId, fam.G, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "jules", turn2),
            DateTimeOffset.UtcNow.AddMinutes(1),
            BudgetSeconds: 225);

        var tracked2 = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(sharedCmd);
        var sharedReply = tracked2.Sent.AllMessages().Concat(tracked2.NoRoutes.AllMessages())
            .OfType<ToolExecuted>()
            .ShouldHaveSingleItem();
        sharedReply.Outcome.ShouldBe(ToolOutcome.Failed);
        sharedReply.Content.ShouldContain(CommandRun.SharedRoomSecretsRefusal);

        // 3. Job with pre-granted secret runs unattended without approval, injects env, and scrubs raw secret from stdout
        var jobId = Guid.NewGuid();
        await using (var s = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            s.Insert(new Job
            {
                Id = jobId,
                OrgId = orgId,
                Owner = fam.Jeff,
                Agent = "jules",
                Name = "Nightly sweep",
                Schedule = new JobSchedule("0 3 * * *", null),
                TimeZone = "UTC",
                Instruction = "Run sweep",
                State = JobState.On,
            });
            await s.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { secrets = new[] { "nas_backup" } }).ToUrl($"/api/jobs/{jobId}/secrets");
            s.StatusCodeShouldBe(204);
        });

        var jobsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/jobs");
            s.StatusCodeShouldBe(200);
        });
        var firstJob = JsonDocument.Parse(await jobsRes.ReadAsTextAsync()).RootElement.GetProperty("jobs")[0];
        firstJob.GetProperty("secrets").EnumerateArray().Select(x => x.GetString()).ShouldBe(["NAS_BACKUP"]);

        RunRequest? captured = null;
        f.Sandbox.OnRun = (_, req) =>
        {
            captured = req;
            return new RunResult(0, "ok tok=nas-secret-token-777 done\n", "err=nas-secret-token-777", RunEnd.Exited, false);
        };

        var turn3 = Guid.NewGuid();
        var jobCmd = new ExecuteTool(
            fam.PJThread,
            turn3,
            1,
            new ToolCall("c3", "execute_code", """{"language":"python","code":"import os\nprint(os.environ['NAS_BACKUP_USERNAME'])","secrets":["NAS_BACKUP"]}"""),
            new TurnContextWire(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn3, [Initiators.Job(jobId)]),
            DateTimeOffset.UtcNow.AddMinutes(1),
            BudgetSeconds: 225);

        var tracked3 = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(jobCmd);
        var jobReply = tracked3.Sent.AllMessages().Concat(tracked3.NoRoutes.AllMessages())
            .OfType<ToolExecuted>()
            .ShouldHaveSingleItem();
        jobReply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        captured.ShouldNotBeNull();
        captured.SecretEnvironment.ShouldNotBeNull();
        captured.SecretEnvironment["NAS_BACKUP_USERNAME"].ShouldBe("jeff");
        captured.SecretEnvironment["NAS_BACKUP_PASSWORD"].ShouldBe("nas-secret-token-777");
        jobReply.Content.ShouldNotContain("nas-secret-token-777");
        jobReply.Content.ShouldContain("[redacted]");
    }

    [Fact]
    public async Task generate_and_paste_ssh_keys_materialize_ephemeral_file_and_never_return_private_key()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["terminal", "execute_code"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);

        // Generate an SSH keypair server-side.
        var genRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { description = "Daily patching", username = "patchbot" })
                .ToUrl("/api/me/secrets/homelab_ssh/generate-ssh-key");
            s.StatusCodeShouldBe(200);
        });
        var genBody = await genRes.ReadAsTextAsync();
        genBody.ShouldNotContain("PRIVATE KEY");
        var genJson = JsonDocument.Parse(genBody).RootElement;
        genJson.GetProperty("name").GetString().ShouldBe("HOMELAB_SSH");
        genJson.GetProperty("kind").GetString().ShouldBe("ssh_key");
        genJson.GetProperty("username").GetString().ShouldBe("patchbot");
        genJson.GetProperty("envVars").EnumerateArray().Select(x => x.GetString())
            .ShouldBe(["HOMELAB_SSH_FILE", "HOMELAB_SSH_USERNAME"]);
        var pubKey = genJson.GetProperty("publicKey").GetString();
        pubKey.ShouldNotBeNullOrWhiteSpace();
        pubKey.ShouldStartWith("ssh-ed25519 ");

        // Reject pasting a public key where a private key is required.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "ssh_key", description = "bad", value = pubKey })
                .ToUrl("/api/me/secrets/BAD_SSH");
            s.StatusCodeShouldBe(400);
        });

        // Update description/username on existing generated key without losing private key or publicKey.
        var editRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "ssh_key", description = "Updated patchbot", username = "root" })
                .ToUrl("/api/me/secrets/HOMELAB_SSH");
            s.StatusCodeShouldBe(200);
        });
        var editJson = JsonDocument.Parse(await editRes.ReadAsTextAsync()).RootElement;
        editJson.GetProperty("publicKey").GetString().ShouldBe(pubKey);
        editJson.GetProperty("username").GetString().ShouldBe("root");

        // Resolve and run in a job -> wraps command with mktemp ephemeral file and scrubs inner PEM lines from output.
        var jobId = Guid.NewGuid();
        await using (var s = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            s.Insert(new Job
            {
                Id = jobId,
                OrgId = orgId,
                Owner = fam.Jeff,
                Agent = "jules",
                Name = "Patch job",
                Schedule = new JobSchedule("0 3 * * *", null),
                TimeZone = "UTC",
                Instruction = "Patch hosts",
                State = JobState.On,
                Secrets = ["HOMELAB_SSH"],
            });
            await s.SaveChangesAsync();
        }

        string? innerLine = null;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<UserSecretStore>();
            using var resolved = await store.ResolveCommandSecretsAsync(
                new OrgId(orgId), new PersonId(fam.Jeff), ["HOMELAB_SSH"], default);
            resolved.MissingName.ShouldBeNull();
            resolved.BrokeredSshKeys.Count.ShouldBe(1);
            resolved.BrokeredSshKeys[0].Name.ShouldBe("HOMELAB_SSH");
            resolved.SshAgentLease.ShouldNotBeNull();
            resolved.Env["HOMELAB_SSH_USERNAME"].ShouldBe("root");
            resolved.Env.ContainsKey("HOMELAB_SSH").ShouldBeFalse();
            innerLine = resolved.RawSecrets
                .First(l => !l.StartsWith("-----", StringComparison.Ordinal) && l.Length >= 16 && !l.Contains('\n'));
        }

        RunRequest? captured = null;
        f.Sandbox.OnRun = (_, req) =>
        {
            captured = req;
            return new RunResult(0, $"leaked={innerLine}\n", "", RunEnd.Exited, false);
        };

        var turnId = Guid.NewGuid();
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(
            new ExecuteTool(
                fam.PJThread, turnId, 1,
                new ToolCall("c_ssh", "terminal", """{"command":"ssh root@10.0.0.12 uname -a","secrets":["HOMELAB_SSH"]}"""),
                new TurnContextWire(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turnId, [Initiators.Job(jobId)]),
                DateTimeOffset.UtcNow.AddMinutes(1),
                BudgetSeconds: 225));

        var reply = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .OfType<ToolExecuted>().ShouldHaveSingleItem();
        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        captured.ShouldNotBeNull();
        captured.SecretEnvironment.ShouldNotBeNull();
        captured.SecretEnvironment.ContainsKey("HOMELAB_SSH").ShouldBeFalse();
        captured.SecretEnvironment["HOMELAB_SSH_USERNAME"].ShouldBe("root");
        captured.Command.ShouldContain("mktemp -d /tmp/meshstead-ssh.XXXXXX");
        captured.Command.ShouldContain("export HOMELAB_SSH_FILE=");
        captured.Command.ShouldContain("export SSH_AUTH_SOCK=");
        captured.Command.ShouldContain("ssh-agent-");
        captured.Command.ShouldContain(".meshstead.internal:22");
        captured.Command.ShouldContain("ssh root@10.0.0.12 uname -a");
        reply.Content.ShouldNotContain(innerLine!);
        reply.Content.ShouldContain("[redacted]");
    }

    [Fact]
    public async Task ssh_key_generate_tool_generates_key_requires_approval_and_refuses_overwrite_without_rotate()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);

        var tool = new SshKeyGenerateTool();
        var ctx = new TurnContext(
            new OrgId(orgId), new RoomId(fam.PJ), new ThreadId(fam.PJThread),
            new PersonId(fam.Jeff), new HashSet<PersonId> { new(fam.Jeff) }, new AgentId("jules"), null,
            [Initiators.Person(new PersonId(fam.Jeff))], new TurnId(Guid.NewGuid()));
        var call = new ToolCall("c_gen", SshKeyGenerateTool.Name, """{"name":"MINI_PC_SSH","username":"root","description":"Proxmox host"}""");

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var need = await tool.ApprovalNeededAsync(call, ctx, scope.ServiceProvider, default);
            need.ShouldNotBeNull();
            need.Failure.ShouldBeNull();
            need.Reason.ShouldContain("MINI_PC_SSH");

            var res = await tool.InvokeAsync(call, ctx, scope.ServiceProvider, default);
            res.Outcome.ShouldBe(ToolOutcome.Succeeded);
            res.Content.ShouldContain("ssh-ed25519 ");
            res.Content.ShouldContain("authorized_keys");
            res.Content.ShouldNotContain("PRIVATE KEY");

            // Refuses overwrite without rotate: true
            var dupNeed = await tool.ApprovalNeededAsync(call, ctx, scope.ServiceProvider, default);
            dupNeed.ShouldNotBeNull();
            dupNeed.Failure.ShouldNotBeNull();
            dupNeed.Failure.ShouldContain("already exists");

            // Shared room is refused
            var sharedCtx = ctx with { Audience = new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) } };
            var sharedNeed = await tool.ApprovalNeededAsync(call, sharedCtx, scope.ServiceProvider, default);
            sharedNeed.ShouldNotBeNull();
            sharedNeed.Failure.ShouldBe(CommandRun.SharedRoomSecretsRefusal);
        }
    }
}
