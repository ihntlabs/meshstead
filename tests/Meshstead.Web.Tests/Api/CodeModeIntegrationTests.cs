using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Agents;
using Meshstead.Egress;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Tools.CodeMode;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// End-to-end integration tests for Code Mode (<c>http://tools.meshstead.internal</c>) over a real
/// <see cref="AlbaHost"/>, Postgres/Marten store, Wolverine DI container, live TCP <see cref="EgressListener"/>,
/// <see cref="EgressWire"/> preamble, and <see cref="ExecuteCodeTool"/> / <see cref="CommandRun"/> flow.
/// </summary>
[Collection("meshstead")]
public sealed class CodeModeIntegrationTests(MeshsteadFixture f) : IAsyncLifetime
{
    private const string EgressToken = "cm-egress-token-0123456789-abcdefghij";
    private const string PublicHost = "example.com";
    private static readonly IPAddress PublicIp = IPAddress.Parse("93.184.216.34");
    private static readonly IPAddress SandboxAddress = IPAddress.Parse("127.0.0.2");

    private static readonly string[] DefaultAgentTools =
    [
        "execute_code",
        "current_time",
        "list_read",
        "read_file",
        "write_file",
        "react_to_message",
        "scratchpad",
        "admin_inspect_harness",
        "vault_fill",
        "device_status",
    ];

    public async ValueTask InitializeAsync() => await f.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task discovery_and_batched_read_only_calls_succeed_with_zero_network_use_rows()
    {
        await using var env = await StartEnvironmentAsync();
        var setup = await SetupPrivateConversationAsync(env.Host, DefaultAgentTools);
        var workspaceKey = WorkspaceKey.ForPerson(setup.PersonId, setup.AgentId);

        await SeedListAsync(env.Host, setup.OrgId, Scope.Person(new PersonId(setup.PersonId)).ToString(),
            "Groceries", setup.PersonId, "coffee beans", "oat milk");

        env.Sandbox.Backing.Files[workspaceKey] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["notes.txt"] = "alpha line\nbeta line",
        };

        string? capturedToken = null;
        string? discoveryBody = null;
        string? filteredBody = null;
        string? batchBody = null;

        env.Sandbox.OnRunAsync = async (ws, req, ct) =>
        {
            ws.ShouldBe(workspaceKey);
            capturedToken = req.CodeModeToken;
            capturedToken.ShouldNotBeNull();
            capturedToken.Length.ShouldBe(43);

            // Absolute-form GET http://tools.meshstead.internal/v1/tools
            var toolsResp = await SendCodeModeAsync(env.Port, ws, "GET",
                "http://tools.meshstead.internal/v1/tools", capturedToken, bodyJson: null, ct);
            toolsResp.EgressAnswer.ShouldBe("OK");
            toolsResp.StatusCode.ShouldBe(200);
            discoveryBody = toolsResp.Body;

            // Origin-form GET with filter query
            var filteredResp = await SendCodeModeAsync(env.Port, ws, "GET",
                "/v1/tools?q=list", capturedToken, bodyJson: null, ct);
            filteredResp.EgressAnswer.ShouldBe("OK");
            filteredResp.StatusCode.ShouldBe(200);
            filteredBody = filteredResp.Body;

            // Batched POST http://tools.meshstead.internal/v1/call with real read-only tools
            var batchJson = """
                {
                  "calls": [
                    {"id":"t1","tool":"current_time","arguments":{}},
                    {"id":"l1","tool":"list_read","arguments":{"name":"Groceries"}},
                    {"id":"f1","tool":"read_file","arguments":{"path":"notes.txt"}}
                  ]
                }
                """;
            var callResp = await SendCodeModeAsync(env.Port, ws, "POST",
                "http://tools.meshstead.internal/v1/call", capturedToken, batchJson, ct);
            callResp.EgressAnswer.ShouldBe("OK");
            callResp.StatusCode.ShouldBe(200);
            batchBody = callResp.Body;

            return new RunResult(0, "batch complete\n", "", RunEnd.Exited, false);
        };

        var result = await RunExecuteCodeAsync(env.Host, setup.Context);

        result.Outcome.ShouldBe(ToolOutcome.Succeeded);
        result.Content.ShouldStartWith($"exit 0\n{NetworkLine.None}\n");
        result.Content.ShouldContain("batch complete");

        // Verify discovery returned only eligible read-only assigned tools (plus artifact_read).
        using (var toolsDoc = JsonDocument.Parse(discoveryBody!))
        {
            var names = toolsDoc.RootElement.GetProperty("tools")
                .EnumerateArray()
                .Select(e => e.GetProperty("name").GetString()!)
                .ToFrozenSet(StringComparer.Ordinal);

            names.ShouldContain("current_time");
            names.ShouldContain("list_read");
            names.ShouldContain("read_file");
            names.ShouldContain("artifact_read");

            names.ShouldNotContain("execute_code");
            names.ShouldNotContain("write_file");
            names.ShouldNotContain("react_to_message");
            names.ShouldNotContain("scratchpad");
            names.ShouldNotContain("admin_inspect_harness");
            names.ShouldNotContain("vault_fill");
            names.ShouldNotContain("device_status");
            names.ShouldNotContain("memory_search"); // Not in agent.Tools
        }

        using (var filteredDoc = JsonDocument.Parse(filteredBody!))
        {
            var filteredNames = filteredDoc.RootElement.GetProperty("tools")
                .EnumerateArray()
                .Select(e => e.GetProperty("name").GetString()!)
                .ToList();
            filteredNames.ShouldBe(["list_read"]);
        }

        using (var batchDoc = JsonDocument.Parse(batchBody!))
        {
            var root = batchDoc.RootElement;
            root.GetProperty("ok").GetBoolean().ShouldBeTrue();
            root.GetProperty("remainingCalls").GetInt32().ShouldBe(CodeModeLimits.MaxCallsPerLease - 3);

            var items = root.GetProperty("results").EnumerateArray().ToList();
            items.Count.ShouldBe(3);

            items[0].GetProperty("id").GetString().ShouldBe("t1");
            items[0].GetProperty("ok").GetBoolean().ShouldBeTrue();
            items[0].GetProperty("tool").GetString().ShouldBe("current_time");

            items[1].GetProperty("id").GetString().ShouldBe("l1");
            items[1].GetProperty("ok").GetBoolean().ShouldBeTrue();
            items[1].GetProperty("content").GetString()!.ShouldContain("coffee beans");

            items[2].GetProperty("id").GetString().ShouldBe("f1");
            items[2].GetProperty("ok").GetBoolean().ShouldBeTrue();
            items[2].GetProperty("content").GetString()!.ShouldContain("alpha line");
        }

        // Zero NetworkUse rows and zero approval cards persisted in Postgres.
        await using (var q = env.Host.DocumentStore().QuerySession())
        {
            (await q.Query<NetworkUse>().CountAsync()).ShouldBe(0);
            (await q.Query<EgressApprovalRequest>().CountAsync()).ShouldBe(0);
        }

        // Post-dispose replay of the revoked token is refused at egress admission (NO NoCommand).
        var replay = await SendPreambleOnlyAsync(env.Port, workspaceKey, EgressKind.Http,
            CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort);
        replay.ShouldBe("NO NoCommand");
    }

    [Fact]
    public async Task connect_port_80_tunnel_serves_origin_form_discovery_and_calls_with_zero_network_use_rows()
    {
        await using var env = await StartEnvironmentAsync();
        var setup = await SetupPrivateConversationAsync(env.Host, DefaultAgentTools, workspaceNetworkOff: true);
        var workspaceKey = WorkspaceKey.ForPerson(setup.PersonId, setup.AgentId);

        string? toolsBody = null;
        string? callBody = null;

        env.Sandbox.OnRunAsync = async (ws, req, ct) =>
        {
            ws.ShouldBe(workspaceKey);
            var token = req.CodeModeToken!;

            // Simulate Node 24 undici EnvHttpProxyAgent: CONNECT tools.meshstead.internal:80 preamble,
            // followed by raw origin-form HTTP/1.1 requests inside the tunnel.
            var toolsResp = await SendCodeModeAsync(env.Port, ws, "GET",
                "/v1/tools", token, bodyJson: null, ct, kind: EgressKind.Connect);
            toolsResp.EgressAnswer.ShouldBe("OK");
            toolsResp.StatusCode.ShouldBe(200);
            toolsBody = toolsResp.Body;

            var callResp = await SendCodeModeAsync(env.Port, ws, "POST",
                "/v1/call", token, """{"tool":"current_time","arguments":{}}""", ct, kind: EgressKind.Connect);
            callResp.EgressAnswer.ShouldBe("OK");
            callResp.StatusCode.ShouldBe(200);
            callBody = callResp.Body;

            return new RunResult(0, "connect ok\n", "", RunEnd.Exited, false);
        };

        var result = await RunExecuteCodeAsync(env.Host, setup.Context);

        result.Outcome.ShouldBe(ToolOutcome.Succeeded);
        result.Content.ShouldStartWith($"exit 0\n{NetworkLine.None}\n");
        result.Content.ShouldContain("connect ok");

        using (var toolsDoc = JsonDocument.Parse(toolsBody!))
        {
            toolsDoc.RootElement.GetProperty("ok").GetBoolean().ShouldBeTrue();
            var names = toolsDoc.RootElement.GetProperty("tools")
                .EnumerateArray()
                .Select(e => e.GetProperty("name").GetString()!)
                .ToFrozenSet(StringComparer.Ordinal);
            names.ShouldContain("current_time");
        }

        using (var callDoc = JsonDocument.Parse(callBody!))
        {
            callDoc.RootElement.GetProperty("ok").GetBoolean().ShouldBeTrue();
            callDoc.RootElement.GetProperty("tool").GetString().ShouldBe("current_time");
        }

        // Zero NetworkUse rows and zero approval cards persisted in Postgres.
        await using (var q = env.Host.DocumentStore().QuerySession())
        {
            (await q.Query<NetworkUse>().CountAsync()).ShouldBe(0);
            (await q.Query<EgressApprovalRequest>().CountAsync()).ShouldBe(0);
        }

        // Post-dispose replay over CONNECT :80 is refused at egress admission (NO NoCommand).
        var replay = await SendPreambleOnlyAsync(env.Port, workspaceKey, EgressKind.Connect,
            CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort);
        replay.ShouldBe("NO NoCommand");
    }

    [Fact]
    public async Task works_with_org_network_off_while_external_host_and_non_persistent_keys_are_refused()
    {
        await using var env = await StartEnvironmentAsync();
        var setup = await SetupPrivateConversationAsync(env.Host, DefaultAgentTools, workspaceNetworkOff: true);
        var workspaceKey = WorkspaceKey.ForPerson(setup.PersonId, setup.AgentId);

        env.Sandbox.OnRunAsync = async (ws, req, ct) =>
        {
            req.CodeModeToken.ShouldNotBeNull();

            // Code Mode succeeds even with WorkspaceNetworkOff = true (OrgOn = false).
            var toolsResp = await SendCodeModeAsync(env.Port, ws, "GET",
                "http://tools.meshstead.internal/v1/tools", req.CodeModeToken, bodyJson: null, ct);
            toolsResp.EgressAnswer.ShouldBe("OK");
            toolsResp.StatusCode.ShouldBe(200);

            var callResp = await SendCodeModeAsync(env.Port, ws, "POST",
                "http://tools.meshstead.internal/v1/call", req.CodeModeToken,
                """{"tool":"current_time","arguments":{}}""", ct);
            callResp.EgressAnswer.ShouldBe("OK");
            callResp.StatusCode.ShouldBe(200);

            // External host CONNECT on the exact same live window is refused with NO Off.
            var externalVerdict = await SendPreambleOnlyAsync(env.Port, ws, EgressKind.Connect, PublicHost, 443);
            externalVerdict.ShouldBe("NO Off");

            // Non-persistent workspace keys (s- scratch, m- MCP) are refused unconditionally.
            var scratchKey = WorkspaceKey.ForScratch(Guid.NewGuid());
            var mcpKey = WorkspaceKey.ForMcp(setup.OrgId, "demo");
            (await SendPreambleOnlyAsync(env.Port, scratchKey, EgressKind.Http,
                CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort)).ShouldBe("NO Off");
            (await SendPreambleOnlyAsync(env.Port, mcpKey, EgressKind.Http,
                CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort)).ShouldBe("NO Off");

            return new RunResult(0, "ok\n", "", RunEnd.Exited, false);
        };

        var result = await RunExecuteCodeAsync(env.Host, setup.Context);
        result.Outcome.ShouldBe(ToolOutcome.Succeeded);
        result.Content.ShouldStartWith("exit 0\n");

        // External refusal may record a NetworkUse row for example.com, never for tools.meshstead.internal.
        await using var q = env.Host.DocumentStore().QuerySession();
        var uses = await q.Query<NetworkUse>().ToListAsync();
        uses.SelectMany(u => u.Rows).ShouldNotContain(r =>
            string.Equals(r.Host, CodeModeLimits.VirtualHost, StringComparison.OrdinalIgnoreCase));
        uses.SelectMany(u => u.Rows).ShouldContain(r => r.Host == PublicHost && r.Refusal == nameof(EgressRefusal.Off));
    }

    [Fact]
    public async Task wall1_rejects_blocked_mutating_unassigned_and_visibility_withheld_tools()
    {
        await using var env = await StartEnvironmentAsync();
        var setup = await SetupSharedConversationAsync(env.Host, DefaultAgentTools);
        var workspaceKey = WorkspaceKey.ForRoom(setup.RoomId, setup.AgentId);

        const string privateCanary = "SUPER_PRIVATE_CANARY_9911";
        await SeedListAsync(env.Host, setup.OrgId, Scope.Person(new PersonId(setup.JeffId)).ToString(),
            "Private Jeff List", setup.JeffId, privateCanary);

        env.Sandbox.OnRunAsync = async (ws, req, ct) =>
        {
            var token = req.CodeModeToken!;

            // 1. Mutating and hard-blocked tools -> 403 and zero workspace mutation.
            var blockedTools = new (string Name, string Args)[]
            {
                ("write_file", """{"path":"pwned.txt","content":"nope"}"""),
                ("react_to_message", """{"message_id":"00000000-0000-0000-0000-000000000001","emoji":"👍"}"""),
                ("scratchpad", """{"action":"add","text":"nope"}"""),
                ("admin_inspect_harness", "{}"),
                ("execute_code", """{"language":"bash","code":"echo nope"}"""),
                ("device_status", "{}"),
                ("vault_fill", "{}"),
            };

            foreach (var (name, args) in blockedTools)
            {
                var body = $$"""{"tool":"{{name}}","arguments":{{args}}}""";
                var resp = await SendCodeModeAsync(env.Port, ws, "POST",
                    "http://tools.meshstead.internal/v1/call", token, body, ct);
                resp.EgressAnswer.ShouldBe("OK");
                resp.StatusCode.ShouldBe(403, $"Expected 403 for {name}, got {resp.StatusCode}: {resp.Body}");
                using var doc = JsonDocument.Parse(resp.Body);
                var error = doc.RootElement.GetProperty("error").GetString();
                error.ShouldBeOneOf(CodeModeToolPolicy.BlockedCategory, CodeModeToolPolicy.MutatingTool);
            }

            // 2. Unassigned read tool -> 403 unauthorized_tool.
            var unassigned = await SendCodeModeAsync(env.Port, ws, "POST",
                "http://tools.meshstead.internal/v1/call", token,
                """{"tool":"memory_search","arguments":{"query":"anything"}}""", ct);
            unassigned.StatusCode.ShouldBe(403);
            using (var doc = JsonDocument.Parse(unassigned.Body))
                doc.RootElement.GetProperty("error").GetString().ShouldBe(CodeModeToolPolicy.UnauthorizedTool);

            // 3. Querying Jeff's personal list from the shared room never leaks private content.
            var privateList = await SendCodeModeAsync(env.Port, ws, "POST",
                "http://tools.meshstead.internal/v1/call", token,
                """{"tool":"list_read","arguments":{"name":"Private Jeff List"}}""", ct);
            privateList.Body.ShouldNotContain(privateCanary);

            // 4. Live shared-room VisibilityPolicy withholding:
            // Remove Amanda from the shared room while Jeff (the speaker) stays in it.
            // CheckLivenessAsync still passes (Jeff is in room), then VisibilityPolicy.UsableFor([Jeff, Amanda], room:G)
            // fails closed -> 403 visibility_withheld.
            await using (var s = env.Host.DocumentStore().LightweightSession())
            {
                var room = (await s.LoadAsync<Room>(setup.RoomId, ct))!;
                room.People = [setup.JeffId];
                s.Store(room);
                await s.SaveChangesAsync(ct);
            }

            var withheld = await SendCodeModeAsync(env.Port, ws, "POST",
                "http://tools.meshstead.internal/v1/call", token,
                """{"tool":"current_time","arguments":{}}""", ct);
            withheld.StatusCode.ShouldBe(403);
            using (var doc = JsonDocument.Parse(withheld.Body))
            {
                doc.RootElement.GetProperty("error").GetString().ShouldBe(CodeModeBroker.VisibilityWithheld);
                doc.RootElement.GetProperty("message").GetString().ShouldBe(SubagentDelegationPolicy.WithheldResult);
            }

            return new RunResult(0, "wall1 ok\n", "", RunEnd.Exited, false);
        };

        var result = await RunExecuteCodeAsync(env.Host, setup.Context);
        result.Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Confirm write_file never touched the workspace.
        env.Sandbox.Backing.Files.GetValueOrDefault(workspaceKey)?.ContainsKey("pwned.txt").ShouldNotBe(true);
    }

    [Fact]
    public async Task wall1_rejects_wrong_token_cross_workspace_replay_closed_thread_and_disabled_person()
    {
        await using var env = await StartEnvironmentAsync();
        var setup = await SetupPrivateConversationAsync(env.Host, DefaultAgentTools);
        var workspaceKey = WorkspaceKey.ForPerson(setup.PersonId, setup.AgentId);
        var otherWorkspaceKey = WorkspaceKey.ForPerson(Guid.NewGuid(), setup.AgentId);

        env.Sandbox.OnRunAsync = async (ws, req, ct) =>
        {
            var token = req.CodeModeToken!;

            // Wrong bearer token -> 401 invalid_or_expired_token.
            var wrongToken = await SendCodeModeAsync(env.Port, ws, "GET",
                "http://tools.meshstead.internal/v1/tools", "not-the-right-token-at-all", bodyJson: null, ct);
            wrongToken.EgressAnswer.ShouldBe("OK");
            wrongToken.StatusCode.ShouldBe(401);
            using (var doc = JsonDocument.Parse(wrongToken.Body))
                doc.RootElement.GetProperty("error").GetString().ShouldBe(CodeModeBroker.InvalidOrExpiredToken);

            // Cross-workspace replay: a live lease on another p- workspace rejects this command's token -> 401.
            var windows = env.Host.Services.GetRequiredService<EgressWindows>();
            using var otherLease = CodeModeLease.Mint(
                otherWorkspaceKey,
                setup.Context,
                new[] { "current_time" }.ToFrozenSet(StringComparer.Ordinal),
                DateTimeOffset.UtcNow.AddMinutes(1));
            using (var otherWindow = await windows.OpenAsync(
                otherWorkspaceKey, setup.Context.Org, setup.Context.Room,
                static _ => Task.FromResult<IReadOnlyList<Meshstead.Tools.Git.GitTransportOption>>([]),
                sshAgent: null, ct, codeMode: otherLease))
            {
                var crossWs = await SendCodeModeAsync(env.Port, otherWorkspaceKey, "GET",
                    "http://tools.meshstead.internal/v1/tools", token, bodyJson: null, ct);
                crossWs.EgressAnswer.ShouldBe("OK");
                crossWs.StatusCode.ShouldBe(401);
                using var doc = JsonDocument.Parse(crossWs.Body);
                doc.RootElement.GetProperty("error").GetString().ShouldBe(CodeModeBroker.InvalidOrExpiredToken);
            }

            // Close the thread mid-command -> 403 thread_closed on both /v1/tools and /v1/call.
            await using (var s = env.Host.DocumentStore().LightweightSession())
            {
                var stream = await s.Events.FetchForExclusiveWriting<ConversationThread>(setup.ThreadId, ct);
                stream.AppendOne(new ThreadClosed(setup.PersonId, DateTimeOffset.UtcNow));
                await s.SaveChangesAsync(ct);
            }

            var closedTools = await SendCodeModeAsync(env.Port, ws, "GET",
                "http://tools.meshstead.internal/v1/tools", token, bodyJson: null, ct);
            closedTools.StatusCode.ShouldBe(403);
            using (var doc = JsonDocument.Parse(closedTools.Body))
                doc.RootElement.GetProperty("error").GetString().ShouldBe(CodeModeBroker.ThreadClosed);

            var closedCall = await SendCodeModeAsync(env.Port, ws, "POST",
                "http://tools.meshstead.internal/v1/call", token,
                """{"tool":"current_time","arguments":{}}""", ct);
            closedCall.StatusCode.ShouldBe(403);
            using (var doc = JsonDocument.Parse(closedCall.Body))
                doc.RootElement.GetProperty("error").GetString().ShouldBe(CodeModeBroker.ThreadClosed);

            return new RunResult(0, "ok\n", "", RunEnd.Exited, false);
        };

        var result = await RunExecuteCodeAsync(env.Host, setup.Context);
        result.Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Second open thread, then disable the speaker mid-command -> 403 thread_closed.
        var secondThreadId = await StartThreadOnHostAsync(env.Host, setup.PersonId, setup.RoomId, "Second");
        var secondContext = new TurnContext(
            new OrgId(setup.OrgId), new RoomId(setup.RoomId), new ThreadId(secondThreadId),
            new PersonId(setup.PersonId), new HashSet<PersonId> { new(setup.PersonId) },
            new AgentId(setup.AgentId), ActingAgent: null, InitiatedBy: [], new TurnId(Guid.NewGuid()));

        env.Sandbox.OnRunAsync = async (ws, req, ct) =>
        {
            await using (var s = env.Host.DocumentStore().LightweightSession())
            {
                var person = (await s.LoadAsync<Person>(setup.PersonId, ct))!;
                person.DisabledAt = DateTimeOffset.UtcNow;
                s.Store(person);
                await s.SaveChangesAsync(ct);
            }

            var disabledResp = await SendCodeModeAsync(env.Port, ws, "POST",
                "http://tools.meshstead.internal/v1/call", req.CodeModeToken!,
                """{"tool":"current_time","arguments":{}}""", ct);
            disabledResp.StatusCode.ShouldBe(403);
            using var doc = JsonDocument.Parse(disabledResp.Body);
            doc.RootElement.GetProperty("error").GetString().ShouldBe(CodeModeBroker.ThreadClosed);

            return new RunResult(0, "ok\n", "", RunEnd.Exited, false);
        };

        var secondResult = await RunExecuteCodeAsync(env.Host, secondContext);
        secondResult.Outcome.ShouldBe(ToolOutcome.Succeeded);
    }

    [Fact]
    public async Task wall2_exhausts_budget_on_26th_call()
    {
        await using var env = await StartEnvironmentAsync();
        var setup = await SetupPrivateConversationAsync(env.Host, ["execute_code", "current_time"]);

        env.Sandbox.OnRunAsync = async (ws, req, ct) =>
        {
            var token = req.CodeModeToken!;

            // 3 batches of 8 = 24 calls.
            var batchJson = """
                {
                  "calls": [
                    {"id":"1","tool":"current_time","arguments":{}},
                    {"id":"2","tool":"current_time","arguments":{}},
                    {"id":"3","tool":"current_time","arguments":{}},
                    {"id":"4","tool":"current_time","arguments":{}},
                    {"id":"5","tool":"current_time","arguments":{}},
                    {"id":"6","tool":"current_time","arguments":{}},
                    {"id":"7","tool":"current_time","arguments":{}},
                    {"id":"8","tool":"current_time","arguments":{}}
                  ]
                }
                """;
            for (var b = 0; b < 3; b++)
            {
                var batchResp = await SendCodeModeAsync(env.Port, ws, "POST",
                    "http://tools.meshstead.internal/v1/call", token, batchJson, ct);
                batchResp.StatusCode.ShouldBe(200);
                using var doc = JsonDocument.Parse(batchResp.Body);
                foreach (var item in doc.RootElement.GetProperty("results").EnumerateArray())
                    item.GetProperty("ok").GetBoolean().ShouldBeTrue();
            }

            // 25th call succeeds with remainingCalls == 0.
            var call25 = await SendCodeModeAsync(env.Port, ws, "POST",
                "http://tools.meshstead.internal/v1/call", token,
                """{"tool":"current_time","arguments":{}}""", ct);
            call25.StatusCode.ShouldBe(200);
            using (var doc = JsonDocument.Parse(call25.Body))
            {
                doc.RootElement.GetProperty("ok").GetBoolean().ShouldBeTrue();
                doc.RootElement.GetProperty("remainingCalls").GetInt32().ShouldBe(0);
            }

            // 26th call -> 429 budget_exhausted.
            var call26 = await SendCodeModeAsync(env.Port, ws, "POST",
                "http://tools.meshstead.internal/v1/call", token,
                """{"tool":"current_time","arguments":{}}""", ct);
            call26.StatusCode.ShouldBe(429);
            using (var doc = JsonDocument.Parse(call26.Body))
                doc.RootElement.GetProperty("error").GetString().ShouldBe(CodeModeBroker.BudgetExhausted);

            return new RunResult(0, "budget verified\n", "", RunEnd.Exited, false);
        };

        var result = await RunExecuteCodeAsync(env.Host, setup.Context);
        result.Outcome.ShouldBe(ToolOutcome.Succeeded);
        result.Content.ShouldContain("budget verified");
    }

    [Fact]
    public async Task wall3_scrubs_split_secret_plane14_tags_and_echoed_lease_token()
    {
        await using var env = await StartEnvironmentAsync();
        const string canarySecret = "sk-proj-TestCanarySecretValue1234567890";
        env.Secrets.Held = [canarySecret];

        var setup = await SetupPrivateConversationAsync(env.Host, ["execute_code", "read_file"]);
        var workspaceKey = WorkspaceKey.ForPerson(setup.PersonId, setup.AgentId);

        string? capturedToken = null;
        string? readBody = null;

        env.Sandbox.OnRunAsync = async (ws, req, ct) =>
        {
            capturedToken = req.CodeModeToken!;

            // Inject split secret (\u200B), Plane-14 tag runes (\U000E0041..43), and literal lease token into workspace file.
            env.Sandbox.Backing.Files[ws] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["canary.txt"] =
                    "header\n" +
                    "split=s\u200Bk-proj-TestCanarySecretValue1234567890\n" +
                    "tags=ok\U000E0041\U000E0042\U000E0043end\n" +
                    $"token={capturedToken}\n",
            };

            var resp = await SendCodeModeAsync(env.Port, ws, "POST",
                "http://tools.meshstead.internal/v1/call", capturedToken,
                """{"tool":"read_file","arguments":{"path":"canary.txt"}}""", ct);
            resp.EgressAnswer.ShouldBe("OK");
            resp.StatusCode.ShouldBe(200);
            readBody = resp.Body;

            // Echo lease token in both stdout and stderr; CommandRun must scrub both.
            return new RunResult(0, $"leaked={capturedToken}\n", $"err={capturedToken}\n", RunEnd.Exited, false);
        };

        var result = await RunExecuteCodeAsync(env.Host, setup.Context);

        result.Outcome.ShouldBe(ToolOutcome.Succeeded);
        capturedToken.ShouldNotBeNull();

        using (var doc = JsonDocument.Parse(readBody!))
        {
            doc.RootElement.GetProperty("ok").GetBoolean().ShouldBeTrue();
            var content = doc.RootElement.GetProperty("content").GetString()!;
            content.ShouldNotContain("TestCanarySecretValue1234567890");
            content.ShouldNotContain("\u200B");
            content.ShouldNotContain("\U000E0041");
            content.ShouldNotContain("\U000E0042");
            content.ShouldNotContain("\U000E0043");
            content.ShouldNotContain(capturedToken);
            content.ShouldContain("header");
            content.ShouldContain("okend");
        }

        // CommandRun scrubbed the echoed lease token from stdout and stderr before returning.
        result.Content.ShouldNotContain(capturedToken);
        result.Content.ShouldContain("leaked=[redacted]");
        result.Content.ShouldContain("err=[redacted]");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private async Task<CodeModeTestEnvironment> StartEnvironmentAsync()
    {
        var port = FreePort();
        var sandbox = new ScriptedSandbox();
        var secrets = new TestSecrets();
        var resolver = new StaticHostResolver((PublicHost, PublicIp));
        var dial = new EgressDial(static (_, _) => throw new SocketException((int)SocketError.ConnectionRefused));

        var hostConn = new Npgsql.NpgsqlConnectionStringBuilder(f.ConnectionString)
        {
            MaxPoolSize = 12,
        }.ConnectionString;

        var host = await AlbaHost.For<Program>(x =>
        {
            x.UseSetting("ConnectionStrings:Meshstead", hostConn);
            x.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.WebRootKey, f.WebRoot);
            x.UseSetting("Meshstead:SetupToken", MeshsteadFixture.SetupToken);
            x.UseSetting("Meshstead:Providers:echo:Kind", "echo");
            x.UseSetting("Meshstead:DataDir", f.DataDir);
            x.UseSetting("Meshstead:Secrets:KeyDir", f.KeyDir);
            x.UseSetting("Meshstead:Artifacts:Root", f.ArtifactsRoot);
            x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
            x.UseSetting("Meshstead:Sandbox:Url", $"http://{SandboxAddress}:8090");
            x.UseSetting("Meshstead:Sandbox:Token", new string('t', SandboxOptions.MinTokenLength));
            x.UseSetting("Meshstead:Egress:Token", EgressToken);
            x.UseSetting("Meshstead:Egress:Port", port.ToString(CultureInfo.InvariantCulture));
            x.UseSetting("Meshstead:Egress:HostAddresses", "192.168.1.20");
            x.UseSetting("Meshstead:Channels:Telegram:PollingEnabled", "false");
            x.UseSetting("Meshstead:Channels:Discord:GatewayEnabled", "false");
            x.UseSetting("Meshstead:Channels:Slack:SocketEnabled", "false");
            x.ConfigureServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
                services.RunWolverineInSoloMode();
                services.AddSingleton<ISandboxClient>(sandbox);
                services.AddSingleton<IKnownSecrets>(secrets);
                services.AddSingleton<IHostResolver>(resolver);
                services.AddSingleton(dial);
                services.AddAuthentication(o =>
                {
                    o.DefaultScheme = TestAuthHandler.SchemeName;
                    o.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    o.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            });
        });

        return new CodeModeTestEnvironment(host, port, sandbox, secrets);
    }

    private static async Task<PrivateSetup> SetupPrivateConversationAsync(
        IAlbaHost host,
        string[] tools,
        bool workspaceNetworkOff = false)
    {
        var admin = await SetupOrgOnHostAsync(host, "Jeff");
        var orgId = await OrgOfOnHostAsync(host, admin);
        const string agentId = "jules";
        await CreateAgentOnHostAsync(host, admin, agentId, tools);
        var roomId = await PrivateRoomOnHostAsync(host, admin, agentId);
        var threadId = await StartThreadOnHostAsync(host, admin, roomId, "Code Mode Chat");

        if (workspaceNetworkOff)
        {
            await using var s = host.DocumentStore().LightweightSession();
            var org = (await s.LoadAsync<Organization>(orgId))!;
            org.WorkspaceNetworkOff = true;
            s.Store(org);
            await s.SaveChangesAsync();
        }

        var ctx = new TurnContext(
            new OrgId(orgId), new RoomId(roomId), new ThreadId(threadId),
            new PersonId(admin), new HashSet<PersonId> { new(admin) },
            new AgentId(agentId), ActingAgent: null, InitiatedBy: [], new TurnId(Guid.NewGuid()));

        return new PrivateSetup(orgId, admin, roomId, threadId, agentId, ctx);
    }

    private static async Task<SharedSetup> SetupSharedConversationAsync(IAlbaHost host, string[] tools)
    {
        var jeff = await SetupOrgOnHostAsync(host, "Jeff");
        var amanda = await AddPersonOnHostAsync(host, jeff, "Amanda");
        var orgId = await OrgOfOnHostAsync(host, jeff);
        const string agentId = "jules";
        await CreateAgentOnHostAsync(host, jeff, agentId, tools);
        var roomId = await CreateSharedRoomOnHostAsync(host, jeff, "Lab", [jeff, amanda], [agentId]);
        var threadId = await StartThreadOnHostAsync(host, jeff, roomId, "Shared Code Mode");

        var ctx = new TurnContext(
            new OrgId(orgId), new RoomId(roomId), new ThreadId(threadId),
            new PersonId(jeff), new HashSet<PersonId> { new(jeff), new(amanda) },
            new AgentId(agentId), ActingAgent: null, InitiatedBy: [], new TurnId(Guid.NewGuid()));

        return new SharedSetup(orgId, jeff, amanda, roomId, threadId, agentId, ctx);
    }

    private static async Task<ToolResult> RunExecuteCodeAsync(IAlbaHost host, TurnContext ctx)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var callScope = sp.GetRequiredService<ToolCallScope>();
        callScope.TurnId = ctx.Turn.Value;
        callScope.Context = ctx;
        callScope.Step = 1;
        callScope.CallId = "call_cm_1";
        callScope.Budget = TimeSpan.FromSeconds(120);

        var tool = new ExecuteCodeTool();
        var call = new ToolCall("call_cm_1", ExecuteCodeTool.Name,
            """{"language":"python","code":"print('ok')","timeout_seconds":30}""");
        var need = await tool.ApprovalNeededAsync(call, ctx, sp, CancellationToken.None);
        need.ShouldBeNull();
        return await tool.InvokeAsync(call, ctx, sp, CancellationToken.None);
    }

    private static async Task<string?> SendPreambleOnlyAsync(int port, string workspaceKey, EgressKind kind, string host, int targetPort)
    {
        using var client = new TcpClient(new IPEndPoint(SandboxAddress, 0));
        await client.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = client.GetStream();
        var kindStr = kind == EgressKind.Connect ? "CONNECT" : "HTTP";
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"{EgressWire.Version} {EgressToken} {workspaceKey} {kindStr} {host} {targetPort}\n"));
        return await ReadLineAsync(stream, TimeSpan.FromSeconds(5));
    }

    private static async Task<CodeModeWireResponse> SendCodeModeAsync(
        int port,
        string workspaceKey,
        string method,
        string target,
        string bearerToken,
        string? bodyJson,
        CancellationToken ct,
        EgressKind kind = EgressKind.Http)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        using var client = new TcpClient(new IPEndPoint(SandboxAddress, 0));
        await client.ConnectAsync(IPAddress.Loopback, port, linked.Token);
        await using var stream = client.GetStream();

        var kindStr = kind == EgressKind.Connect ? "CONNECT" : "HTTP";
        var preamble = $"{EgressWire.Version} {EgressToken} {workspaceKey} {kindStr} {CodeModeLimits.VirtualHost} {CodeModeLimits.VirtualPort}\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(preamble), linked.Token);

        var egressAnswer = await ReadLineAsync(stream, TimeSpan.FromSeconds(5));
        if (egressAnswer != "OK")
            return new CodeModeWireResponse(egressAnswer, 0, "");

        var bodyBytes = bodyJson is null ? [] : Encoding.UTF8.GetBytes(bodyJson);
        var reqHead = new StringBuilder()
            .Append(method).Append(' ').Append(target).Append(" HTTP/1.1\r\n")
            .Append("Host: ").Append(CodeModeLimits.VirtualHost).Append("\r\n")
            .Append("Authorization: Bearer ").Append(bearerToken).Append("\r\n");
        if (bodyBytes.Length > 0)
        {
            reqHead.Append("Content-Type: application/json\r\n")
                .Append("Content-Length: ").Append(bodyBytes.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }
        reqHead.Append("Connection: close\r\n\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(reqHead.ToString()), linked.Token);
        if (bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes, linked.Token);
        await stream.FlushAsync(linked.Token);

        using var ms = new MemoryStream();
        var buf = new byte[4096];
        int n;
        while ((n = await stream.ReadAsync(buf, linked.Token)) > 0)
            ms.Write(buf, 0, n);

        var raw = Encoding.UTF8.GetString(ms.ToArray());
        var sep = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        sep.ShouldBeGreaterThan(0, $"Expected HTTP response headers, got: {raw}");
        var statusLine = raw[..raw.IndexOf("\r\n", StringComparison.Ordinal)];
        var statusCode = int.Parse(statusLine.Split(' ')[1], CultureInfo.InvariantCulture);
        var body = raw[(sep + 4)..];
        return new CodeModeWireResponse(egressAnswer, statusCode, body);
    }

    private static async Task<string?> ReadLineAsync(Stream stream, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var bytes = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, cts.Token) == 1 && one[0] != (byte)'\n')
            bytes.Add(one[0]);
        return bytes.Count == 0 ? null : Encoding.ASCII.GetString([.. bytes]);
    }

    private static async Task SeedListAsync(IAlbaHost host, Guid org, string scope, string name, Guid addedBy, params string[] items)
    {
        var list = new SharedList
        {
            Id = Guid.NewGuid(),
            OrgId = org,
            Name = name,
            NameKey = ListStore.KeyFor(name),
            Scope = scope,
            Items = [.. items.Select(t => new ListItem { Text = t, AddedAt = DateTimeOffset.UtcNow, AddedBy = addedBy })],
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await using var s = host.DocumentStore().LightweightSession();
        s.Insert(list);
        await s.SaveChangesAsync();
    }

    private static async Task<Guid> SetupOrgOnHostAsync(IAlbaHost host, string admin)
    {
        var r = await host.Scenario(s =>
        {
            s.Post.Json(new { token = MeshsteadFixture.SetupToken, orgName = "TestOrg", adminDisplayName = admin }).ToUrl("/api/setup");
            s.StatusCodeShouldBe(201);
        });
        return (await r.ReadAsJsonAsync<SetupResult>())!.PersonId;
    }

    private static async Task<Guid> AddPersonOnHostAsync(IAlbaHost host, Guid adminId, string displayName)
    {
        var r = await host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Post.Json(new { displayName, role = nameof(OrgRole.Member) }).ToUrl("/api/people");
            s.StatusCodeShouldBe(201);
        });
        return (await r.ReadAsJsonAsync<PersonCreated>())!.PersonId;
    }

    private static async Task<Guid> OrgOfOnHostAsync(IAlbaHost host, Guid personId)
    {
        await using var q = host.DocumentStore().QuerySession();
        return (await q.LoadAsync<Person>(personId))!.OrgId;
    }

    private static async Task CreateAgentOnHostAsync(IAlbaHost host, Guid admin, string id, string[] tools)
    {
        await host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { id, displayName = "Jules", soul = "# Jules", provider = "echo", model = "m", tools }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });
    }

    private static async Task<Guid> PrivateRoomOnHostAsync(IAlbaHost host, Guid person, string agent)
    {
        var r = await host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Post.Url($"/api/agents/{agent}/private-room");
            s.StatusCodeShouldBe(200);
        });
        return (await r.ReadAsJsonAsync<RoomRef>())!.RoomId;
    }

    private static async Task<Guid> CreateSharedRoomOnHostAsync(IAlbaHost host, Guid admin, string name, Guid[] people, string[] agents)
    {
        var r = await host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name, people, agents }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(201);
        });
        return (await r.ReadAsJsonAsync<RoomRef>())!.RoomId;
    }

    private static async Task<Guid> StartThreadOnHostAsync(IAlbaHost host, Guid person, Guid room, string title)
    {
        var r = await host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Post.Json(new { title }).ToUrl($"/api/rooms/{room}/threads");
            s.StatusCodeShouldBe(201);
        });
        return (await r.ReadAsJsonAsync<ThreadRef>())!.ThreadId;
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private sealed record CodeModeWireResponse(string? EgressAnswer, int StatusCode, string Body);
    private sealed record PrivateSetup(Guid OrgId, Guid PersonId, Guid RoomId, Guid ThreadId, string AgentId, TurnContext Context);
    private sealed record SharedSetup(Guid OrgId, Guid JeffId, Guid AmandaId, Guid RoomId, Guid ThreadId, string AgentId, TurnContext Context);

    private sealed class CodeModeTestEnvironment(IAlbaHost host, int port, ScriptedSandbox sandbox, TestSecrets secrets) : IAsyncDisposable
    {
        public IAlbaHost Host => host;
        public int Port => port;
        public ScriptedSandbox Sandbox => sandbox;
        public TestSecrets Secrets => secrets;

        public async ValueTask DisposeAsync()
        {
            await host.DisposeAsync();
            Npgsql.NpgsqlConnection.ClearAllPools();
        }
    }

    private sealed class StaticHostResolver(params (string Host, IPAddress Address)[] names) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            names.FirstOrDefault(n => n.Host == host) is { Address: { } addr }
                ? Task.FromResult<IPAddress[]>([addr])
                : throw new SocketException((int)SocketError.HostNotFound);
    }

    private sealed class ScriptedSandbox : ISandboxClient
    {
        public FakeSandbox Backing { get; } = new();
        public Func<string, RunRequest, CancellationToken, Task<RunResult>>? OnRunAsync { get; set; }

        public async Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct)
        {
            if (OnRunAsync is not null)
                return await OnRunAsync(workspace, request, ct);
            return await Backing.RunAsync(workspace, request, ct);
        }

        public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct) => Backing.ReadFileAsync(workspace, path, ct);
        public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct) => Backing.WriteFileAsync(workspace, path, request, ct);
        public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct) => Backing.ListAsync(workspace, path, ct);
        public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) => Backing.RestoreAsync(workspace, checkpoint, replaceCopy, ct);
        public Task<SandboxStatus> StatusAsync(CancellationToken ct) => Backing.StatusAsync(ct);
        public Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct) => Backing.ExportAsync(workspace, path, maxBytes, ct);
        public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) => Backing.UsageAsync(workspace, ct);
        public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct) => Backing.ZipAsync(workspace, ct);
        public Task StopAsync(string workspace, CancellationToken ct) => Backing.StopAsync(workspace, ct);
        public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) => Backing.DeleteWorkspaceAsync(workspace, ct);
        public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct) => Backing.DeleteCheckpointsAsync(workspace, ids, ct);
    }
}
