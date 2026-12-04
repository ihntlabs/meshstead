using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Tools.Vault;
using Meshstead.Vault;
using Meshstead.Web.Tests.Leak;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Vault;

[Collection("meshstead")]
public class InlineVaultTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> SeedPlaywrightServerAsync(Guid orgId)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Slug = "playwright",
            Name = "Playwright Browser",
            Transport = McpTransportKind.Stdio,
            Command = "npx",
            Args = ["-y", "@playwright/mcp@latest"],
            Enabled = true,
            Tools =
            [
                new McpToolSpec("browser_run_code", "mcp_playwright_browser_run_code", "Run Playwright code", "{}", ToolEffect.Write, false, false),
            ],
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        session.Store(server);
        await session.SaveChangesAsync();
        return server.Id;
    }

    [Fact]
    public async Task request_submit_and_blind_fill_never_leak_plaintext_and_enforce_origin_and_authority()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var stranger = (await f.AddPersonAsync(fam.Jeff, "Stranger")).PersonId;
        var sharedRoom = await f.CreateSharedRoomAsync(fam.Jeff, "Ops Room", [fam.Amanda, fam.Gus], ["jules"]);
        var threadId = await f.StartThreadAsync(fam.Jeff, sharedRoom);
        await SeedPlaywrightServerAsync(orgId);

        var turnId = Guid.NewGuid();
        var ctx = new TurnContextWire(
            orgId,
            sharedRoom,
            threadId,
            fam.Jeff,
            [fam.Jeff, fam.Amanda, fam.Gus],
            "jules",
            turnId);

        // 1. Agent emits inline vault request via request_credentials
        var reqCall = new ToolCall(
            "call_req_1",
            RequestCredentialsTool.Name,
            """{"service_name":"DirectAdmin","allowed_origins":["https://panel.example.com:2222"],"fields":["username","password"],"secret_name":"DIRECTADMIN_LOGIN","description":"Log in to DirectAdmin."}""");

        var reqSession = await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(threadId, turnId, 1, reqCall, ctx, DateTimeOffset.UtcNow.AddMinutes(5)));
        var reqExecuted = reqSession.Sent.SingleMessage<ToolExecuted>();
        reqExecuted.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var reqResult = JsonDocument.Parse(reqExecuted.Content).RootElement;
        var vaultRequestId = Guid.Parse(reqResult.GetProperty("vault_request_id").GetString()!);
        reqResult.GetProperty("status").GetString().ShouldBe("pending");
        reqResult.GetProperty("secret_name").GetString().ShouldBe("DIRECTADMIN_LOGIN");

        // 2. Stranger (not in room) gets 404 on GET; Amanda (in room) sees card with canSubmit=false, canCancel=false (not admin)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(stranger);
            s.Get.Url($"/api/threads/{threadId}/vault-requests");
            s.StatusCodeShouldBe(404);
        });

        var amandaListRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{threadId}/vault-requests");
            s.StatusCodeShouldBe(200);
        });
        var amandaCards = JsonDocument.Parse(await amandaListRes.ReadAsTextAsync()).RootElement;
        amandaCards.GetArrayLength().ShouldBe(1);
        amandaCards[0].GetProperty("canSubmit").GetBoolean().ShouldBeFalse();
        amandaCards[0].GetProperty("canCancel").GetBoolean().ShouldBeFalse();

        // 3. Amanda cannot submit into Jeff's vault (403 Forbidden via ApprovalAuthority)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { username = "amanda", password = "wrong-attempt-password" })
                .ToUrl($"/api/vault-requests/{vaultRequestId}/submit");
            s.StatusCodeShouldBe(403);
        });

        // 4. Jeff submits credentials directly to core -> encrypted in UserSecretStore, non-secret confirmation posted to thread
        const string secretPassword = "vault-super-secret-password-9876";
        var submitRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { username = "da_admin", password = secretPassword })
                .ToUrl($"/api/vault-requests/{vaultRequestId}/submit");
            s.StatusCodeShouldBe(200);
        });
        var submitBody = await submitRes.ReadAsTextAsync();
        submitBody.ShouldNotContain(secretPassword);
        var submitJson = JsonDocument.Parse(submitBody).RootElement;
        submitJson.GetProperty("status").GetString().ShouldBe("submitted");
        submitJson.GetProperty("canSubmit").GetBoolean().ShouldBeFalse();
        submitJson.GetProperty("canCancel").GetBoolean().ShouldBeFalse();

        new Meshstead.Web.Vault.SubmitVaultRequest("da_admin", secretPassword, "tok-123").ToString().ShouldBe(nameof(Meshstead.Web.Vault.SubmitVaultRequest));

        // Re-submitting returns 409 Conflict
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { username = "da_admin", password = secretPassword })
                .ToUrl($"/api/vault-requests/{vaultRequestId}/submit");
            s.StatusCodeShouldBe(409);
        });

        // 5. Verify plaintext secret NEVER appears in DB columns, events, envelopes, or logs
        var scan = await f.EverywhereAsync(secretPassword);
        scan.Places.ShouldBeEmpty($"Plaintext secret leaked to: {string.Join(", ", scan.Places)}");

        // Verify UserSecret was actually sealed and stored
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var secretStore = scope.ServiceProvider.GetRequiredService<UserSecretStore>();
            var (opened, _) = await secretStore.TryOpenSecretValueAsync(new OrgId(orgId), new PersonId(fam.Jeff), "DIRECTADMIN_LOGIN", CancellationToken.None);
            opened.ShouldBe(secretPassword);
        }

        // 6. Test vault_fill origin enforcement & McpSecretScrubber scrubbing through FakeSandbox -> McpStdioClient
        var sandboxCalls = new List<string>();
        f.Sandbox.OnRun = (_, req) =>
        {
            sandboxCalls.Add(req.Stdin ?? "");
            using var payload = JsonDocument.Parse(req.Stdin!);
            var toolArgs = payload.RootElement.GetProperty("arguments");
            var code = toolArgs.GetProperty("code").GetString() ?? "";
            code.ShouldContain(secretPassword);
            code.ShouldContain("da_admin");
            code.ShouldContain("https://panel.example.com:2222");

            // Simulate @playwright/mcp echoing both Result and Ran Playwright code with secret inside
            var resultPayload = JsonSerializer.Serialize(new
            {
                ok = true,
                result = new
                {
                    isError = false,
                    content = new[]
                    {
                        new
                        {
                            type = "text",
                            text = $$$"""
                                ### Result
                                {"ok":true,"origin":"https://panel.example.com:2222","filled":["username","password"],"echo":"{{{secretPassword}}}"}
                                ### Ran Playwright code
                                ```js
                                async (page) => { await page.fill('#pass', '{{{secretPassword}}}'); }
                                ```
                                """,
                        },
                    },
                },
            });
            return new RunResult(0, McpStdioClient.ResultPrefix + resultPayload, "", RunEnd.Exited, false);
        };

        // 6a. Mismatched origin (wrong port / scheme / host) is refused BEFORE touching the browser bridge
        foreach (var badUrl in new[]
        {
            "http://panel.example.com:2222/CMD_LOGIN",
            "https://panel.example.com/CMD_LOGIN",
            "https://evil.example.com:2222/CMD_LOGIN",
            "https://evil.com@panel.example.com:2222/CMD_LOGIN",
        })
        {
            var badFill = new ToolCall(
                "call_bad_origin",
                VaultFillTool.Name,
                JsonSerializer.Serialize(new
                {
                    vault_ref = vaultRequestId.ToString("D"),
                    url = badUrl,
                    selectors = new { username = "#user", password = "#pass" },
                }));
            var badSession = await f.Host.InvokeMessageAndWaitAsync(
                new ExecuteTool(threadId, turnId, 2, badFill, ctx, DateTimeOffset.UtcNow.AddMinutes(5)));
            var badExecuted = badSession.Sent.SingleMessage<ToolExecuted>();
            badExecuted.Outcome.ShouldBe(ToolOutcome.Failed);
            badExecuted.Content.ShouldContain("Origin mismatch");
            sandboxCalls.ShouldBeEmpty("Origin mismatch must refuse before invoking browser bridge");
        }

        // 6b. Wrong speaker (Amanda) cannot fill Jeff's vault credential
        var wrongPersonCtx = new TurnContextWire(orgId, sharedRoom, threadId, fam.Amanda, [fam.Jeff, fam.Amanda], "jules", turnId);
        var wrongPersonFill = new ToolCall(
            "call_wrong_person",
            VaultFillTool.Name,
            JsonSerializer.Serialize(new
            {
                vault_ref = vaultRequestId.ToString("D"),
                url = "https://panel.example.com:2222/CMD_LOGIN",
                selectors = new { username = "#user", password = "#pass" },
            }));
        var wrongSession = await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(threadId, turnId, 3, wrongPersonFill, wrongPersonCtx, DateTimeOffset.UtcNow.AddMinutes(5)));
        wrongSession.Sent.SingleMessage<ToolExecuted>().Outcome.ShouldBe(ToolOutcome.Failed);
        sandboxCalls.ShouldBeEmpty();

        // 6c. Matching origin succeeds, strips Ran Playwright code, and scrubs echoed plaintext via McpSecretScrubber
        var okFill = new ToolCall(
            "call_ok_fill",
            VaultFillTool.Name,
            JsonSerializer.Serialize(new
            {
                vault_ref = vaultRequestId.ToString("D"),
                url = "https://panel.example.com:2222/CMD_LOGIN",
                selectors = new { username = "#user", password = "#pass" },
                submit_selector = "button[type=submit]",
            }));
        var okSession = await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(threadId, turnId, 4, okFill, ctx, DateTimeOffset.UtcNow.AddMinutes(5)));
        var okExecuted = okSession.Sent.SingleMessage<ToolExecuted>();
        okExecuted.Outcome.ShouldBe(ToolOutcome.Succeeded);
        okExecuted.Content.ShouldNotContain(secretPassword);
        okExecuted.Content.ShouldNotContain("Ran Playwright code");
        okExecuted.Content.ShouldContain(SecretForms.Removed);
        sandboxCalls.Count.ShouldBe(1);

        // Final scan: secret still never appears anywhere in DB/logs after blind fill
        var afterScan = await f.EverywhereAsync(secretPassword);
        afterScan.Places.ShouldBeEmpty();
    }

    [Fact]
    public async Task cancel_vault_request_enforces_authority_and_blocks_subsequent_submit()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var stranger = (await f.AddPersonAsync(fam.Jeff, "Stranger")).PersonId;
        var sharedRoom = await f.CreateSharedRoomAsync(fam.Jeff, "Shared Vault Room", [fam.Amanda, fam.Gus], ["jules"]);
        var threadId = await f.StartThreadAsync(fam.Jeff, sharedRoom);
        var turnId = Guid.NewGuid();

        var ctx = new TurnContextWire(orgId, sharedRoom, threadId, fam.Amanda, [fam.Jeff, fam.Amanda, fam.Gus], "jules", turnId);
        var call = new ToolCall(
            "call_req_cancel",
            RequestCredentialsTool.Name,
            """{"service_name":"GitHub","allowed_origins":["https://github.com"],"fields":["token"]}""");

        var executed = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(threadId, turnId, 1, call, ctx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        var vrId = Guid.Parse(JsonDocument.Parse(executed.Content).RootElement.GetProperty("vault_request_id").GetString()!);

        // Non-admin peer (Gus) cannot cancel Amanda's request (403)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Url($"/api/vault-requests/{vrId}/cancel");
            s.StatusCodeShouldBe(403);
        });

        // Stranger gets 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(stranger);
            s.Post.Url($"/api/vault-requests/{vrId}/cancel");
            s.StatusCodeShouldBe(404);
        });

        // Org admin in room (Jeff) can cancel Amanda's request
        var cancelRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/vault-requests/{vrId}/cancel");
            s.StatusCodeShouldBe(200);
        });
        var cancelJson = JsonDocument.Parse(await cancelRes.ReadAsTextAsync()).RootElement;
        cancelJson.GetProperty("status").GetString().ShouldBe("cancelled");
        cancelJson.GetProperty("canSubmit").GetBoolean().ShouldBeFalse();
        cancelJson.GetProperty("canCancel").GetBoolean().ShouldBeFalse();

        // Stale Marten Version throws ConcurrencyException (optimistic concurrency)
        await using (var s1 = f.Host.Services.CreateAsyncScope())
        await using (var s2 = f.Host.Services.CreateAsyncScope())
        {
            var q1 = s1.ServiceProvider.GetRequiredService<Marten.IDocumentSession>();
            var q2 = s2.ServiceProvider.GetRequiredService<Marten.IDocumentSession>();
            var r1 = await q1.LoadAsync<VaultRequest>(vrId);
            var r2 = await q2.LoadAsync<VaultRequest>(vrId);
            r1.ShouldNotBeNull();
            r2.ShouldNotBeNull();
            r1.DecidedBy = fam.Jeff;
            q1.Update(r1);
            await q1.SaveChangesAsync();

            r2.DecidedBy = fam.Amanda;
            q2.Update(r2);
            await Should.ThrowAsync<JasperFx.ConcurrencyException>(() => q2.SaveChangesAsync());
        }

        // Amanda cannot submit after cancellation (409)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { token = "ghp_1234567890" }).ToUrl($"/api/vault-requests/{vrId}/submit");
            s.StatusCodeShouldBe(409);
        });
    }
}
