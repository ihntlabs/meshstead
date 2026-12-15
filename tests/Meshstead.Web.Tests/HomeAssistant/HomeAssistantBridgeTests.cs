using Meshstead.Devices;
using Meshstead.Plugins.HomeAssistant;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.HomeAssistant;

public sealed class HomeAssistantBridgeTests
{
    private sealed class FakeNodeBridge(IReadOnlyList<LanBridgeDevice> bridges, Func<LanBridgeCallRequest, NodeBridgeCallResult> onInvoke) : INodeBridge
    {
        public List<LanBridgeCallRequest> Requests { get; } = [];
        public IReadOnlyList<NodeBridgeDevice> GetAvailableDevices(Guid orgId, Guid personId) => [];
        public Task<NodeBridgeCallResult> InvokeAsync(NodeBridgeCallRequest request, Func<NodeBridgeStatusUpdate, Task>? onStatus, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task CancelAsync(Guid deviceId, string callKey, string reason, CancellationToken ct) => Task.CompletedTask;
        public Task CancelForTurnAsync(Guid turnId, string reason, CancellationToken ct) => Task.CompletedTask;
        public Task CancelForDeviceAsync(Guid deviceId, string reason, CancellationToken ct) => Task.CompletedTask;
        public IReadOnlyList<LanBridgeDevice> GetAvailableLanBridges(Guid orgId) => bridges;
        public Task<NodeBridgeCallResult> InvokeLanBridgeAsync(LanBridgeCallRequest request, Func<NodeBridgeStatusUpdate, Task>? onStatus, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(onInvoke(request));
        }
    }

    private static TurnContext SharedRoomTurn(Guid orgId, Guid roomId, Guid personId) => new(
        new OrgId(orgId),
        new RoomId(roomId),
        new ThreadId(Guid.NewGuid()),
        new PersonId(personId),
        new HashSet<PersonId> { new(personId), new(Guid.NewGuid()) },
        new AgentId("assistant"),
        null,
        [Initiators.Person(new PersonId(personId))],
        new TurnId(Guid.NewGuid()));

    [Fact]
    public async Task shared_room_routes_ha_tools_via_lan_bridge_with_room_visibility_and_sensitive_per_call_approval()
    {
        var orgId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var personId = Guid.NewGuid();
        var bridgeId = Guid.NewGuid();

        var bridge = new LanBridgeDevice(
            bridgeId,
            orgId,
            "Home Pi",
            "home-pi",
            Online: true,
            InGraceWindow: false,
            Paused: false,
            Services: [new NodeBridgeServiceInfo("home_assistant", "home_assistant", "Riverside Home", Healthy: true, ReadOnly: false)]);

        var fakeBridge = new FakeNodeBridge([bridge], req => new NodeBridgeCallResult(true, $"ok:{req.Tool}"));
        var sp = new ServiceCollection().AddSingleton<INodeBridge>(fakeBridge).BuildServiceProvider();
        var ctx = SharedRoomTurn(orgId, roomId, personId);

        var listTool = new HaListEntitiesTool();
        var listRes = await listTool.InvokeAsync(new ToolCall("c1", HaListEntitiesTool.Name, "{}"), ctx, sp, CancellationToken.None);
        listRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        listRes.Content.ShouldBe("ok:bridge_ha_list_entities");
        listRes.Visibility.Scope.ShouldBe(Scope.Room(ctx.Room));

        var callTool = new HaCallServiceTool();

        // Sensitive domain (lock): per-call approval ONLY (no TurnKey / StandingKey), room scope
        var lockNeed = await callTool.ApprovalNeededAsync(
            new ToolCall("c2", HaCallServiceTool.Name, """{"domain":"lock","service":"unlock","entity_id":"lock.front_door"}"""),
            ctx,
            sp,
            CancellationToken.None);
        lockNeed.ShouldNotBeNull();
        lockNeed.Failure.ShouldBeNull();
        lockNeed.Target.ShouldBe(Scope.Room(ctx.Room));
        lockNeed.TurnKey.ShouldBeNull();
        lockNeed.StandingKey.ShouldBeNull();

        // Non-sensitive domain (light): has TurnKey and StandingKey, room scope
        var lightNeed = await callTool.ApprovalNeededAsync(
            new ToolCall("c3", HaCallServiceTool.Name, """{"domain":"light","service":"turn_on","entity_id":"light.kitchen"}"""),
            ctx,
            sp,
            CancellationToken.None);
        lightNeed.ShouldNotBeNull();
        lightNeed.Target.ShouldBe(Scope.Room(ctx.Room));
        lightNeed.TurnKey.ShouldNotBeNull();
        lightNeed.StandingKey.ShouldNotBeNull();
    }

    [Fact]
    public async Task readonly_ha_bridge_fails_call_service_approval()
    {
        var orgId = Guid.NewGuid();
        var bridge = new LanBridgeDevice(
            Guid.NewGuid(),
            orgId,
            "ReadOnly Pi",
            "readonly-pi",
            Online: true,
            InGraceWindow: false,
            Paused: false,
            Services: [new NodeBridgeServiceInfo("home_assistant", "home_assistant", "Home", Healthy: true, ReadOnly: true)]);

        var fakeBridge = new FakeNodeBridge([bridge], _ => new NodeBridgeCallResult(true, "ok"));
        var sp = new ServiceCollection().AddSingleton<INodeBridge>(fakeBridge).BuildServiceProvider();
        var ctx = SharedRoomTurn(orgId, Guid.NewGuid(), Guid.NewGuid());

        var callTool = new HaCallServiceTool();
        var need = await callTool.ApprovalNeededAsync(
            new ToolCall("c1", HaCallServiceTool.Name, """{"domain":"light","service":"turn_on"}"""),
            ctx,
            sp,
            CancellationToken.None);
        need.ShouldNotBeNull();
        need.Failure.ShouldNotBeNull();
        need.Failure.ShouldContain("read-only");
    }
}
