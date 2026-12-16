using System.Text.Json;
using Marten;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Plugins.HomeAssistant;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.HomeAssistant;

[Collection("meshstead")]
public class HomeAssistantToolsSpecs(MeshsteadFixture f) : IAsyncLifetime
{
    private const string Token = "ztk-PLAIN-ha-tools-test-8Lm2Pq9Xr4Tv7Wy1Zb";
    private const string OriginUrl = "http://192.168.1.40:8123";

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Family> ConnectedFamilyAsync()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [HaListEntitiesTool.Name, HaGetStateTool.Name, HaCallServiceTool.Name]);
        await f.EnablePluginsAsync(fam.Jeff, "home_assistant");
        await using (var q = f.Query())
        {
            var orgId = (await q.LoadAsync<ConversationThread>(fam.PJThread))!.OrgId;
            await using var s = f.Host.DocumentStore().LightweightSession();
            s.Store(new InternalDestination
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Host = "192.168.1.40",
                Port = 8123,
                Addresses = ["192.168.1.40"],
                AllowedBy = fam.Jeff,
                AllowedAt = DateTimeOffset.UtcNow,
            });
            await s.SaveChangesAsync();

            Origin.TryParse(OriginUrl, out var origin).ShouldBeTrue();
            await using var scope = f.Host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ConnectionStore>().SaveAsync(
                new OrgId(orgId),
                new PersonId(fam.Jeff),
                new HomeAssistantKind(),
                "Home",
                [origin],
                Token,
                null,
                null,
                CancellationToken.None);
        }
        return fam;
    }

    private async Task<object> RunToolAsync(
        Guid threadId,
        Guid speaker,
        Guid[] audience,
        string tool,
        object args,
        bool approved = false,
        string? approvedTarget = null,
        string? cardStandingKey = null)
    {
        await using var q = f.Query();
        var thread = (await q.LoadAsync<ConversationThread>(threadId))!;
        var turn = Guid.NewGuid();
        var cmd = new ExecuteTool(
            threadId,
            turn,
            1,
            new ToolCall("c1", tool, JsonSerializer.Serialize(args)),
            new TurnContextWire(thread.OrgId, thread.RoomId, threadId, speaker, [.. audience], "jules", turn, [Initiators.Person(new PersonId(speaker))]),
            DateTimeOffset.UtcNow.AddMinutes(1),
            Approved: approved,
            ApprovedTarget: approvedTarget,
            CardStandingKey: cardStandingKey);
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .Where(m => m is ToolExecuted or ToolApprovalNeeded)
            .Distinct()
            .ShouldHaveSingleItem();
    }

    [Fact]
    public void registers_all_three_tools_in_home_assistant_group()
    {
        var catalog = f.Host.Services.GetRequiredService<IToolCatalog>();
        var ha = catalog.For([HaListEntitiesTool.Name, HaGetStateTool.Name, HaCallServiceTool.Name]);
        ha.Select(t => t.Name).ShouldBe([HaCallServiceTool.Name, HaGetStateTool.Name, HaListEntitiesTool.Name]);
        ha.ShouldAllBe(t => t.Group == "Home Assistant");
    }

    [Fact]
    public async Task list_entities_and_get_state_filter_sanitize_and_guard_inputs()
    {
        var fam = await ConnectedFamilyAsync();
        f.Ha.Answer("/api/states", 200, JsonSerializer.Serialize(new object[]
        {
            new { entity_id = "light.kitchen", state = "on\n\r\u202E", attributes = new { friendly_name = "Kitchen\t\u200BLight" } },
            new { entity_id = "sensor.temp", state = "71.5", attributes = new { friendly_name = "Living Temp", unit_of_measurement = "°F" } },
            new { entity_id = "light.hallway", state = "off", attributes = new { friendly_name = "Hall" } },
        }));
        f.Ha.Answer("/api/states/light.kitchen", 200, JsonSerializer.Serialize(new
        {
            entity_id = "light.kitchen",
            state = "on",
            last_changed = "2026-12-03T01:00:00Z",
            attributes = new { friendly_name = "Kitchen Light", brightness = 200 },
        }));

        var listRes = (await RunToolAsync(fam.PJThread, fam.Jeff, [fam.Jeff], HaListEntitiesTool.Name,
            new { domain = "light", query = "kitch" })).ShouldBeOfType<ToolExecuted>();
        listRes.Outcome.ShouldBe(ToolOutcome.Succeeded, listRes.Content);
        listRes.Content.ShouldContain("light.kitchen: on (Kitchen Light)");
        listRes.Content.ShouldNotContain("\u202E");
        listRes.Content.ShouldNotContain("\u200B");
        listRes.Content.ShouldNotContain("light.hallway");
        listRes.Content.ShouldNotContain("sensor.temp");

        var stateRes = (await RunToolAsync(fam.PJThread, fam.Jeff, [fam.Jeff], HaGetStateTool.Name,
            new { entity_id = "light.kitchen" })).ShouldBeOfType<ToolExecuted>();
        stateRes.Outcome.ShouldBe(ToolOutcome.Succeeded, stateRes.Content);
        stateRes.Content.ShouldContain("Entity: light.kitchen");
        stateRes.Content.ShouldContain("brightness: 200");

        // 404 entity.
        var missingRes = (await RunToolAsync(fam.PJThread, fam.Jeff, [fam.Jeff], HaGetStateTool.Name,
            new { entity_id = "light.missing" })).ShouldBeOfType<ToolExecuted>();
        missingRes.Outcome.ShouldBe(ToolOutcome.Failed);

        // Path traversal / invalid entity_id refuses before dialing HA.
        var countBefore = f.Ha.Requests.Count;
        var traversal = (await RunToolAsync(fam.PJThread, fam.Jeff, [fam.Jeff], HaGetStateTool.Name,
            new { entity_id = "../config" })).ShouldBeOfType<ToolExecuted>();
        traversal.Outcome.ShouldBe(ToolOutcome.Failed);
        f.Ha.Requests.Count.ShouldBe(countBefore);
    }

    [Fact]
    public async Task call_service_enforces_routine_vs_sensitive_approvals_and_executes_when_approved()
    {
        var fam = await ConnectedFamilyAsync();
        f.Ha.Answer("/api/services/light/turn_on", 200, JsonSerializer.Serialize(new[]
        {
            new { entity_id = "light.kitchen", state = "on" },
        }));
        f.Ha.Answer("/api/services/lock/unlock", 200, JsonSerializer.Serialize(new[]
        {
            new { entity_id = "lock.front_door", state = "unlocked" },
        }));

        // 1. Routine action asks for approval with both TurnKey and StandingKey bound to connection+origin+service, and does NOT dial.
        var routineCard = (await RunToolAsync(fam.PJThread, fam.Jeff, [fam.Jeff], HaCallServiceTool.Name, new
        {
            domain = "light",
            service = "turn_on",
            entity_id = "light.kitchen",
            data = new { brightness_pct = 80 },
        })).ShouldBeOfType<ToolApprovalNeeded>();
        routineCard.Target.ShouldBe(Scope.Person(new PersonId(fam.Jeff)).ToString());
        routineCard.TurnKey.ShouldNotBeNull().ShouldContain("light.turn_on");
        routineCard.StandingKey.ShouldNotBeNull().ShouldContain("http://192.168.1.40:8123:light.turn_on");
        f.Ha.Requests.ShouldBeEmpty();

        // 2. Approved routine call hits HA POST /api/services/light/turn_on with Bearer token and merged JSON payload.
        var routineDone = (await RunToolAsync(fam.PJThread, fam.Jeff, [fam.Jeff], HaCallServiceTool.Name, new
        {
            domain = "light",
            service = "turn_on",
            entity_id = "light.kitchen",
            data = new { brightness_pct = 80 },
        }, approved: true, approvedTarget: routineCard.Target, cardStandingKey: routineCard.StandingKey)).ShouldBeOfType<ToolExecuted>();
        routineDone.Outcome.ShouldBe(ToolOutcome.Succeeded, routineDone.Content);
        routineDone.Content.ShouldContain("light.kitchen: on");

        var sent = f.Ha.Requests.ShouldHaveSingleItem();
        sent.Method.ShouldBe("POST");
        sent.Path.ShouldBe("/api/services/light/turn_on");
        sent.Authorization.ShouldBe($"Bearer {Token}");
        using (var doc = JsonDocument.Parse(sent.Body))
        {
            doc.RootElement.GetProperty("entity_id").GetString().ShouldBe("light.kitchen");
            doc.RootElement.GetProperty("brightness_pct").GetInt32().ShouldBe(80);
        }

        // 3. Sensitive actions (lock, alarm, cover, homeassistant) NEVER offer TurnKey or StandingKey.
        foreach (var (d, svc, ent) in new[]
        {
            ("lock", "unlock", "lock.front_door"),
            ("alarm_control_panel", "alarm_disarm", "alarm_control_panel.home"),
            ("cover", "open_cover", "cover.garage"),
            ("homeassistant", "restart", null),
        })
        {
            var card = (await RunToolAsync(fam.PJThread, fam.Jeff, [fam.Jeff], HaCallServiceTool.Name, new
            {
                domain = d,
                service = svc,
                entity_id = ent,
            })).ShouldBeOfType<ToolApprovalNeeded>();
            card.TurnKey.ShouldBeNull($"{d}.{svc} must not offer per-turn auto-approval");
            card.StandingKey.ShouldBeNull($"{d}.{svc} must not offer always-allow standing rules");
        }

        // 4. Shared room & unconnected member fail immediately without issuing a card or dialing HA.
        var reqCount = f.Ha.Requests.Count;
        var sharedRefused = (await RunToolAsync(fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], HaCallServiceTool.Name, new
        {
            domain = "light",
            service = "turn_on",
            entity_id = "light.kitchen",
        })).ShouldBeOfType<ToolExecuted>();
        sharedRefused.Outcome.ShouldBe(ToolOutcome.Failed);
        f.Ha.Requests.Count.ShouldBe(reqCount);

        // 5. Token echoed by hostile HA response is scrubbed from stored tool result.
        f.Ha.Answer("/api/states/sensor.leak", 200, JsonSerializer.Serialize(new
        {
            entity_id = "sensor.leak",
            state = $"Bearer {Token}",
        }));
        var leakRes = (await RunToolAsync(fam.PJThread, fam.Jeff, [fam.Jeff], HaGetStateTool.Name,
            new { entity_id = "sensor.leak" })).ShouldBeOfType<ToolExecuted>();
        leakRes.Content.ShouldNotContain(Token);
        leakRes.Content.ShouldContain(SecretForms.Removed);
    }
}
