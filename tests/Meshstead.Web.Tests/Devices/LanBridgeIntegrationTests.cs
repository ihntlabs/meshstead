using System.Net;
using System.Text;
using Meshstead.Devices;
using Meshstead.Node;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Devices;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Devices;

[Collection("meshstead")]
public sealed class LanBridgeIntegrationTests(MeshsteadFixture f) : IAsyncLifetime
{
    private string _tempRoot = "";

    private sealed class StubHaHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == "/api/config")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"location_name":"Integration Home"}""", Encoding.UTF8, "application/json"),
                });
            }
            if (request.RequestUri?.AbsolutePath == "/api/states")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen"}}]""", Encoding.UTF8, "application/json"),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        _tempRoot = Path.Combine(Path.GetTempPath(), "meshstead-lan-bridge-it-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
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

    private async Task<NodePairExchangeResponse> PairLanBridgeAsync(Guid adminId, string name = "Home Pi")
    {
        var pairCodeRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Post.Json(new CreateLanBridgePairCodeRequest(name)).ToUrl("/api/admin/bridges/pair-codes");
            s.StatusCodeShouldBe(200);
        });
        var created = pairCodeRes.ReadAsJson<LanBridgePairCodeCreatedView>();
        created.ShouldNotBeNull();
        created.CliCommand.ShouldContain("--profile lan-bridge");
        created.DockerComposeYaml.ShouldContain("MESHSTEAD_NODE_PAIR_CODE");
        created.HaAddonConfigSnippet.ShouldContain("pair_code");

        var exchangeRes = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.Post.Json(new NodePairExchangeRequest(created.Code, name, "Linux", "Arm64", "0.4.0-test"))
                .ToUrl("/api/node/pair/exchange");
            s.StatusCodeShouldBe(200);
        });
        var exchanged = exchangeRes.ReadAsJson<NodePairExchangeResponse>();
        exchanged.ShouldNotBeNull();
        exchanged.Token.ShouldStartWith("msn_");
        return exchanged;
    }

    [Fact]
    public async Task admin_crud_and_personal_device_isolation()
    {
        var org = await f.SetupOrgAsync("Admin");
        var member = (await f.AddPersonAsync(org.PersonId, "Member")).PersonId;

        // Non-admin cannot access admin bridge endpoints
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/admin/bridges");
            s.StatusCodeShouldBe(403);
        });

        var paired = await PairLanBridgeAsync(org.PersonId, "Living Room Bridge");

        // Personal devices endpoint MUST NOT return LAN bridges
        var myDevicesRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.PersonId);
            s.Get.Url("/api/me/devices");
            s.StatusCodeShouldBe(200);
        });
        var myDevices = myDevicesRes.ReadAsJson<MyDevicesResponse>();
        myDevices!.Devices.ShouldBeEmpty();

        // Admin bridges endpoint lists it
        var bridgesRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.PersonId);
            s.Get.Url("/api/admin/bridges");
            s.StatusCodeShouldBe(200);
        });
        var bridges = bridgesRes.ReadAsJson<AdminLanBridgesResponse>();
        bridges!.AllowLanBridges.ShouldBeTrue();
        bridges.Bridges.Count.ShouldBe(1);
        bridges.Bridges[0].Id.ShouldBe(paired.DeviceId);

        // Rename, pause, scope update, revoke
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.PersonId);
            s.Patch.Json(new RenameDeviceRequest("Basement Bridge")).ToUrl($"/api/admin/bridges/{paired.DeviceId}");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.PersonId);
            s.Put.Json(new SetDevicePausedRequest(true)).ToUrl($"/api/admin/bridges/{paired.DeviceId}/paused");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.PersonId);
            s.Put.Json(new LanBridgeScopeInput("AllOrgRooms", [], AllowScheduledJobs: false, AllowExternalChannels: false, AllowSubagents: true))
                .ToUrl($"/api/admin/bridges/{paired.DeviceId}/scope");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.PersonId);
            s.Delete.Url($"/api/admin/bridges/{paired.DeviceId}");
            s.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task lan_bridge_connects_serves_ha_enforces_scope_survives_admin_deactivation_and_stops_on_kill_switch()
    {
        var org = await f.SetupOrgAsync("Admin");
        var admin2 = (await f.AddPersonAsync(org.PersonId, "Admin2", OrgRole.Admin)).PersonId;
        var roomId = await f.CreateSharedRoomAsync(org.PersonId, "Household", [admin2], []);
        var otherRoomId = await f.CreateSharedRoomAsync(org.PersonId, "Garage", [admin2], []);

        Guid orgId;
        await using (var q = f.Host.Services.GetRequiredService<Marten.IDocumentStore>().QuerySession())
            orgId = (await q.LoadAsync<Person>(org.PersonId))!.OrgId;

        var paired = await PairLanBridgeAsync(org.PersonId, "Home Pi");

        // Deactivate original pairing admin — LAN bridge MUST still authenticate and stay active!
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin2);
            s.Post.Url($"/api/admin/people/{org.PersonId}/deactivate");
            s.StatusCodeShouldBe(204);
        });

        var cfg = new NodePolicyConfig
        {
            Profile = NodeDeviceProfile.LanBridge,
            Files = NodeFilesPosture.Off,
            Shell = NodeShellPosture.Off,
            Screen = NodeScreenPosture.Off,
            Cua = NodeCuaPosture.Off,
            LanBridge = new LanBridgePolicyConfig
            {
                HomeAssistant = new LanBridgeHomeAssistantConfig
                {
                    Enabled = true,
                    Url = "http://192.168.1.10:8123",
                    Token = "ha_secret",
                },
            },
        };
        var policy = NodePolicy.Create(cfg, _tempRoot, _tempRoot);
        using var haHttp = new HttpMessageInvoker(new StubHaHandler());
        await using var runner = new NodeLanBridgeRunner(policy, haHttp: haHttp, extraSecrets: [paired.Token]);
        await runner.ProbeAsync(CancellationToken.None);

        var creds = new NodeCredentials("http://localhost", paired.HubPath, paired.DeviceId, paired.DeviceName, paired.Token, paired.TokenPrefix, DateTimeOffset.UtcNow);
        var executor = new NodeFileToolExecutor(policy, new LocalApprovalQueue(), paired.DeviceName, paired.Token);
        var client = new SignalRNodeClient(creds, policy, executor, TestServerWebSocketConnector(), lanBridgeRunner: runner);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var connected = new TaskCompletionSource();
        var runTask = client.RunOnceAsync(cts.Token, connected);
        await connected.Task.WaitAsync(cts.Token);

        var nodeBridge = f.Host.Services.GetRequiredService<INodeBridge>();
        // Never appears in personal devices
        nodeBridge.GetAvailableDevices(orgId, org.PersonId).ShouldBeEmpty();

        IReadOnlyList<LanBridgeDevice> bridges = [];
        for (var i = 0; i < 40; i++)
        {
            bridges = nodeBridge.GetAvailableLanBridges(orgId);
            if (bridges.Count == 1 && bridges[0].Services is { Count: > 0 })
                break;
            await Task.Delay(50, cts.Token);
        }
        bridges.Count.ShouldBe(1);
        bridges[0].Services!.Any(s => s.Type == "home_assistant" && s.Healthy).ShouldBeTrue();

        var turnInHousehold = new TurnContext(
            new OrgId(orgId),
            new RoomId(roomId),
            new ThreadId(Guid.NewGuid()),
            new PersonId(admin2),
            new HashSet<PersonId> { new(admin2) },
            new AgentId("assistant"),
            null,
            [Initiators.Person(new PersonId(admin2))],
            new TurnId(Guid.NewGuid()));

        var haRes = await nodeBridge.InvokeLanBridgeAsync(
            new LanBridgeCallRequest(paired.DeviceId, turnInHousehold, Guid.NewGuid().ToString("N"), "bridge_ha_list_entities", "{}", "assistant", 30),
            onStatus: null,
            cts.Token);
        haRes.Ok.ShouldBeTrue();
        haRes.Content.ShouldContain("light.kitchen: on (Kitchen)");

        // Scope bridge to Garage only -> Household is rejected
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin2);
            s.Put.Json(new LanBridgeScopeInput("SelectedRooms", [otherRoomId], AllowScheduledJobs: true, AllowExternalChannels: true, AllowSubagents: false))
                .ToUrl($"/api/admin/bridges/{paired.DeviceId}/scope");
            s.StatusCodeShouldBe(200);
        });

        var deniedRes = await nodeBridge.InvokeLanBridgeAsync(
            new LanBridgeCallRequest(paired.DeviceId, turnInHousehold, Guid.NewGuid().ToString("N"), "bridge_ha_list_entities", "{}", "assistant", 30),
            onStatus: null,
            cts.Token);
        deniedRes.Ok.ShouldBeFalse();
        deniedRes.ErrorCode.ShouldBe("NotEligibleTurn");

        // Org kill-switch disconnects active bridge
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin2);
            s.Put.Json(new LanBridgesSettingRequest(false)).ToUrl("/api/admin/lan-bridges");
            s.StatusCodeShouldBe(200);
        });

        await runTask;
        nodeBridge.GetAvailableLanBridges(orgId).ShouldBeEmpty();
    }
}
