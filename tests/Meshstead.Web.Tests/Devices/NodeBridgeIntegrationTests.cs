using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Node;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Tools.Devices;
using Meshstead.Tools.Mcp;
using Meshstead.Turns;
using Meshstead.Web.Devices;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Devices;

/// <summary>
/// End-to-end Podman Testcontainers integration suite exercising real WebSocket
/// <see cref="SignalRNodeClient"/> &lt;-&gt; <see cref="NodeHub"/>, Settings-initiated pairing,
/// standalone <c>NodeDevice</c> auth isolation, Wall-1 private-room/subagent gates, live file tools,
/// local <c>Ask</c> approval with budget pause, deactivation revocation, and org kill-switch teardown.
/// </summary>
[Collection("meshstead")]
public sealed class NodeBridgeIntegrationTests(MeshsteadFixture f) : IAsyncLifetime
{
    private string _tempRoot = "";
    private string _fakeHome = "";
    private string _projectDir = "";
    private string _configDir = "";

    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        _tempRoot = Path.Combine(Path.GetTempPath(), "meshstead-node-it-" + Guid.NewGuid().ToString("N")[..8]);
        _fakeHome = Path.Combine(_tempRoot, "home");
        _projectDir = Path.Combine(_fakeHome, "src", "demo");
        _configDir = Path.Combine(_fakeHome, ".config", "meshstead-node");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_configDir);
    }

    public ValueTask DisposeAsync()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
        return ValueTask.CompletedTask;
    }

    private NodeWebSocketConnector TestServerWebSocketConnector() =>
        (uri, token, ct) =>
        {
            var wsClient = f.Host.Server.CreateWebSocketClient();
            wsClient.ConfigureRequest = req => req.Headers.Authorization = "Bearer " + token;
            return wsClient.ConnectAsync(uri, ct);
        };

    private async Task<NodePairExchangeResponse> PairDeviceAsync(Guid ownerId, string name = "Dev Laptop")
    {
        var pairCodeRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(ownerId);
            s.Post.Json(new CreatePairCodeRequest(name)).ToUrl("/api/me/devices/pair-codes");
            s.StatusCodeShouldBe(200);
        });
        var created = pairCodeRes.ReadAsJson<PairCodeCreatedView>();
        created.ShouldNotBeNull();
        created.Code.ShouldStartWith("MSN-");
        created.Command.ShouldContain("--code " + created.Code);

        var clientIp = TestAddresses.Next();
        var exchangeRes = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new NodePairExchangeRequest(created.Code, name, "Linux", "Arm64", "0.1.0-test"))
                .ToUrl("/api/node/pair/exchange");
            s.StatusCodeShouldBe(200);
        });
        var exchanged = exchangeRes.ReadAsJson<NodePairExchangeResponse>();
        exchanged.ShouldNotBeNull();
        exchanged.Token.ShouldStartWith("msn_");

        // Single-use code cannot be replayed.
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new NodePairExchangeRequest(created.Code, name))
                .ToUrl("/api/node/pair/exchange");
            s.StatusCodeShouldBe(401);
        });

        return exchanged;
    }

    [Fact]
    public async Task auth_scheme_isolation_refuses_msn_on_api_routes_and_refuses_query_tokens_and_msk_on_node_hub()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var paired = await PairDeviceAsync(member, "Isolated Laptop");

        // 1. Bearer msn_... MUST NOT authenticate against standard Audience.Member routes.
        var apiCtx = await f.Host.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = "/api/me/devices";
            c.Connection.RemoteIpAddress = TestAddresses.Next();
            c.Request.Headers.Authorization = "Bearer " + paired.Token;
        });
        apiCtx.Response.StatusCode.ShouldBe(401);

        // 2. ?access_token=msn_... query string MUST be refused on /hubs/node.
        var queryCtx = await f.Host.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = "/hubs/node";
            c.Request.QueryString = new QueryString("?access_token=" + Uri.EscapeDataString(paired.Token));
            c.Connection.RemoteIpAddress = TestAddresses.Next();
        });
        queryCtx.Response.StatusCode.ShouldBe(401);

        // 3. Personal API key (Bearer msk_...) MUST be refused on /hubs/node.
        var keyRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new { name = "test-key", allowAdmin = false }).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(201);
        });
        var keyJson = JsonDocument.Parse(keyRes.ReadAsText()).RootElement.GetProperty("key").GetString()!;
        var mskCtx = await f.Host.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = "/hubs/node";
            c.Connection.RemoteIpAddress = TestAddresses.Next();
            c.Request.Headers.Authorization = "Bearer " + keyJson;
        });
        mskCtx.Response.StatusCode.ShouldBe(401);
    }

    [Fact]
    public async Task real_websocket_node_client_serves_file_tools_in_private_room_and_blocks_shared_rooms_and_subagents()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var other = (await f.AddPersonAsync(admin, "Other")).PersonId;
        await f.CreateAgentAsync(admin);

        var privateRoomId = await f.PrivateRoomAsync(member);
        var sharedRoomId = await f.CreateSharedRoomAsync(member, "Team Room", [other], ["jules"]);

        var paired = await PairDeviceAsync(member, "Workstation");

        var readmePath = Path.Combine(_projectDir, "hello.txt");
        await File.WriteAllTextAsync(readmePath, "alpha\nbeta\ngamma\n");

        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Files = NodeFilesPosture.AllowInRoots,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);

        var approvals = new LocalApprovalQueue();
        var executor = new NodeFileToolExecutor(policy, approvals, paired.DeviceName, paired.Token);
        var creds = new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), paired.HubPath, paired.DeviceId, paired.DeviceName, paired.Token, paired.TokenPrefix, DateTimeOffset.UtcNow);
        var client = new SignalRNodeClient(creds, policy, executor, TestServerWebSocketConnector());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runTask = Task.Run(() => client.RunOnceAsync(cts.Token, connected));
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Wait briefly for Hello to be processed by NodeHub.
        await WaitUntilAsync(async () =>
        {
            var res = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
            var body = res.ReadAsJson<MyDevicesResponse>();
            return body?.Devices.Any(d => d.Id == paired.DeviceId && d.Online && d.FilesPosture == "AllowInRoots") == true;
        });

        // Build real private-room TurnContext and invoke device tools directly through DI scope.
        Guid orgId;
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
            orgId = (await q.LoadAsync<Person>(member))!.OrgId;

        var privateCtx = new TurnContext(
            new OrgId(orgId),
            new RoomId(privateRoomId),
            new ThreadId(Guid.NewGuid()),
            new PersonId(member),
            new HashSet<PersonId> { new(member) },
            new AgentId("jules"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(member))],
            Turn: new TurnId(Guid.NewGuid()));

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var callScope = sp.GetRequiredService<ToolCallScope>();
            callScope.TurnId = privateCtx.Turn.Value;
            callScope.CallId = "c1";
            callScope.Budget = TimeSpan.FromSeconds(30);

            var readTool = new DeviceReadFileTool();
            var readCall = new ToolCall("c1", DeviceReadFileTool.Name, $$"""{"path":"{{readmePath.Replace("\\", "\\\\")}}"}""");
            (await readTool.ApprovalNeededAsync(readCall, privateCtx, sp, cts.Token)).ShouldBeNull();
            var readResult = await readTool.InvokeAsync(readCall, privateCtx, sp, cts.Token);
            readResult.Outcome.ShouldBe(ToolOutcome.Succeeded);
            readResult.Content.ShouldContain("beta");

            var editTool = new DeviceEditFileTool();
            var editCall = new ToolCall("c2", DeviceEditFileTool.Name, $$"""{"path":"{{readmePath.Replace("\\", "\\\\")}}","old_text":"beta","new_text":"BETA"}""");
            var editResult = await editTool.InvokeAsync(editCall, privateCtx, sp, cts.Token);
            editResult.Outcome.ShouldBe(ToolOutcome.Succeeded);
            (await File.ReadAllTextAsync(readmePath)).ShouldContain("BETA");

            // Wall-1: shared room MUST be refused.
            var sharedCtx = privateCtx with
            {
                Room = new RoomId(sharedRoomId),
                Audience = new HashSet<PersonId> { new(member), new(other) },
            };
            var sharedNeed = await readTool.ApprovalNeededAsync(readCall, sharedCtx, sp, cts.Token);
            sharedNeed.ShouldNotBeNull();
            sharedNeed.Failure.ShouldNotBeNull();

            // Wall-1: interactive subagent MUST be refused even in private room (Layer 2 tool + Layer 3 bridge).
            callScope.DelegationDepth = 1;
            callScope.ParentSubagentRunId = Guid.NewGuid();
            var subagentNeed = await readTool.ApprovalNeededAsync(readCall, privateCtx, sp, cts.Token);
            subagentNeed.ShouldNotBeNull();
            subagentNeed.Failure.ShouldNotBeNull();

            var bridge = sp.GetRequiredService<INodeBridge>();
            var layer3Subagent = await bridge.InvokeAsync(
                new NodeBridgeCallRequest(paired.DeviceId, privateCtx, "layer3-sub", DeviceReadFileTool.Name, readCall.ArgumentsJson, "jules", 30, callScope.ParentSubagentRunId, callScope.DelegationDepth),
                null,
                cts.Token);
            layer3Subagent.Ok.ShouldBeFalse();
            layer3Subagent.ErrorCode.ShouldBe("NotEligibleTurn");

            callScope.DelegationDepth = 0;
            callScope.ParentSubagentRunId = null;

            // Wall-3: redacted-secret clobber guard on device_write_file / device_edit_file.
            var writeTool = new DeviceWriteFileTool();
            var maskedWrite = new ToolCall("c3", DeviceWriteFileTool.Name, $$"""{"path":"{{readmePath.Replace("\\", "\\\\")}}","content":"KEY=[removed: a key]"}""");
            var maskedNeed = await writeTool.ApprovalNeededAsync(maskedWrite, privateCtx, sp, cts.Token);
            maskedNeed.ShouldNotBeNull();
            maskedNeed.Failure.ShouldBe(WriteFileTool.MaskedContent);
        }

        // Another user cannot rename or revoke member's device (404).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(other);
            s.Patch.Json(new RenameDeviceRequest("Stolen")).ToUrl($"/api/me/devices/{paired.DeviceId}");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(other);
            s.Delete.Url($"/api/me/devices/{paired.DeviceId}");
            s.StatusCodeShouldBe(404);
        });

        // Owner can rename.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Patch.Json(new RenameDeviceRequest("Renamed Laptop")).ToUrl($"/api/me/devices/{paired.DeviceId}");
            s.StatusCodeShouldBe(200);
        });

        // Revoking immediately aborts the live WebSocket!
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Delete.Url($"/api/me/devices/{paired.DeviceId}");
            s.StatusCodeShouldBe(204);
        });

        await runTask.WaitAsync(TimeSpan.FromSeconds(10));
        client.IsConnected.ShouldBeFalse();
    }

    [Fact]
    public async Task deactivate_person_and_org_killswitch_immediately_cut_live_node_sockets()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;

        // Test 1: DeactivatePerson revokes devices and aborts live WebSocket.
        var memberDevice = await PairDeviceAsync(member, "Member Laptop");
        var policy = NodePolicy.Create(new NodePolicyConfig { Files = NodeFilesPosture.Ask }, _fakeHome, _configDir);
        var memberClient = new SignalRNodeClient(
            new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), memberDevice.HubPath, memberDevice.DeviceId, memberDevice.DeviceName, memberDevice.Token, memberDevice.TokenPrefix, DateTimeOffset.UtcNow),
            policy,
            new NodeFileToolExecutor(policy, new LocalApprovalQueue(), memberDevice.DeviceName),
            TestServerWebSocketConnector());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var memberConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var memberRun = Task.Run(() => memberClient.RunOnceAsync(cts.Token, memberConnected));
        await memberConnected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url($"/api/admin/people/{member}/deactivate");
            s.StatusCodeShouldBe(204);
        });
        await memberRun.WaitAsync(TimeSpan.FromSeconds(10));
        memberClient.IsConnected.ShouldBeFalse();

        // Test 2: Admin org kill-switch aborts active sockets and blocks new pair codes.
        var adminDevice = await PairDeviceAsync(admin, "Admin Laptop");
        var adminClient = new SignalRNodeClient(
            new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), adminDevice.HubPath, adminDevice.DeviceId, adminDevice.DeviceName, adminDevice.Token, adminDevice.TokenPrefix, DateTimeOffset.UtcNow),
            policy,
            new NodeFileToolExecutor(policy, new LocalApprovalQueue(), adminDevice.DeviceName),
            TestServerWebSocketConnector());

        var adminConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adminRun = Task.Run(() => adminClient.RunOnceAsync(cts.Token, adminConnected));
        await adminConnected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PersonalDevicesSettingRequest(false)).ToUrl("/api/admin/personal-devices");
            s.StatusCodeShouldBe(200);
        });

        await adminRun.WaitAsync(TimeSpan.FromSeconds(10));
        adminClient.IsConnected.ShouldBeFalse();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new CreatePairCodeRequest("Blocked")).ToUrl("/api/me/devices/pair-codes");
            s.StatusCodeShouldBe(403);
        });

        await using var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var audits = await q.Query<OrgAudit>().Where(a => a.Kind == OrgAuditKind.PersonalDevicesToggled).ToListAsync();
        audits.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task device_exec_role_split_allow_triggers_server_danger_card_and_ask_uses_banner_and_cancel()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var other = (await f.AddPersonAsync(admin, "Other")).PersonId;
        await f.CreateAgentAsync(admin);

        var privateRoomId = await f.PrivateRoomAsync(member);
        var paired = await PairDeviceAsync(member, "Exec Laptop");

        Guid orgId;
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
            orgId = (await q.LoadAsync<Person>(member))!.OrgId;

        var threadId = Guid.NewGuid();
        var privateCtx = new TurnContext(
            new OrgId(orgId),
            new RoomId(privateRoomId),
            new ThreadId(threadId),
            new PersonId(member),
            new HashSet<PersonId> { new(member) },
            new AgentId("jules"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(member))],
            Turn: new TurnId(Guid.NewGuid()));

        // ---- Case 1: shell: Allow ----
        var allowPolicy = NodePolicy.Create(new NodePolicyConfig
        {
            Files = NodeFilesPosture.AllowInRoots,
            Shell = NodeShellPosture.Allow,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);
        var allowClient = new SignalRNodeClient(
            new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), paired.HubPath, paired.DeviceId, paired.DeviceName, paired.Token, paired.TokenPrefix, DateTimeOffset.UtcNow),
            allowPolicy,
            new NodeFileToolExecutor(allowPolicy, new LocalApprovalQueue(), paired.DeviceName, paired.Token),
            TestServerWebSocketConnector());

        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runTask = Task.Run(() => allowClient.RunOnceAsync(cts.Token, connected));
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(async () =>
            {
                var res = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
                return res.ReadAsJson<MyDevicesResponse>()?.Devices.Any(d => d.Id == paired.DeviceId && d.Online && d.ShellPosture == "Allow") == true;
            });

            await using var scope = f.Host.Services.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var callScope = sp.GetRequiredService<ToolCallScope>();
            callScope.TurnId = privateCtx.Turn.Value;
            callScope.CallId = "e1";
            callScope.Budget = TimeSpan.FromSeconds(60);

            var execTool = new DeviceExecTool();

            // Safe command under shell: Allow -> no server card, runs end-to-end!
            var safeCall = new ToolCall("e1", DeviceExecTool.Name, $$"""{"command":"echo phase2-ok","working_directory":"{{_projectDir.Replace("\\", "\\\\")}}"}""");
            (await execTool.ApprovalNeededAsync(safeCall, privateCtx, sp, cts.Token)).ShouldBeNull();
            var safeRes = await execTool.InvokeAsync(safeCall, privateCtx, sp, cts.Token);
            safeRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
            safeRes.Content.ShouldContain("Exit code: 0");
            safeRes.Content.ShouldContain("phase2-ok");

            // Dangerous command under shell: Allow -> triggers standard server Approval Card with YoloHardlineKeys preserved!
            var dangerCall = new ToolCall("e2", DeviceExecTool.Name, """{"command":"git push --force origin main"}""");
            var dangerNeed = await execTool.ApprovalNeededAsync(dangerCall, privateCtx, sp, cts.Token);
            dangerNeed.ShouldNotBeNull();
            dangerNeed.Failure.ShouldBeNull();
            dangerNeed.TurnKey.ShouldBe("danger:force-push");
            ApprovalAuthority.YoloHardlineKeys.ShouldContain(dangerNeed.TurnKey!);

            // Passing "secrets" property is strictly refused.
            var secretsCall = new ToolCall("e3", DeviceExecTool.Name, """{"command":"echo hi","secrets":["MY_SECRET"]}""");
            var secretsNeed = await execTool.ApprovalNeededAsync(secretsCall, privateCtx, sp, cts.Token);
            secretsNeed.ShouldNotBeNull();
            secretsNeed.Failure.ShouldNotBeNull();

            // Pause / Resume toggle: non-owner gets 404, owner pauses and blocks tool calls until resumed.
            await f.Host.Scenario(s =>
            {
                s.AsPerson(other);
                s.Put.Json(new SetDevicePausedRequest(true)).ToUrl($"/api/me/devices/{paired.DeviceId}/paused");
                s.StatusCodeShouldBe(404);
            });
            await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Put.Json(new SetDevicePausedRequest(true)).ToUrl($"/api/me/devices/{paired.DeviceId}/paused");
                s.StatusCodeShouldBe(200);
            });
            var pausedNeed = await execTool.ApprovalNeededAsync(safeCall, privateCtx, sp, cts.Token);
            pausedNeed.ShouldNotBeNull();
            pausedNeed.Failure!.ShouldContain("paused");

            await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Put.Json(new SetDevicePausedRequest(false)).ToUrl($"/api/me/devices/{paired.DeviceId}/paused");
                s.StatusCodeShouldBe(200);
            });

            // Cancel in-flight process group via POST /api/me/devices/{id}/calls/cancel.
            if (!OperatingSystem.IsWindows())
            {
                var pidFile = Path.Combine(_projectDir, "it-grandchild.pid");
                callScope.CallId = "e-kill";
                var killCallKey = $"{privateCtx.Turn.Value:N}:e-kill";
                var longCall = new ToolCall("e-kill", DeviceExecTool.Name, $$"""{"command":"sleep 60 & echo $! > \"{{pidFile}}\"; wait","working_directory":"{{_projectDir.Replace("\\", "\\\\")}}"}""");
                var invokeTask = execTool.InvokeAsync(longCall, privateCtx, sp, cts.Token);

                await WaitUntilAsync(() => Task.FromResult(File.Exists(pidFile) && !string.IsNullOrWhiteSpace(File.ReadAllText(pidFile))));
                var grandchildPid = int.Parse(File.ReadAllText(pidFile).Trim());

                // Non-owner cannot cancel (404).
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(other);
                    s.Post.Json(new CancelNodeCallRequest(killCallKey)).ToUrl($"/api/me/devices/{paired.DeviceId}/calls/cancel");
                    s.StatusCodeShouldBe(404);
                });

                // Owner cancels -> sends NodeCancel over NodeHub and kills process group!
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(member);
                    s.Post.Json(new CancelNodeCallRequest(killCallKey)).ToUrl($"/api/me/devices/{paired.DeviceId}/calls/cancel");
                    s.StatusCodeShouldBe(204);
                });

                var cancelledRes = await invokeTask.WaitAsync(TimeSpan.FromSeconds(10));
                cancelledRes.Outcome.ShouldBe(ToolOutcome.Failed);

                await WaitUntilAsync(() =>
                {
                    try
                    {
                        using var p = System.Diagnostics.Process.GetProcessById(grandchildPid);
                        return Task.FromResult(p.HasExited);
                    }
                    catch
                    {
                        return Task.FromResult(true);
                    }
                });
            }

            await cts.CancelAsync();
            try { await runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }

        // ---- Case 2: shell: Ask -> skips server card, surfaces pending approval banner, cancels cleanly ----
        var askPolicy = NodePolicy.Create(new NodePolicyConfig
        {
            Files = NodeFilesPosture.Ask,
            Shell = NodeShellPosture.Ask,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);
        var askApprovals = new LocalApprovalQueue();
        var askClient = new SignalRNodeClient(
            new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), paired.HubPath, paired.DeviceId, paired.DeviceName, paired.Token, paired.TokenPrefix, DateTimeOffset.UtcNow),
            askPolicy,
            new NodeFileToolExecutor(askPolicy, askApprovals, paired.DeviceName, paired.Token),
            TestServerWebSocketConnector());

        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runTask = Task.Run(() => askClient.RunOnceAsync(cts.Token, connected));
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(async () =>
            {
                var res = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
                return res.ReadAsJson<MyDevicesResponse>()?.Devices.Any(d => d.Id == paired.DeviceId && d.Online && d.ShellPosture == "Ask") == true;
            });

            await using var scope = f.Host.Services.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var callScope = sp.GetRequiredService<ToolCallScope>();
            callScope.TurnId = privateCtx.Turn.Value;
            callScope.CallId = "e-ask";
            callScope.Budget = TimeSpan.FromSeconds(60);

            var execTool = new DeviceExecTool();
            // Even a dangerous command under shell: Ask skips the server approval card (single local prompt)!
            var askCall = new ToolCall("e-ask", DeviceExecTool.Name, $$"""{"command":"git push --force origin main","working_directory":"{{_projectDir.Replace("\\", "\\\\")}}"}""");
            (await execTool.ApprovalNeededAsync(askCall, privateCtx, sp, cts.Token)).ShouldBeNull();

            var askCallKey = $"{privateCtx.Turn.Value:N}:e-ask";
            var invokeTask = execTool.InvokeAsync(askCall, privateCtx, sp, cts.Token);

            // Pending-approvals endpoint surfaces the live banner for the owner's thread.
            await WaitUntilAsync(async () =>
            {
                var res = await f.Host.Scenario(s =>
                {
                    s.AsPerson(member);
                    s.Get.Url($"/api/me/devices/pending-approvals?threadId={threadId}");
                    s.StatusCodeShouldBe(200);
                });
                var list = res.ReadAsJson<List<NodeApprovalBannerView>>();
                return list?.Any(b => b.CallKey == askCallKey && b.DeviceName == paired.DeviceName && b.State == "awaiting_approval") == true;
            });

            // Local approval prompt should include the danger warning forwarded from server.
            askApprovals.ListPending().ShouldContain(p => p.Detail != null && p.Detail.Contains("overwrites history", StringComparison.OrdinalIgnoreCase));

            // Cancel via chat banner Cancel action.
            await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Post.Json(new CancelNodeCallRequest(askCallKey)).ToUrl($"/api/me/devices/{paired.DeviceId}/calls/cancel");
                s.StatusCodeShouldBe(204);
            });

            var resAfterCancel = await invokeTask.WaitAsync(TimeSpan.FromSeconds(10));
            resAfterCancel.Outcome.ShouldBe(ToolOutcome.Failed);

            // Banner clears cleanly.
            var remaining = await f.Host.Scenario(s =>
            {
                s.AsPerson(member);
                s.Get.Url($"/api/me/devices/pending-approvals?threadId={threadId}");
                s.StatusCodeShouldBe(200);
            });
            remaining.ReadAsJson<List<NodeApprovalBannerView>>()!.ShouldBeEmpty();

            await cts.CancelAsync();
            try { await runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    [Fact]
    public async Task mid_command_websocket_drop_within_15s_grace_delivers_buffered_result_without_reexecuting()
    {
        if (OperatingSystem.IsWindows()) return;

        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin);

        var privateRoomId = await f.PrivateRoomAsync(member);
        var paired = await PairDeviceAsync(member, "Reconnect Laptop");

        Guid orgId;
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
            orgId = (await q.LoadAsync<Person>(member))!.OrgId;

        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Shell = NodeShellPosture.Allow,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);

        WebSocket? firstSocket = null;
        var connectCount = 0;
        var connector = new NodeWebSocketConnector(async (uri, token, ct) =>
        {
            var wsClient = f.Host.Server.CreateWebSocketClient();
            wsClient.ConfigureRequest = req => req.Headers.Authorization = "Bearer " + token;
            var ws = await wsClient.ConnectAsync(uri, ct);
            if (Interlocked.Increment(ref connectCount) == 1)
                firstSocket = ws;
            return ws;
        });

        var client = new SignalRNodeClient(
            new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), paired.HubPath, paired.DeviceId, paired.DeviceName, paired.Token, paired.TokenPrefix, DateTimeOffset.UtcNow),
            policy,
            new NodeFileToolExecutor(policy, new LocalApprovalQueue(), paired.DeviceName, paired.Token),
            connector);

        using var daemonCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var daemonTask = Task.Run(() => client.RunForeverAsync(daemonCts.Token));

        await WaitUntilAsync(async () =>
        {
            var res = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
            return res.ReadAsJson<MyDevicesResponse>()?.Devices.Any(d => d.Id == paired.DeviceId && d.Online && d.ShellPosture == "Allow") == true;
        });

        var gateFile = Path.Combine(_projectDir, "release.gate");
        var startedFile = Path.Combine(_projectDir, "started.flag");
        var counterFile = Path.Combine(_projectDir, "run.count");
        var cmd = $"echo x >> \"{counterFile}\"; touch \"{startedFile}\"; while [ ! -f \"{gateFile}\" ]; do sleep 0.05; done; echo buffered-ok";

        var privateCtx = new TurnContext(
            new OrgId(orgId),
            new RoomId(privateRoomId),
            new ThreadId(Guid.NewGuid()),
            new PersonId(member),
            new HashSet<PersonId> { new(member) },
            new AgentId("jules"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(member))],
            Turn: new TurnId(Guid.NewGuid()));

        await using var scope = f.Host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var callScope = sp.GetRequiredService<ToolCallScope>();
        callScope.TurnId = privateCtx.Turn.Value;
        callScope.CallId = "reconn-1";
        callScope.Budget = TimeSpan.FromSeconds(60);

        var execTool = new DeviceExecTool();
        var call = new ToolCall("reconn-1", DeviceExecTool.Name, $$"""{"command":"{{cmd.Replace("\"", "\\\"")}}","working_directory":"{{_projectDir.Replace("\\", "\\\\")}}"}""");
        var invokeTask = execTool.InvokeAsync(call, privateCtx, sp, daemonCts.Token);

        // Wait until the command is actively running on the node, then abort the WebSocket!
        await WaitUntilAsync(() => Task.FromResult(File.Exists(startedFile)));
        firstSocket.ShouldNotBeNull();
        firstSocket!.Abort();

        // Let the command complete while the WebSocket is down, then wait for automatic reconnect (<15s) to flush the buffered result.
        await File.WriteAllTextAsync(gateFile, "go");

        var result = await invokeTask.WaitAsync(TimeSpan.FromSeconds(12));
        result.Outcome.ShouldBe(ToolOutcome.Succeeded, result.Content);
        result.Content.ShouldContain("buffered-ok");
        Volatile.Read(ref connectCount).ShouldBeGreaterThanOrEqualTo(2);

        // Repeating the exact same CallKey replays from the 15-minute NodeCallLedger without re-executing!
        var replay = await execTool.InvokeAsync(call, privateCtx, sp, daemonCts.Token);
        replay.Outcome.ShouldBe(ToolOutcome.Succeeded);
        replay.Content.ShouldContain("buffered-ok");

        var lines = (await File.ReadAllLinesAsync(counterFile)).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        lines.Count.ShouldBe(1, "Mutating device_exec call must execute strictly once across reconnect and CallKey replay.");

        await daemonCts.CancelAsync();
        try { await daemonTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
    }

    [Fact]
    public async Task pause_persists_across_expired_grace_reconnect_and_immediately_cancels_inflight_exec()
    {
        if (OperatingSystem.IsWindows()) return;

        // 1. Unit-level check on NodeConnectionRegistry: pause survives >60s disconnect + grace prune + reconnect.
        var manualClock = new ManualRegistryClock(new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero));
        var standaloneRegistry = new NodeConnectionRegistry(manualClock);
        var devId = Guid.NewGuid();
        var orgIdLocal = Guid.NewGuid();
        var personIdLocal = Guid.NewGuid();
        var deviceDoc = new UserDevice { Id = devId, OrgId = orgIdLocal, PersonId = personIdLocal, Name = "Sleepy Laptop" };

        // Pause while offline, then connect -> remains paused.
        standaloneRegistry.SetPaused(devId, true);
        standaloneRegistry.IsPaused(devId).ShouldBeTrue();
        standaloneRegistry.RegisterConnection(new StubHubContext("conn-1"), deviceDoc);
        standaloneRegistry.GetAvailableDevices(orgIdLocal, personIdLocal).Single().Paused.ShouldBeTrue();

        // Disconnect and advance past the 60s reconnect grace window so DeviceState is pruned.
        standaloneRegistry.OnDisconnected("conn-1");
        manualClock.Advance(TimeSpan.FromSeconds(90));
        standaloneRegistry.GetAvailableDevices(orgIdLocal, personIdLocal).ShouldBeEmpty();
        standaloneRegistry.IsPaused(devId).ShouldBeTrue();

        // Reconnect after >60s -> Paused MUST still be preserved!
        standaloneRegistry.RegisterConnection(new StubHubContext("conn-2"), deviceDoc);
        standaloneRegistry.GetAvailableDevices(orgIdLocal, personIdLocal).Single().Paused.ShouldBeTrue();

        // 2. End-to-end: pausing an active device immediately cancels an in-flight device_exec & kills its grandchild!
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin);

        var privateRoomId = await f.PrivateRoomAsync(member);
        var paired = await PairDeviceAsync(member, "Pause Cancel Laptop");

        Guid orgId;
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
            orgId = (await q.LoadAsync<Person>(member))!.OrgId;

        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Shell = NodeShellPosture.Allow,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);
        var client = new SignalRNodeClient(
            new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), paired.HubPath, paired.DeviceId, paired.DeviceName, paired.Token, paired.TokenPrefix, DateTimeOffset.UtcNow),
            policy,
            new NodeFileToolExecutor(policy, new LocalApprovalQueue(), paired.DeviceName, paired.Token),
            TestServerWebSocketConnector());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runTask = Task.Run(() => client.RunOnceAsync(cts.Token, connected));
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(async () =>
        {
            var res = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
            return res.ReadAsJson<MyDevicesResponse>()?.Devices.Any(d => d.Id == paired.DeviceId && d.Online && d.ShellPosture == "Allow") == true;
        });

        var pidFile = Path.Combine(_projectDir, "pause-grandchild.pid");
        var privateCtx = new TurnContext(
            new OrgId(orgId),
            new RoomId(privateRoomId),
            new ThreadId(Guid.NewGuid()),
            new PersonId(member),
            new HashSet<PersonId> { new(member) },
            new AgentId("jules"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(member))],
            Turn: new TurnId(Guid.NewGuid()));

        await using var scope = f.Host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var callScope = sp.GetRequiredService<ToolCallScope>();
        callScope.TurnId = privateCtx.Turn.Value;
        callScope.CallId = "pause-kill";
        callScope.Budget = TimeSpan.FromSeconds(60);

        var execTool = new DeviceExecTool();
        var call = new ToolCall("pause-kill", DeviceExecTool.Name, $$"""{"command":"sleep 60 & echo $! > \"{{pidFile}}\"; wait","working_directory":"{{_projectDir.Replace("\\", "\\\\")}}"}""");
        var invokeTask = execTool.InvokeAsync(call, privateCtx, sp, cts.Token);

        await WaitUntilAsync(() => Task.FromResult(File.Exists(pidFile) && !string.IsNullOrWhiteSpace(File.ReadAllText(pidFile))));
        var grandchildPid = int.Parse(File.ReadAllText(pidFile).Trim());

        // Pausing immediately cancels the in-flight call & kills the grandchild process group.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new SetDevicePausedRequest(true)).ToUrl($"/api/me/devices/{paired.DeviceId}/paused");
            s.StatusCodeShouldBe(200);
        });

        var pausedRes = await invokeTask.WaitAsync(TimeSpan.FromSeconds(10));
        pausedRes.Outcome.ShouldBe(ToolOutcome.Failed);

        await WaitUntilAsync(() =>
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(grandchildPid);
                return Task.FromResult(p.HasExited);
            }
            catch
            {
                return Task.FromResult(true);
            }
        });

        await cts.CancelAsync();
        try { await runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
    }

    [Fact]
    public async Task device_screenshot_end_to_end_uploads_chunked_png_scoped_to_person_and_refuses_screen_off_and_shared_rooms()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var other = (await f.AddPersonAsync(admin, "Other")).PersonId;
        await f.CreateAgentAsync(admin);
        var privateRoomId = await f.PrivateRoomAsync(member);
        var sharedRoomId = await f.CreateSharedRoomAsync(member, "Shared", [other], ["jules"]);
        var paired = await PairDeviceAsync(member, "Retina Laptop");

        Guid orgId;
        var threadId = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            orgId = (await session.LoadAsync<Person>(member))!.OrgId;
            session.Events.StartStream<ConversationThread>(threadId,
                new ThreadStarted(threadId, privateRoomId, orgId, "Private Screenshot Thread", member));
            await session.SaveChangesAsync();
        }

        var privateCtx = new TurnContext(
            new OrgId(orgId),
            new RoomId(privateRoomId),
            new ThreadId(threadId),
            new PersonId(member),
            new HashSet<PersonId> { new(member) },
            new AgentId("jules"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(member))],
            Turn: new TurnId(turnId));

        var sharedCtx = privateCtx with
        {
            Room = new RoomId(sharedRoomId),
            Audience = new HashSet<PersonId> { new(admin), new(member), new(other) },
        };

        // 1. Default screen: Off refuses both ApprovalNeededAsync and InvokeAsync.
        var offPolicy = NodePolicy.Create(new NodePolicyConfig { Files = NodeFilesPosture.AllowInRoots, AllowInRoots = [_projectDir] }, _fakeHome, _configDir);
        var offClient = new SignalRNodeClient(
            new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), paired.HubPath, paired.DeviceId, paired.DeviceName, paired.Token, paired.TokenPrefix, DateTimeOffset.UtcNow),
            offPolicy,
            new NodeFileToolExecutor(offPolicy, new LocalApprovalQueue(), paired.DeviceName, paired.Token),
            TestServerWebSocketConnector());

        using (var offCts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runTask = Task.Run(() => offClient.RunOnceAsync(offCts.Token, connected));
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(async () =>
            {
                var res = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
                return res.ReadAsJson<MyDevicesResponse>()?.Devices.Any(d => d.Id == paired.DeviceId && d.Online && d.ScreenPosture == "Off") == true;
            });

            await using var scope = f.Host.Services.CreateAsyncScope();
            var tool = new DeviceScreenshotTool();
            var call = new ToolCall("shot-off", DeviceScreenshotTool.Name, "{}");
            var need = await tool.ApprovalNeededAsync(call, privateCtx, scope.ServiceProvider, offCts.Token);
            need.ShouldNotBeNull();
            need.Failure.ShouldNotBeNull();
            need.Failure.ShouldContain("screen: Off");

            var inv = await tool.InvokeAsync(call, privateCtx, scope.ServiceProvider, offCts.Token);
            inv.Outcome.ShouldBe(ToolOutcome.Failed);
            inv.Content.ShouldContain("screen: Off");

            await offCts.CancelAsync();
            try { await runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }

        // 2. Opt-in screen: Allow with multi-chunk (> 256 KiB) valid PNG uploads cleanly via ReportToolChunk + ReportToolResult
        //    and persists a Scope.Person(member) artifact readable ONLY by member via ChatArtifactStore.
        var multiChunkPng = BuildMultiChunkValidPng(300 * 1024);
        var allowPolicy = NodePolicy.Create(new NodePolicyConfig
        {
            Files = NodeFilesPosture.AllowInRoots,
            Screen = NodeScreenPosture.Allow,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);
        var allowClient = new SignalRNodeClient(
            new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), paired.HubPath, paired.DeviceId, paired.DeviceName, paired.Token, paired.TokenPrefix, DateTimeOffset.UtcNow),
            allowPolicy,
            new NodeFileToolExecutor(
                allowPolicy,
                new LocalApprovalQueue(),
                paired.DeviceName,
                paired.Token,
                screenshotCapture: (_, _) => Task.FromResult(new ScreenshotCaptureResult(true, multiChunkPng))),
            TestServerWebSocketConnector());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var allowConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRunTask = Task.Run(() => allowClient.RunOnceAsync(cts.Token, allowConnected));
        await allowConnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(async () =>
        {
            var res = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
            return res.ReadAsJson<MyDevicesResponse>()?.Devices.Any(d => d.Id == paired.DeviceId && d.Online && d.ScreenPosture == "Allow") == true;
        });

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var callScope = sp.GetRequiredService<ToolCallScope>();
            callScope.TurnId = turnId;
            callScope.CallId = "shot-1";
            callScope.Budget = TimeSpan.FromSeconds(60);

            var tool = new DeviceScreenshotTool();

            // Wall 1: shared room must be refused.
            var sharedRes = await tool.InvokeAsync(new ToolCall("shot-shared", DeviceScreenshotTool.Name, "{}"), sharedCtx, sp, cts.Token);
            sharedRes.Outcome.ShouldBe(ToolOutcome.Failed);
            sharedRes.Content.ShouldBe(NodeAccess.PrivateRoomOnlyRefusal);

            // Wall 1: subagent must be refused.
            callScope.DelegationDepth = 1;
            var subRes = await tool.InvokeAsync(new ToolCall("shot-sub", DeviceScreenshotTool.Name, "{}"), privateCtx, sp, cts.Token);
            subRes.Outcome.ShouldBe(ToolOutcome.Failed);
            subRes.Content.ShouldBe(NodeAccess.PrivateRoomOnlyRefusal);
            callScope.DelegationDepth = 0;

            // Private 1-on-1 room succeeds and attaches a Scope.Person(member) FileOutput.
            var call = new ToolCall("shot-1", DeviceScreenshotTool.Name, """{"display":1,"title":"Desktop View"}""");
            var need = await tool.ApprovalNeededAsync(call, privateCtx, sp, cts.Token);
            need.ShouldBeNull();

            var res = await tool.InvokeAsync(call, privateCtx, sp, cts.Token);
            res.Outcome.ShouldBe(ToolOutcome.Succeeded);
            res.Visibility.ShouldBe(Visibility.Of(Scope.Person(new PersonId(member))));
            res.Outputs.ShouldNotBeNull();
            res.Outputs.Count.ShouldBe(1);
            var fileOut = res.Outputs[0].ShouldBeOfType<FileOutput>();
            fileOut.FileExtension.ShouldBe("png");
            fileOut.Title.ShouldEndWith(".png");

            // Stored bytes match the uploaded multi-chunk PNG byte-for-byte.
            var fileStore = sp.GetRequiredService<IArtifactFileStore>();
            await using (var read = await fileStore.OpenReadAsync(threadId, fileOut.ArtifactId, cts.Token))
            {
                read.ShouldNotBeNull();
                using var ms = new MemoryStream();
                await read.CopyToAsync(ms, cts.Token);
                ms.ToArray().ShouldBe(multiChunkPng);
            }

            // Run ToolOutputChecks and project TurnPartAdded with Scope.Person(member) to verify ChatArtifactStore visibility isolation.
            var execCmd = new ExecuteTool(threadId, turnId, 1, call, TurnContextWire.From(privateCtx), DateTimeOffset.UtcNow.AddMinutes(1));
            var (parts, notes) = await ToolOutputChecks.CheckAsync(res.Outputs, execCmd, tool.Definition, sp, cts.Token);
            notes.ShouldBeEmpty();
            parts.Count.ShouldBe(1);
            var part = parts[0];

            var expectedScopeKey = Scope.Person(new PersonId(member)).ToString();
            await using (var write = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
            {
                write.Events.Append(threadId, new TurnPartAdded(
                    TurnId: turnId,
                    Step: 1,
                    PartId: part.PartId,
                    Kind: part.Kind,
                    KindVersion: part.KindVersion,
                    CallId: call.CallId,
                    Summary: part.Summary,
                    DataJson: part.DataJson,
                    Scope: expectedScopeKey,
                    At: DateTimeOffset.UtcNow));
                await write.SaveChangesAsync(cts.Token);
            }

            var snapshots = sp.GetRequiredService<IOrgSnapshotSource>();
            var snapshot = await snapshots.GetAsync(new OrgId(orgId), cts.Token);
            var chatArtifacts = sp.GetRequiredService<ChatArtifactStore>();

            var ownerView = await chatArtifacts.ForViewerAsync(threadId, fileOut.ArtifactId, new PersonId(member), snapshot, cts.Token);
            ownerView.ShouldNotBeNull();
            ownerView.MediaType.ShouldBe("image/png");
            ownerView.Display.ShouldBe("image");
            ownerView.Size.ShouldBe(multiChunkPng.Length);
            ownerView.Scope.ShouldBe(expectedScopeKey);

            // Neither another member nor the org admin can read this person-scoped screenshot.
            (await chatArtifacts.ForViewerAsync(threadId, fileOut.ArtifactId, new PersonId(other), snapshot, cts.Token)).ShouldBeNull();
            (await chatArtifacts.ForViewerAsync(threadId, fileOut.ArtifactId, new PersonId(admin), snapshot, cts.Token)).ShouldBeNull();
        }

        // 3. Registry strictly refuses bad PNG magic bytes on chunk 0.
        var registry = f.Host.Services.GetRequiredService<NodeConnectionRegistry>();
        registry.TryGetLiveConnectionId(paired.DeviceId, out var connId).ShouldBeTrue();
        var badPending = registry.RegisterPendingCall(paired.DeviceId, orgId, member, threadId, turnId, privateRoomId, paired.DeviceName, NodeToolNames.Screenshot, "bad-magic-key", null);
        registry.RecordCallChunk(connId, new NodeToolChunk("bad-magic-key", 0, 1, Convert.ToBase64String(Encoding.UTF8.GetBytes("<html>nope</html>")), "image/png"));
        registry.CompleteCall(connId, new NodeToolResponse("bad-magic-key", Ok: true, Content: "done", HasBinary: true, BinaryMediaType: "image/png", BinaryLength: 17));
        var badResult = await badPending.Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        badResult.Ok.ShouldBeFalse();
        badResult.ErrorCode.ShouldBe("InvalidBinary");
        badResult.ErrorMessage.ShouldNotBeNull();
        badResult.ErrorMessage.ShouldContain("PNG magic-byte");

        await cts.CancelAsync();
        try { await allowRunTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
    }

    [Fact]
    public async Task screenshot_chunk_upload_resets_cleanly_on_reconnect_and_rejects_duplicate_chunk_zero_on_same_connection()
    {
        var clock = new ManualRegistryClock(DateTimeOffset.UtcNow);
        var registry = new NodeConnectionRegistry(clock, TimeSpan.FromSeconds(15));
        var orgId = Guid.NewGuid();
        var personId = Guid.NewGuid();
        var device = new UserDevice
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            PersonId = personId,
            Name = "Laptop",
            TokenPrefix = "msn_test",
            TokenHash = "hash",
            CreatedAt = clock.GetUtcNow(),
        };

        var fullPng = BuildMultiChunkValidPng(300 * 1024);
        var chunk0 = fullPng[..NodeLimits.MaxBinaryChunkRawBytes];
        var chunk1 = fullPng[NodeLimits.MaxBinaryChunkRawBytes..];

        // 1. Connect on conn-1, upload chunk 0, then disconnect mid-transfer and reconnect on conn-2 within 15s grace.
        registry.RegisterConnection(new StubHubContext("conn-1"), device);
        var pending = registry.RegisterPendingCall(
            device.Id, orgId, personId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            device.Name, NodeToolNames.Screenshot, "shot-reconn", null);

        registry.RecordCallChunk("conn-1", new NodeToolChunk("shot-reconn", 0, 2, Convert.ToBase64String(chunk0), "image/png"));
        registry.OnDisconnected("conn-1");
        clock.Advance(TimeSpan.FromSeconds(3));

        registry.RegisterConnection(new StubHubContext("conn-2"), device);
        // Client restarts chunked transfer from chunk 0 on conn-2.
        registry.RecordCallChunk("conn-2", new NodeToolChunk("shot-reconn", 0, 2, Convert.ToBase64String(chunk0), "image/png"));
        registry.RecordCallChunk("conn-2", new NodeToolChunk("shot-reconn", 1, 2, Convert.ToBase64String(chunk1), "image/png"));
        registry.CompleteCall("conn-2", new NodeToolResponse("shot-reconn", Ok: true, Content: "ok", HasBinary: true, BinaryMediaType: "image/png", BinaryLength: fullPng.Length));

        var res = await pending.Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        res.Ok.ShouldBeTrue();
        res.BinaryData.ShouldBe(fullPng);

        // 2. Duplicate ChunkIndex == 0 on the SAME connection MUST still be rejected.
        var dupPending = registry.RegisterPendingCall(
            device.Id, orgId, personId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            device.Name, NodeToolNames.Screenshot, "shot-dup", null);
        registry.RecordCallChunk("conn-2", new NodeToolChunk("shot-dup", 0, 2, Convert.ToBase64String(chunk0), "image/png"));
        registry.RecordCallChunk("conn-2", new NodeToolChunk("shot-dup", 0, 2, Convert.ToBase64String(chunk0), "image/png"));
        registry.RecordCallChunk("conn-2", new NodeToolChunk("shot-dup", 1, 2, Convert.ToBase64String(chunk1), "image/png"));
        registry.CompleteCall("conn-2", new NodeToolResponse("shot-dup", Ok: true, Content: "ok", HasBinary: true, BinaryMediaType: "image/png", BinaryLength: fullPng.Length));

        var dupRes = await dupPending.Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        dupRes.Ok.ShouldBeFalse();
        dupRes.ErrorCode.ShouldBe("InvalidBinary");
    }

    [Fact]
    public async Task device_cua_enforces_wall1_streams_chunked_png_and_surfaces_cua_posture_and_pause_revokes_lease()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var other = (await f.AddPersonAsync(admin, "Other")).PersonId;
        await f.CreateAgentAsync(admin);

        var privateRoomId = await f.PrivateRoomAsync(member);
        var sharedRoomId = await f.CreateSharedRoomAsync(member, "Shared Room", [other], ["jules"]);
        var paired = await PairDeviceAsync(member, "CUA Laptop");

        Guid orgId;
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
            orgId = (await q.LoadAsync<Person>(member))!.OrgId;

        var threadId = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Events.StartStream<ConversationThread>(threadId,
                new ThreadStarted(threadId, privateRoomId, orgId, "Private CUA Thread", member));
            await session.SaveChangesAsync();
        }

        var privateCtx = new TurnContext(
            new OrgId(orgId),
            new RoomId(privateRoomId),
            new ThreadId(threadId),
            new PersonId(member),
            new HashSet<PersonId> { new(member) },
            new AgentId("jules"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(member))],
            Turn: new TurnId(turnId));

        var sharedCtx = privateCtx with
        {
            Room = new RoomId(sharedRoomId),
            Audience = new HashSet<PersonId> { new(admin), new(member), new(other) },
        };

        // 1. Default cua: Off surfaces cuaPosture: "Off" and refuses device_cua with actionable CLI hints.
        var offPolicy = NodePolicy.Create(new NodePolicyConfig { Files = NodeFilesPosture.AllowInRoots, AllowInRoots = [_projectDir] }, _fakeHome, _configDir);
        var offClient = new SignalRNodeClient(
            new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), paired.HubPath, paired.DeviceId, paired.DeviceName, paired.Token, paired.TokenPrefix, DateTimeOffset.UtcNow),
            offPolicy,
            new NodeFileToolExecutor(offPolicy, new LocalApprovalQueue(), paired.DeviceName, paired.Token),
            TestServerWebSocketConnector());

        using (var offCts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runTask = Task.Run(() => offClient.RunOnceAsync(offCts.Token, connected));
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(async () =>
            {
                var res = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
                return res.ReadAsJson<MyDevicesResponse>()?.Devices.Any(d => d.Id == paired.DeviceId && d.Online && d.CuaPosture == "Off") == true;
            });

            await using var scope = f.Host.Services.CreateAsyncScope();
            var tool = new DeviceCuaTool();
            var call = new ToolCall("cua-off", DeviceCuaTool.Name, """{"action":"list_windows"}""");
            var need = await tool.ApprovalNeededAsync(call, privateCtx, scope.ServiceProvider, offCts.Token);
            need.ShouldNotBeNull();
            need.Failure.ShouldNotBeNull();
            need.Failure.ShouldContain("meshstead-node policy set-cua lease");
            need.Failure.ShouldContain("meshstead-node cua doctor");

            var inv = await tool.InvokeAsync(call, privateCtx, scope.ServiceProvider, offCts.Token);
            inv.Outcome.ShouldBe(ToolOutcome.Failed);
            inv.Content.ShouldContain("meshstead-node policy set-cua lease");

            await offCts.CancelAsync();
            try { await runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }

        // 2. Opt-in cua: Lease surfaces cuaPosture: "Lease", enforces Wall-1 (shared rooms & subagents),
        //    streams chunked PNG, validates PNG magic bytes, and attaches PromptImageOutput (default) vs FileOutput (share: true).
        var multiChunkPng = BuildMultiChunkValidPng(300 * 1024);
        var leasePolicy = NodePolicy.Create(new NodePolicyConfig
        {
            Files = NodeFilesPosture.Off,
            Cua = NodeCuaPosture.Lease,
            CuaLeaseMinutes = 10,
        }, _fakeHome, _configDir);
        var leaseManager = new NodeCuaLeaseManager();
        var stubTransport = new StubCuaDriverTransport(
            ["list_windows", "get_window_state", "click"],
            Convert.ToBase64String(multiChunkPng));
        await using var cuaDriver = new CuaDriverMcpClient(leasePolicy, stubTransport);
        var autoApprovals = new AutoAllowLocalApprovalBroker();
        var cuaExecutor = new NodeFileToolExecutor(
            leasePolicy,
            autoApprovals,
            paired.DeviceName,
            paired.Token,
            cuaLeaseManager: leaseManager,
            cuaDriver: cuaDriver);
        var leaseClient = new SignalRNodeClient(
            new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), paired.HubPath, paired.DeviceId, paired.DeviceName, paired.Token, paired.TokenPrefix, DateTimeOffset.UtcNow),
            leasePolicy,
            cuaExecutor,
            TestServerWebSocketConnector());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var leaseConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseRunTask = Task.Run(() => leaseClient.RunOnceAsync(cts.Token, leaseConnected));
        await leaseConnected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await WaitUntilAsync(async () =>
        {
            var res = await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/me/devices"); s.StatusCodeShouldBe(200); });
            return res.ReadAsJson<MyDevicesResponse>()?.Devices.Any(d => d.Id == paired.DeviceId && d.Online && d.CuaPosture == "Lease") == true;
        });

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var callScope = sp.GetRequiredService<ToolCallScope>();
            callScope.TurnId = turnId;
            callScope.CallId = "cua-1";
            callScope.Budget = TimeSpan.FromSeconds(60);

            var tool = new DeviceCuaTool();

            // Wall 1: shared room MUST be refused.
            var sharedRes = await tool.InvokeAsync(new ToolCall("cua-shared", DeviceCuaTool.Name, """{"action":"capture"}"""), sharedCtx, sp, cts.Token);
            sharedRes.Outcome.ShouldBe(ToolOutcome.Failed);
            sharedRes.Content.ShouldBe(NodeAccess.PrivateRoomOnlyRefusal);

            // Wall 1: subagent (DelegationDepth > 0) MUST be refused.
            callScope.DelegationDepth = 1;
            var subRes = await tool.InvokeAsync(new ToolCall("cua-sub", DeviceCuaTool.Name, """{"action":"capture"}"""), privateCtx, sp, cts.Token);
            subRes.Outcome.ShouldBe(ToolOutcome.Failed);
            subRes.Content.ShouldBe(NodeAccess.PrivateRoomOnlyRefusal);
            callScope.DelegationDepth = 0;

            // Default capture (share omitted / false) -> ApprovalNeededAsync returns null (no double prompt)
            // and InvokeAsync attaches PromptImageOutput (model-only vision, 0 chat parts).
            var captureCall = new ToolCall("cua-cap-1", DeviceCuaTool.Name, """{"action":"capture","window_id":"1001"}""");
            (await tool.ApprovalNeededAsync(captureCall, privateCtx, sp, cts.Token)).ShouldBeNull();

            var captureRes = await tool.InvokeAsync(captureCall, privateCtx, sp, cts.Token);
            captureRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
            captureRes.Visibility.ShouldBe(Visibility.Of(Scope.Person(new PersonId(member))));
            captureRes.Content.ShouldContain("elem_1");
            captureRes.Outputs.Count.ShouldBe(1);
            var promptImg = captureRes.Outputs[0].ShouldBeOfType<PromptImageOutput>();
            promptImg.MediaType.ShouldBe("image/png");
            promptImg.FileName.ShouldEndWith(".png");

            // Lease was granted locally once.
            autoApprovals.PromptCount.ShouldBe(1);
            leaseManager.TryGetActive(out _).ShouldBeTrue();

            // Stored bytes match the chunked PNG byte-for-byte.
            var fileStore = sp.GetRequiredService<IArtifactFileStore>();
            await using (var read = await fileStore.OpenReadAsync(threadId, promptImg.ArtifactId, cts.Token))
            {
                read.ShouldNotBeNull();
                using var ms = new MemoryStream();
                await read.CopyToAsync(ms, cts.Token);
                ms.ToArray().ShouldBe(multiChunkPng);
            }

            // ToolOutputChecks produces 0 chat Parts and 1 StepImageRef for PromptImageOutput.
            var execCmd1 = new ExecuteTool(threadId, turnId, 1, captureCall, TurnContextWire.From(privateCtx), DateTimeOffset.UtcNow.AddMinutes(1));
            var checked1 = await ToolOutputChecks.CheckAsync(captureRes.Outputs, execCmd1, tool.Definition, sp, cts.Token);
            checked1.Notes.ShouldBeEmpty();
            checked1.Parts.ShouldBeEmpty();
            checked1.Images.Count.ShouldBe(1);
            checked1.Images[0].ArtifactId.ShouldBe(promptImg.ArtifactId);
            checked1.Images[0].MediaType.ShouldBe("image/png");

            // Explicit share: true -> attaches FileOutput (renders in chat AND feeds vision to LLM), reuses active lease without reprompting.
            callScope.CallId = "cua-cap-2";
            var shareCall = new ToolCall("cua-cap-2", DeviceCuaTool.Name, """{"action":"capture","window_id":"1001","share":true}""");
            var shareRes = await tool.InvokeAsync(shareCall, privateCtx, sp, cts.Token);
            shareRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
            shareRes.Outputs.Count.ShouldBe(1);
            var fileOut = shareRes.Outputs[0].ShouldBeOfType<FileOutput>();
            fileOut.FileExtension.ShouldBe("png");
            autoApprovals.PromptCount.ShouldBe(1);

            var execCmd2 = new ExecuteTool(threadId, turnId, 2, shareCall, TurnContextWire.From(privateCtx), DateTimeOffset.UtcNow.AddMinutes(1));
            var checked2 = await ToolOutputChecks.CheckAsync(shareRes.Outputs, execCmd2, tool.Definition, sp, cts.Token);
            checked2.Notes.ShouldBeEmpty();
            checked2.Parts.Count.ShouldBe(1);
            checked2.Images.Count.ShouldBe(1);
            checked2.Images[0].ArtifactId.ShouldBe(fileOut.ArtifactId);
        }

        // 3. Registry strictly rejects bad PNG magic bytes on device_cua binary chunks too.
        var registry = f.Host.Services.GetRequiredService<NodeConnectionRegistry>();
        registry.TryGetLiveConnectionId(paired.DeviceId, out var connId).ShouldBeTrue();
        var badPending = registry.RegisterPendingCall(paired.DeviceId, orgId, member, threadId, turnId, privateRoomId, paired.DeviceName, NodeToolNames.Cua, "bad-cua-magic", null);
        registry.RecordCallChunk(connId, new NodeToolChunk("bad-cua-magic", 0, 1, Convert.ToBase64String(Encoding.UTF8.GetBytes("not-a-png-payload")), "image/png"));
        registry.CompleteCall(connId, new NodeToolResponse("bad-cua-magic", Ok: true, Content: "done", HasBinary: true, BinaryMediaType: "image/png", BinaryLength: 17));
        var badResult = await badPending.Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        badResult.Ok.ShouldBeFalse();
        badResult.ErrorCode.ShouldBe("InvalidBinary");
        badResult.ErrorMessage.ShouldNotBeNull();
        badResult.ErrorMessage.ShouldContain("PNG magic-byte");

        // 4. Pausing the device via PUT /api/me/devices/{id}/paused sends CancelTool and revokes the active CUA lease.
        leaseManager.TryGetActive(out _).ShouldBeTrue();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new SetDevicePausedRequest(true)).ToUrl($"/api/me/devices/{paired.DeviceId}/paused");
            s.StatusCodeShouldBe(200);
        });
        await WaitUntilAsync(() => Task.FromResult(!leaseManager.TryGetActive(out _)));

        await cts.CancelAsync();
        try { await leaseRunTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
    }

    private sealed class AutoAllowLocalApprovalBroker : ILocalApprovalBroker
    {
        public int PromptCount { get; private set; }

        public async Task<NodeApprovalDecision> RequestApprovalAsync(
            string callKey,
            string tool,
            string summary,
            string? path,
            string? detail,
            string? agentName,
            TimeSpan timeout,
            Func<NodeApprovalPrompt, Task>? onPrompted,
            CancellationToken ct)
        {
            PromptCount++;
            var now = DateTimeOffset.UtcNow;
            var prompt = new NodeApprovalPrompt("ap-" + PromptCount, callKey, tool, summary, path, detail, agentName, now, now + timeout);
            if (onPrompted is not null)
                await onPrompted(prompt);
            return NodeApprovalDecision.AllowOnce;
        }
    }

    private sealed class StubCuaDriverTransport(IReadOnlyList<string> advertisedTools, string pngBase64) : ICuaDriverTransport
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string?> _responses = new();
        private bool _running;

        public bool IsRunning => _running;
        public string? BinaryPath => "/fake/bin/cua-driver";

        public Task EnsureStartedAsync(CancellationToken ct)
        {
            _running = true;
            return Task.CompletedTask;
        }

        public Task WriteLineAsync(string jsonLine, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            var method = root.GetProperty("method").GetString()!;
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;

            if (method == "initialize")
            {
                _responses.Enqueue("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{\"tools\":{}},\"serverInfo\":{\"name\":\"stub-cua\",\"version\":\"1.0\"}}}");
            }
            else if (method == "tools/list")
            {
                var toolsJson = string.Join(",", advertisedTools.Select(t => "{\"name\":\"" + t + "\"}"));
                _responses.Enqueue("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"tools\":[" + toolsJson + "]}}");
            }
            else if (method == "tools/call")
            {
                var name = root.GetProperty("params").GetProperty("name").GetString()!;
                var items = new List<McpContentItem>
                {
                    new("text", Text: name == "list_windows"
                        ? """[{"pid":101,"window_id":1001,"app":"Notes","title":"Scratch"}]"""
                        : """{"elements":[{"token":"elem_1","role":"button","label":"Save"}]}"""),
                };
                if (name == "get_window_state")
                    items.Add(new McpContentItem("image", Data: pngBase64, MimeType: "image/png"));

                var resultJson = JsonSerializer.Serialize(
                    new McpToolCallResult(items, IsError: false),
                    NodeProtocolJsonContext.Default.McpToolCallResult);
                _responses.Enqueue("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":" + resultJson + "}");
            }

            return Task.CompletedTask;
        }

        public Task<string?> ReadLineAsync(CancellationToken ct) =>
            Task.FromResult(_responses.TryDequeue(out var line) ? line : null);

        public void KillAndReset()
        {
            _running = false;
            while (_responses.TryDequeue(out _)) { }
        }

        public ValueTask DisposeAsync()
        {
            _running = false;
            return ValueTask.CompletedTask;
        }
    }

    private static byte[] BuildMultiChunkValidPng(int totalBytes)
    {
        byte[] header =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89,
        ];
        var bytes = new byte[Math.Max(totalBytes, header.Length + 12)];
        Array.Copy(header, bytes, header.Length);
        for (var i = header.Length; i < bytes.Length - 12; i++)
            bytes[i] = (byte)(i & 0xFF);
        byte[] iend = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];
        Array.Copy(iend, 0, bytes, bytes.Length - 12, iend.Length);
        return bytes;
    }

    private sealed class ManualRegistryClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class StubHubContext(string connectionId) : Microsoft.AspNetCore.SignalR.HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => null;
        public override System.Security.Claims.ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await predicate()) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("Condition was not met before timeout.");
    }

    [Fact]
    public async Task local_app_mcp_bridge_enforces_wall1_tool_search_isolation_and_multimodal_fallback()
    {
        var admin = (await f.SetupOrgAsync("Owner")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var other = (await f.AddPersonAsync(admin, "Other")).PersonId;
        await f.CreateAgentAsync(admin, id: "jules", tools: [DeviceStatusTool.Name, ToolSearchTool.Name]);
        var paired = await PairDeviceAsync(member, "Studio Rig");

        Guid orgId;
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
            orgId = (await q.LoadAsync<Person>(member))!.OrgId;

        var privateRoomId = await f.PrivateRoomAsync(member);
        var sharedRoomId = await f.CreateSharedRoomAsync(member, "Team Room", [other], ["jules"]);
        var privateThreadId = Guid.NewGuid();

        // Connect live SignalRNodeClient with a stubbed Blender MCP server.
        var pngBytes = BuildMultiChunkValidPng(256);
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            LocalMcpServers =
            [
                new LocalMcpServerConfig
                {
                    Slug = "blender",
                    Name = "Blender",
                    Command = "uvx",
                    Posture = NodeLocalMcpPosture.Allow,
                    VisionOnly = false,
                },
            ],
        }, _fakeHome, _configDir);
        var policyHolder = new NodePolicyHolder(policy);
        await using var mcpManager = new NodeMcpManager(
            policyHolder,
            clientFactory: cfg => new NodeMcpClient(cfg.Slug, new StubLocalMcpTransport(pngBytes)));
        await mcpManager.DiscoverAllAsync();

        var approvals = new LocalApprovalQueue();
        var creds = new NodeCredentials(f.Host.Server.BaseAddress.ToString().TrimEnd('/'), paired.HubPath, paired.DeviceId, "Studio Rig", paired.Token, "msn_test", DateTimeOffset.UtcNow);
        var executor = new NodeFileToolExecutor(policyHolder, approvals, "Studio Rig", paired.Token, mcpManager: mcpManager);
        var client = new SignalRNodeClient(creds, policyHolder, executor, TestServerWebSocketConnector(), mcpManager: mcpManager);

        using var cts = new CancellationTokenSource();
        var connectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runTask = Task.Run(() => client.RunOnceAsync(cts.Token, connectedTcs), cts.Token);
        await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var registry = f.Host.Services.GetRequiredService<NodeConnectionRegistry>();
        await WaitUntilAsync(() => Task.FromResult(registry.GetAvailableDevices(orgId, member).Any(d => d.McpServers is { Count: > 0 })));

        // 1. GET /api/me/devices projects coarse non-secret McpServers summary.
        var devicesRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/me/devices");
            s.StatusCodeShouldBe(200);
        });
        var myDevices = devicesRes.ReadAsJson<MyDevicesResponse>();
        var devView = myDevices!.Devices.Single(d => d.Id == paired.DeviceId);
        devView.McpServers.ShouldNotBeNull();
        devView.McpServers.ShouldContain(m => m.Slug == "blender" && m.ToolCount == 1 && m.Healthy);

        // 2. LanBridge profile on RecordHello MUST ignore/drop McpServers.
        var bridgeConnId = "lan-bridge-conn-" + Guid.NewGuid().ToString("N")[..6];
        var fakeBridgeId = Guid.NewGuid();
        registry.RegisterConnection(new StubHubContext(bridgeConnId), new UserDevice
        {
            Id = fakeBridgeId,
            OrgId = orgId,
            PersonId = member,
            Name = "Fake Bridge",
            TokenPrefix = "msn_brg",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        registry.RecordHello(bridgeConnId, new NodeHello(
            NodeLimits.ProtocolVersion,
            "0.1",
            "Linux",
            "Arm64",
            "pi",
            new NodePosture(NodeFilesPosture.Off, NodeShellPosture.Off, 0),
            [],
            McpServers: [new NodeAdvertisedMcpServer("blender", "Blender", NodeLocalMcpPosture.Allow)],
            Profile: NodeDeviceProfile.LanBridge));
        registry.GetLiveOverlay(fakeBridgeId)!.McpServers.ShouldBeNull();
        registry.OnDisconnected(bridgeConnId);

        // 3. ToolSearchTool includes device_mcp_blender_render in private 1-on-1 turn, NEVER in shared room or subagent.
        using var scope = f.Host.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var privateCtx = new TurnContext(
            new OrgId(orgId),
            new RoomId(privateRoomId),
            new ThreadId(privateThreadId),
            new PersonId(member),
            new HashSet<PersonId> { new(member) },
            new AgentId("jules"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(member))],
            Turn: new TurnId(Guid.NewGuid()));
        var searchTool = new ToolSearchTool();
        var privSearch = await searchTool.InvokeAsync(new ToolCall("ts-1", ToolSearchTool.Name, """{"query":"blender"}"""), privateCtx, sp, CancellationToken.None);
        privSearch.Outcome.ShouldBe(ToolOutcome.Succeeded);
        privSearch.Content.ShouldContain("device_mcp_blender_render");

        var sharedCtx = privateCtx with
        {
            Room = new RoomId(sharedRoomId),
            Audience = new HashSet<PersonId> { new(member), new(other) },
        };
        var sharedSearch = await searchTool.InvokeAsync(new ToolCall("ts-2", ToolSearchTool.Name, """{"query":"blender"}"""), sharedCtx, sp, CancellationToken.None);
        sharedSearch.Content.ShouldNotContain("device_mcp_blender_render");

        // 4. Wall-1 refusal in shared room and scheduled job.
        var (sharedTool, sharedErr) = await DeviceMcpDynamicTool.ResolveForTurnAsync(
            new ToolCall("call-s", "device_mcp_blender_render", "{}"),
            sharedCtx,
            sp,
            CancellationToken.None);
        sharedTool.ShouldBeNull();
        sharedErr.ShouldNotBeNull();

        var jobCtx = privateCtx with { InitiatedBy = [Initiators.Job(Guid.NewGuid())] };
        var (jobTool, jobErr) = await DeviceMcpDynamicTool.ResolveForTurnAsync(
            new ToolCall("call-j", "device_mcp_blender_render", "{}"),
            jobCtx,
            sp,
            CancellationToken.None);
        jobTool.ShouldBeNull();
        jobErr.ShouldNotBeNull();

        // 5. Multimodal image handling: FileOutput until MaxFilesPerTurn is reached, then automatic PromptImageOutput fallback.
        var artifactSettings = sp.GetRequiredService<ArtifactSettings>();
        var turnId = privateCtx.Turn.Value;
        var (dynTool, resolveErr) = await DeviceMcpDynamicTool.ResolveForTurnAsync(
            new ToolCall("call-1", "device_mcp_blender_render", "{}"),
            privateCtx,
            sp,
            CancellationToken.None);
        resolveErr.ShouldBeNull();
        dynTool.ShouldNotBeNull();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            for (var i = 0; i < artifactSettings.MaxFilesPerTurn; i++)
            {
                var res = await dynTool.InvokeAsync(new ToolCall($"call-f-{i}", "device_mcp_blender_render", "{}"), privateCtx, sp, CancellationToken.None);
                res.Outcome.ShouldBe(ToolOutcome.Succeeded);
                var fileOut = res.Outputs.ShouldHaveSingleItem().ShouldBeOfType<FileOutput>();
                s.Store(new ChatArtifact
                {
                    Id = fileOut.ArtifactId,
                    ThreadId = privateThreadId,
                    TurnId = turnId,
                    Title = fileOut.Title,
                    FileExtension = fileOut.FileExtension,
                    MediaType = "image/png",
                    Size = pngBytes.Length,
                    Display = "image",
                    Scope = Scope.Person(new PersonId(member)).ToString(),
                    At = DateTimeOffset.UtcNow,
                });
            }
            await s.SaveChangesAsync();
        }

        // Next call in the same turn exceeds MaxFilesPerTurn -> automatic PromptImageOutput fallback!
        var fallbackRes = await dynTool.InvokeAsync(new ToolCall("call-fallback", "device_mcp_blender_render", "{}"), privateCtx, sp, CancellationToken.None);
        fallbackRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        fallbackRes.Outputs.ShouldHaveSingleItem().ShouldBeOfType<PromptImageOutput>();

        await cts.CancelAsync();
        try { await runTask; } catch { }
    }

    private sealed class StubLocalMcpTransport(byte[] pngBytes) : INodeMcpTransport
    {
        public bool IsConnected { get; private set; }
        public Task EnsureConnectedAsync(CancellationToken ct) { IsConnected = true; return Task.CompletedTask; }
        public Task<McpJsonRpcResponse> SendRequestAsync(string requestJson, int expectedId, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(requestJson);
            var id = doc.RootElement.GetProperty("id").GetInt32();
            var method = doc.RootElement.GetProperty("method").GetString();
            if (method == "initialize")
                return Task.FromResult(new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("""{"protocolVersion":"2024-11-05"}""").RootElement));
            if (method == "tools/list")
                return Task.FromResult(new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("""{"tools":[{"name":"render","description":"Render viewport"}]}""").RootElement));

            var b64 = Convert.ToBase64String(pngBytes);
            var json = $$"""{"content":[{"type":"text","text":"Rendered viewport"},{"type":"image","data":"{{b64}}","mimeType":"image/png"}]}""";
            return Task.FromResult(new McpJsonRpcResponse("2.0", id, JsonDocument.Parse(json).RootElement));
        }
        public Task SendNotificationAsync(string notificationJson, CancellationToken ct) => Task.CompletedTask;
        public void Reset() => IsConnected = false;
        public ValueTask DisposeAsync() { Reset(); return ValueTask.CompletedTask; }
    }
}
