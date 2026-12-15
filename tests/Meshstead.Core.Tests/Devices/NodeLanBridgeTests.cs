using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Node;
using Meshstead.NodeProtocol;

namespace Meshstead.Core.Tests.Devices;

public sealed class NodeLanBridgeTests
{
    private sealed class StubHaHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private static NodePolicy CreateLanBridgePolicy(
        bool readOnly = false,
        List<string>? allowedDomains = null,
        List<string>? deniedDomains = null,
        List<LocalMcpServerConfig>? mcpServers = null)
    {
        var cfg = new NodePolicyConfig
        {
            Profile = NodeDeviceProfile.LanBridge,
            Files = NodeFilesPosture.AllowInRoots, // Should be forced Off by LanBridge profile
            Shell = NodeShellPosture.Allow,
            Screen = NodeScreenPosture.Allow,
            Cua = NodeCuaPosture.Lease,
            LanBridge = new LanBridgePolicyConfig
            {
                HomeAssistant = new LanBridgeHomeAssistantConfig
                {
                    Enabled = true,
                    Url = "http://192.168.1.10:8123",
                    Token = "ha_secret_token_12345",
                    ReadOnly = readOnly,
                    AllowedDomains = allowedDomains ?? [],
                    DeniedDomains = deniedDomains ?? ["hassio", "shell_command", "rest_command", "homeassistant"],
                },
                McpServers = mcpServers ?? [],
            },
        };
        return NodePolicy.Create(cfg, Path.GetTempPath(), Path.GetTempPath());
    }

    [Fact]
    public void lan_bridge_policy_hard_locks_all_desktop_postures_to_off()
    {
        var policy = CreateLanBridgePolicy();
        var posture = policy.ToPosture();
        posture.Profile.ShouldBe(NodeDeviceProfile.LanBridge);
        posture.Files.ShouldBe(NodeFilesPosture.Off);
        posture.Shell.ShouldBe(NodeShellPosture.Off);
        posture.Screen.ShouldBe(NodeScreenPosture.Off);
        posture.Cua.ShouldBe(NodeCuaPosture.Off);
        posture.AllowedRootCount.ShouldBe(0);
        posture.LocalMcpServerCount.ShouldBe(0);
    }

    [Fact]
    public async Task bridge_runner_probes_ha_and_handles_list_get_and_call_service()
    {
        var calls = new List<string>();
        using var http = new HttpMessageInvoker(new StubHaHandler(req =>
        {
            calls.Add($"{req.Method} {req.RequestUri?.PathAndQuery}");
            if (req.RequestUri?.AbsolutePath == "/api/config")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"location_name":"Riverside Home"}""", Encoding.UTF8, "application/json"),
                };
            }
            if (req.RequestUri?.AbsolutePath == "/api/states")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """[{"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen Light"}},{"entity_id":"hassio.addon","state":"running","attributes":{}}]""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }
            if (req.RequestUri?.AbsolutePath == "/api/states/light.kitchen")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"entity_id":"light.kitchen","state":"on","attributes":{"brightness":200}}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }
            if (req.RequestUri?.AbsolutePath == "/api/services/light/turn_off")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """[{"entity_id":"light.kitchen","state":"off"}]""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        await using var runner = new NodeLanBridgeRunner(CreateLanBridgePolicy(), haHttp: http, extraSecrets: ["msn_node_secret"]);
        await runner.ProbeAsync(CancellationToken.None);

        runner.AdvertisedServices.Count.ShouldBe(1);
        runner.AdvertisedServices[0].Name.ShouldBe("Riverside Home");
        runner.AdvertisedServices[0].Healthy.ShouldBeTrue();

        var listRes = await runner.ExecuteAsync(new NodeToolRequest("c1", "bridge_ha_list_entities", "{}", null, 30), CancellationToken.None);
        listRes.Ok.ShouldBeTrue();
        listRes.Content.ShouldContain("light.kitchen: on (Kitchen Light)");
        listRes.Content.ShouldNotContain("hassio.addon");

        var stateRes = await runner.ExecuteAsync(new NodeToolRequest("c2", "bridge_ha_get_state", """{"entity_id":"light.kitchen"}""", null, 30), CancellationToken.None);
        stateRes.Ok.ShouldBeTrue();
        stateRes.Content.ShouldContain("brightness: 200");

        var svcRes = await runner.ExecuteAsync(new NodeToolRequest("c3", "bridge_ha_call_service", """{"domain":"light","service":"turn_off","entity_id":"light.kitchen"}""", null, 30), CancellationToken.None);
        svcRes.Ok.ShouldBeTrue();
        svcRes.Content.ShouldContain("light.kitchen: off");
    }

    [Fact]
    public async Task bridge_runner_enforces_readonly_denied_domains_blocks_device_tools_and_scrubs_secrets()
    {
        using var http = new HttpMessageInvoker(new StubHaHandler(req =>
        {
            if (req.RequestUri?.AbsolutePath == "/api/config")
                throw new HttpRequestException("Failed with ha_secret_token_12345 and msn_node_secret");
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        await using var runner = new NodeLanBridgeRunner(CreateLanBridgePolicy(readOnly: true), haHttp: http, extraSecrets: ["msn_node_secret"]);
        await runner.ProbeAsync(CancellationToken.None);

        runner.AdvertisedServices[0].Healthy.ShouldBeFalse();
        runner.AdvertisedServices[0].Error!.ShouldNotContain("ha_secret_token_12345");
        runner.AdvertisedServices[0].Error!.ShouldNotContain("msn_node_secret");

        var devRes = await runner.ExecuteAsync(new NodeToolRequest("c1", "device_exec", """{"command":"whoami"}""", null, 30), CancellationToken.None);
        devRes.Ok.ShouldBeFalse();
        devRes.ErrorCode.ShouldBe(NodeToolErrorCode.PolicyOff);

        var roRes = await runner.ExecuteAsync(new NodeToolRequest("c2", "bridge_ha_call_service", """{"domain":"light","service":"turn_on"}""", null, 30), CancellationToken.None);
        roRes.Ok.ShouldBeFalse();
        roRes.ErrorCode.ShouldBe(NodeToolErrorCode.PolicyOff);

        // Non-readonly runner still blocks DeniedDomains (hassio, shell_command)
        await using var rwRunner = new NodeLanBridgeRunner(CreateLanBridgePolicy(readOnly: false), haHttp: http);
        await rwRunner.ProbeAsync(CancellationToken.None);
        var deniedRes = await rwRunner.ExecuteAsync(new NodeToolRequest("c3", "bridge_ha_call_service", """{"domain":"hassio","service":"restart"}""", null, 30), CancellationToken.None);
        deniedRes.Ok.ShouldBeFalse();
        deniedRes.ErrorCode.ShouldBe(NodeToolErrorCode.PolicyOff);
    }
}
