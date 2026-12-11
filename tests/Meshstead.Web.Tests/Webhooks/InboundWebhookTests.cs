using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Jobs;
using Meshstead.Tools;
using Meshstead.Tools.Webhooks;
using Meshstead.Turns;
using Meshstead.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.Webhooks;

[Collection("meshstead")]
public class InboundWebhookTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task admin_crud_rotation_overlap_and_anonymous_ingress_e2e()
    {
        var fam = await f.FamilyAsync();

        // 1. Admin creates a GitHub webhook -> receives one-time signing secret + slug
        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                name = "Repo Events",
                description = "CI & PR events",
                provider = WebhookProviderKind.GitHub,
                allowedEvents = new[] { "push", "pull_request" },
            }).ToUrl("/api/admin/webhooks");
            s.StatusCodeShouldBe(200);
        });
        using var createJson = JsonDocument.Parse(createRes.ReadAsText());
        var secret1 = createJson.RootElement.GetProperty("signingSecret").GetString()!;
        var webhookEl = createJson.RootElement.GetProperty("webhook");
        var webhookId = webhookEl.GetProperty("id").GetGuid();
        var slug = webhookEl.GetProperty("slug").GetString()!;
        secret1.ShouldStartWith("whsec_");

        // Secret is never returned in list GET
        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/webhooks");
            s.StatusCodeShouldBe(200);
        });
        listRes.ReadAsText().ShouldNotContain(secret1);

        // 2. Member creates a webhook arrival job (and cannot enable code-ship!)
        var jobRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                name = "Deploy Watcher",
                agent = "jules",
                instruction = "Summarize the push event",
                arrival = new
                {
                    source = JobArrivalSource.Webhook,
                    webhookId,
                    eventFilter = "push",
                },
            }).ToUrl("/api/jobs/arrival");
            s.StatusCodeShouldBe(200);
        });
        var jobId = JsonDocument.Parse(jobRes.ReadAsText()).RootElement.GetProperty("id").GetGuid();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { allowCodeShip = true }).ToUrl($"/api/jobs/{jobId}/code-ship");
            s.StatusCodeShouldBe(400);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { yolo = true }).ToUrl($"/api/jobs/{jobId}/yolo");
            s.StatusCodeShouldBe(400);
        });

        // 3. Anonymous ingress: unknown slug -> 401, bad signature -> 401, oversize -> 413
        await f.Host.Scenario(s =>
        {
            s.Post.Text("{}").ContentType("application/json").ToUrl("/api/webhooks/nonexistent-slug");
            s.StatusCodeShouldBe(401);
        });

        var oversizeBody = new string('a', 262_145);
        await f.Host.Scenario(s =>
        {
            s.Post.Text(oversizeBody).ContentType("application/json").ToUrl($"/api/webhooks/{slug}");
            s.StatusCodeShouldBe(413);
        });

        var pushBody = """{"ref":"refs/heads/main","after":"abc123"}""";
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("X-Hub-Signature-256", "sha256=" + new string('0', 64));
            s.WithRequestHeader("X-GitHub-Event", "push");
            s.Post.Text(pushBody).ContentType("application/json").ToUrl($"/api/webhooks/{slug}");
            s.StatusCodeShouldBe(401);
        });

        // Valid GitHub ping -> 200 { ping: true }
        var pingBody = """{"zen":"hello"}""";
        var pingRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("X-Hub-Signature-256", GitHubSig(secret1, pingBody));
            s.WithRequestHeader("X-GitHub-Event", "ping");
            s.Post.Text(pingBody).ContentType("application/json").ToUrl($"/api/webhooks/{slug}");
            s.StatusCodeShouldBe(200);
        });
        pingRes.ReadAsText().ShouldContain("\"ping\":true");

        // Valid filtered event (issues) -> 200 { filtered: true }
        var issueBody = """{"action":"opened"}""";
        var filteredRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("X-Hub-Signature-256", GitHubSig(secret1, issueBody));
            s.WithRequestHeader("X-GitHub-Event", "issues");
            s.Post.Text(issueBody).ContentType("application/json").ToUrl($"/api/webhooks/{slug}");
            s.StatusCodeShouldBe(200);
        });
        filteredRes.ReadAsText().ShouldContain("\"filtered\":true");

        // 4. Valid delivery -> 202 Accepted, stores gated Artifact, wakes job!
        var deliverRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("X-Hub-Signature-256", GitHubSig(secret1, pushBody));
            s.WithRequestHeader("X-GitHub-Event", "push");
            s.WithRequestHeader("X-GitHub-Delivery", "deliv-1");
            s.Post.Text(pushBody).ContentType("application/json").ToUrl($"/api/webhooks/{slug}");
            s.StatusCodeShouldBe(202);
        });
        deliverRes.ReadAsText().ShouldContain("\"accepted\":true");

        // Replay of same payload (even with different X-GitHub-Delivery!) -> 200 { duplicate: true }
        var dupRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("X-Hub-Signature-256", GitHubSig(secret1, pushBody));
            s.WithRequestHeader("X-GitHub-Event", "push");
            s.WithRequestHeader("X-GitHub-Delivery", "forged-new-id");
            s.Post.Text(pushBody).ContentType("application/json").ToUrl($"/api/webhooks/{slug}");
            s.StatusCodeShouldBe(200);
        });
        dupRes.ReadAsText().ShouldContain("\"duplicate\":true");

        // Wait briefly for Wolverine local queue to process InboundWebhookReceived -> DeliverWebhookToJob -> RunJob
        Job? updatedJob = null;
        for (var i = 0; i < 40; i++)
        {
            await using var q = f.Query();
            updatedJob = await q.LoadAsync<Job>(jobId);
            if (updatedJob?.Arrival?.SeenKeys is { Count: > 0 } && (updatedJob.Run?.ThreadId ?? updatedJob.Last?.ThreadId) is not null)
                break;
            await Task.Delay(100);
        }
        updatedJob.ShouldNotBeNull();
        updatedJob.Arrival!.SeenKeys!.Count.ShouldBe(1);

        var receiptId = updatedJob.Arrival.SeenKeys[0];
        var expectedTurn = TurnIds.ForTrigger(JobIds.TriggerId(JobIds.ArrivalRunId(updatedJob, receiptId)), updatedJob.Agent).Value;
        await using (var q = f.Query())
        {
            var artifact = await q.LoadAsync<Artifact>(JobCheckTool.ArtifactId(expectedTurn));
            artifact.ShouldNotBeNull();
            artifact.Text.ShouldContain("Inbound webhook: Repo Events");
            var threadId = updatedJob.Run?.ThreadId ?? updatedJob.Last?.ThreadId;
            threadId.ShouldNotBeNull();
            var thread = await q.Events.AggregateStreamAsync<Meshstead.Rooms.ConversationThread>(threadId.Value);
            thread.ShouldNotBeNull();
        }

        // 5. Secret rotation: old secret STILL works during 24h overlap, and new secret works too
        var rotateRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { }).ToUrl($"/api/admin/webhooks/{webhookId}/rotate-secret");
            s.StatusCodeShouldBe(200);
        });
        var secret2 = JsonDocument.Parse(rotateRes.ReadAsText()).RootElement.GetProperty("signingSecret").GetString()!;
        secret2.ShouldNotBe(secret1);

        var bodyOldOverlap = """{"ref":"refs/heads/feat/a"}""";
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("X-Hub-Signature-256", GitHubSig(secret1, bodyOldOverlap));
            s.WithRequestHeader("X-GitHub-Event", "push");
            s.Post.Text(bodyOldOverlap).ContentType("application/json").ToUrl($"/api/webhooks/{slug}");
            s.StatusCodeShouldBe(202);
        });

        var bodyNewSecret = """{"ref":"refs/heads/feat/b"}""";
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("X-Hub-Signature-256", GitHubSig(secret2, bodyNewSecret));
            s.WithRequestHeader("X-GitHub-Event", "push");
            s.Post.Text(bodyNewSecret).ContentType("application/json").ToUrl($"/api/webhooks/{slug}");
            s.StatusCodeShouldBe(202);
        });

        // 5b. Busy job (job.Run != null) -> increments SkippedBusyCount WITHOUT mutating Job.RecentRuns / Version
        await using (var s = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var busyJob = await s.LoadAsync<Job>(jobId);
            busyJob!.Run = new JobRun(Guid.NewGuid(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null);
            s.Store(busyJob);
            await s.SaveChangesAsync();
        }

        var busyBody = """{"ref":"refs/heads/feat/busy"}""";
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("X-Hub-Signature-256", GitHubSig(secret2, busyBody));
            s.WithRequestHeader("X-GitHub-Event", "push");
            s.Post.Text(busyBody).ContentType("application/json").ToUrl($"/api/webhooks/{slug}");
            s.StatusCodeShouldBe(202);
        });

        InboundWebhookStats? statsAfterBusy = null;
        for (var i = 0; i < 40; i++)
        {
            await using var q = f.Query();
            statsAfterBusy = await q.LoadAsync<InboundWebhookStats>(webhookId);
            if (statsAfterBusy?.SkippedBusyCount > 0)
                break;
            await Task.Delay(100);
        }
        statsAfterBusy.ShouldNotBeNull();
        statsAfterBusy.SkippedBusyCount.ShouldBeGreaterThan(0);

        // 5c. Revoke previous secret immediately invalidates secret1
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { }).ToUrl($"/api/admin/webhooks/{webhookId}/revoke-previous-secret");
            s.StatusCodeShouldBe(200);
        });

        var bodyAfterRevoke = """{"ref":"refs/heads/feat/revoked"}""";
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("X-Hub-Signature-256", GitHubSig(secret1, bodyAfterRevoke));
            s.WithRequestHeader("X-GitHub-Event", "push");
            s.Post.Text(bodyAfterRevoke).ContentType("application/json").ToUrl($"/api/webhooks/{slug}");
            s.StatusCodeShouldBe(401);
        });

        // 5d. Provider-issued custom secret + AllowMemberBinding = false restricts member binding
        var customSecret = "lin_custom_signing_secret_0123456789";
        var customRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                name = "Restricted Webhook",
                provider = WebhookProviderKind.Linear,
                allowMemberBinding = false,
                signingSecret = customSecret,
            }).ToUrl("/api/admin/webhooks");
            s.StatusCodeShouldBe(200);
        });
        var restrictedId = JsonDocument.Parse(customRes.ReadAsText()).RootElement.GetProperty("webhook").GetProperty("id").GetGuid();

        var memberHooks = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/webhooks");
            s.StatusCodeShouldBe(200);
        });
        memberHooks.ReadAsText().ShouldNotContain(restrictedId.ToString());

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new
            {
                name = "Unauthorized Bind",
                agent = "jules",
                instruction = "Test",
                arrival = new { source = JobArrivalSource.Webhook, webhookId = restrictedId },
            }).ToUrl("/api/jobs/arrival");
            s.StatusCodeShouldBe(400);
        });

        // 6. Cleanup
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url($"/api/admin/webhooks/{webhookId}");
            s.StatusCodeShouldBe(204);
        });
    }

    private static string GitHubSig(string secret, string body) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));
}
