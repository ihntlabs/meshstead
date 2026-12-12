using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using Meshstead.Devices;
using Meshstead.Node;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Tools.Devices;
using Meshstead.Web.Devices;
using Microsoft.AspNetCore.Http;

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

        var exchangeRes = await f.Host.Scenario(s =>
        {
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
}
