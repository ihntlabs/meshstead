using System.Net;
using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Plugins.HomeAssistant;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Admin;
using Meshstead.Web.Connections;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Connections;

/// <summary>
/// General non-Git service connections (<c>/api/me/connections</c>): listing cards, validation, live checks, atomic
/// local-network destination allow-listing for admins, 403 gating for members on unlisted LAN targets, member reuse of
/// admin-approved LAN targets, replacement, removal, and end-to-end tool usage with Home Assistant.
/// </summary>
[Collection("meshstead")]
public class ServiceConnectionSpecs(MeshsteadFixture f) : IAsyncLifetime
{
    private const string Token = "ztk-PLAIN-service-test-7Qf2Lm9XaB4cD8eG1hJ5";
    private const string SecondToken = "ztk-PLAIN-service-test-Zy9Xw8Vu7Ts6Rq5Po4Nm";
    private const string HaIpOrigin = "http://10.0.0.20:8123";
    private const string HaHostOrigin = "http://ha.lan:8123";

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(int Status, string Body)> PutAsync(Guid? caller, string kind, object body)
    {
        var result = await f.Host.Scenario(s =>
        {
            if (caller is { } id) s.AsPerson(id);
            s.Put.Json(body).ToUrl($"/api/me/connections/{kind}");
            s.IgnoreStatusCode();
        });
        return ((int)result.Context.Response.StatusCode, await result.ReadAsTextAsync());
    }

    private async Task<(int Status, string Body)> GetAsync(Guid? caller, string url = "/api/me/connections")
    {
        var result = await f.Host.Scenario(s =>
        {
            if (caller is { } id) s.AsPerson(id);
            s.Get.Url(url);
            s.IgnoreStatusCode();
        });
        return ((int)result.Context.Response.StatusCode, await result.ReadAsTextAsync());
    }

    private async Task<int> DeleteAsync(Guid? caller, Guid id)
    {
        var result = await f.Host.Scenario(s =>
        {
            if (caller is { } person) s.AsPerson(person);
            s.Delete.Url($"/api/me/connections/{id}");
            s.IgnoreStatusCode();
        });
        return (int)result.Context.Response.StatusCode;
    }

    private void AnswerHomeAssistantOk(string homeName = "Homelab")
    {
        f.Ha.Answer("/api/", 200, """{"message":"API running."}""");
        f.Ha.Answer("/api/config", 200, JsonSerializer.Serialize(new { location_name = homeName }));
    }

    private async Task<int> CountAsync<T>() where T : class
    {
        await using var q = f.Query();
        return await q.Query<T>().CountAsync();
    }

    [Fact]
    public async Task anonymous_requests_are_rejected_with_401()
    {
        _ = await f.FamilyAsync();

        (await GetAsync(null)).Status.ShouldBe(401);
        (await PutAsync(null, "home_assistant", new { secret = Token, address = HaIpOrigin })).Status.ShouldBe(401);
        (await DeleteAsync(null, Guid.NewGuid())).ShouldBe(401);
    }

    [Fact]
    public async Task list_returns_home_assistant_card_only_and_excludes_git_providers()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "home_assistant");

        var (status, body) = await GetAsync(fam.Jeff);
        status.ShouldBe(200);

        var cards = JsonSerializer.Deserialize<ServiceConnectionView[]>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var card = cards.ShouldHaveSingleItem();
        var expected = new HomeAssistantKind();

        card.Kind.ShouldBe(expected.Id);
        card.DisplayName.ShouldBe(expected.DisplayName);
        card.SecretLabel.ShouldBe(expected.SecretLabel);
        card.SecretHelp.ShouldBe(expected.SecretHelp);
        card.HelpUrl.ShouldBe(expected.HelpUrl);
        card.AddressLabel.ShouldBe(expected.AddressLabel);
        card.AddressHelp.ShouldBe(expected.AddressHelp);
        card.Id.ShouldBeNull();
        card.Address.ShouldBeNull();
        card.Account.ShouldBeNull();
        card.ConnectedAt.ShouldBeNull();
    }

    [Fact]
    public async Task git_and_unknown_kinds_return_404_on_service_routes()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "home_assistant", "github");

        (await PutAsync(fam.Jeff, "github", new { secret = Token })).Status.ShouldBe(404);
        (await PutAsync(fam.Jeff, "unknown", new { secret = Token, address = HaIpOrigin })).Status.ShouldBe(404);

        // Connect GitHub and verify DELETE /api/me/connections/{gitId} does not touch or see Git records.
        f.GitHubApi.Answer("/user", 200, """{"login":"jeffcj"}""");
        var gitPut = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { secret = Token }).ToUrl("/api/me/git/connections/github");
            s.StatusCodeShouldBe(200);
        });
        var gitCard = await gitPut.ReadAsJsonAsync<GitConnectionView>();
        (await DeleteAsync(fam.Jeff, gitCard!.Id!.Value)).ShouldBe(404);
        (await CountAsync<Connection>()).ShouldBe(1);
    }

    [Fact]
    public async Task validation_refusals_return_400_without_probing_or_storing()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "home_assistant");
        AnswerHomeAssistantOk();

        var cases = new (string Secret, string? Address, string ExpectedTitle)[]
        {
            ("   ", HaIpOrigin, PutServiceConnectionEndpoint.SecretRequired),
            (Token, null, PutServiceConnectionEndpoint.AddressRequired),
            (Token, "   ", PutServiceConnectionEndpoint.AddressRequired),
            (Token, "not-a-url", PutServiceConnectionEndpoint.AddressInvalid),
            (Token, "http://10.0.0.20:8123/api", PutServiceConnectionEndpoint.AddressInvalid),
            (Token, "http://127.0.0.1:8123", Reach.Says(ReachRefusal.Floor, "127.0.0.1", 8123)),
            (Token, "http://93.184.216.34:8123", Reach.Says(ReachRefusal.HttpToPublic, "93.184.216.34", 8123)),
        };

        foreach (var (secret, address, expectedTitle) in cases)
        {
            var (status, body) = await PutAsync(fam.Jeff, "home_assistant", new { secret, address });
            status.ShouldBe(400, $"Expected 400 for ({secret}, {address}), got {status}: {body}");
            body.ShouldContain(expectedTitle);
            body.ShouldNotContain(Token);
        }

        f.Ha.Requests.ShouldBeEmpty();
        (await CountAsync<Connection>()).ShouldBe(0);
        (await CountAsync<SecretBlob>()).ShouldBe(0);
        (await CountAsync<InternalDestination>()).ShouldBe(0);
        (await CountAsync<DestinationAudit>()).ShouldBe(0);
    }

    [Fact]
    public async Task admin_connects_lan_ip_atomically_allows_destination_and_enables_ha_tools()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [HaListEntitiesTool.Name]);
        await f.EnablePluginsAsync(fam.Jeff, "home_assistant");
        AnswerHomeAssistantOk("Homelab");
        f.Ha.Answer("/api/states", 200, JsonSerializer.Serialize(new[]
        {
            new { entity_id = "light.kitchen", state = "on", attributes = new { friendly_name = "Kitchen Light" } },
        }));

        var (status, body) = await PutAsync(fam.Jeff, "home_assistant", new { secret = Token, address = HaIpOrigin });
        status.ShouldBe(200, body);
        body.ShouldNotContain(Token);

        var view = JsonSerializer.Deserialize<ServiceConnectionView>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        view.Id.ShouldNotBeNull();
        view.Kind.ShouldBe("home_assistant");
        view.Account.ShouldBe("Homelab");
        view.Address.ShouldBe(HaIpOrigin);
        view.ConnectedAt.ShouldNotBeNull();

        await using (var q = f.Query())
        {
            var connection = (await q.Query<Connection>().ToListAsync()).ShouldHaveSingleItem();
            connection.Owner.ShouldBe(fam.Jeff);
            connection.Kind.ShouldBe("home_assistant");
            connection.Origins.ShouldBe([HaIpOrigin]);
            connection.Account.ShouldBe("Homelab");

            (await q.Query<SecretBlob>().CountAsync()).ShouldBe(1);

            var dest = (await q.Query<InternalDestination>().ToListAsync()).ShouldHaveSingleItem();
            dest.Host.ShouldBe("10.0.0.20");
            dest.Port.ShouldBe(8123);
            dest.Addresses.ShouldBe(["10.0.0.20"]);
            dest.AllowedBy.ShouldBe(fam.Jeff);

            var audit = (await q.Query<DestinationAudit>().ToListAsync()).ShouldHaveSingleItem();
            audit.Kind.ShouldBe(DestinationAuditKind.Allowed);
            audit.Host.ShouldBe("10.0.0.20");
            audit.Port.ShouldBe(8123);
            audit.Actor.ShouldBe(fam.Jeff);
        }

        // Admin → Network shows the newly allowed LAN destination.
        var (netStatus, netBody) = await GetAsync(fam.Jeff, "/api/admin/network");
        netStatus.ShouldBe(200);
        var entries = JsonSerializer.Deserialize<NetworkEntryView[]>(netBody, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var entry = entries.ShouldHaveSingleItem();
        entry.Host.ShouldBe("10.0.0.20");
        entry.Port.ShouldBe(8123);

        // Secret opens correctly through ConnectionStore, and subsequent tool execution works immediately.
        await using var q2 = f.Query();
        var thread = (await q2.LoadAsync<ConversationThread>(fam.PJThread))!;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ConnectionStore>();
            var conn = (await store.ListAsync(new OrgId(thread.OrgId), new PersonId(fam.Jeff), CancellationToken.None)).ShouldHaveSingleItem();
            (await store.SecretOfAsync(conn, CancellationToken.None)).ShouldBe(Token);
        }

        var turn = Guid.NewGuid();
        var cmd = new ExecuteTool(
            fam.PJThread,
            turn,
            1,
            new ToolCall("c1", HaListEntitiesTool.Name, "{}"),
            new TurnContextWire(thread.OrgId, thread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
            DateTimeOffset.UtcNow.AddMinutes(1));
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
        var toolResult = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
        toolResult.Outcome.ShouldBe(ToolOutcome.Succeeded, toolResult.Content);
        toolResult.Content.ShouldContain("light.kitchen: on (Kitchen Light)");
    }

    [Fact]
    public async Task admin_connects_lan_hostname_and_pins_resolved_address()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "home_assistant");
        f.Ha.Resolver.Answer("ha.lan", "10.0.0.40");
        AnswerHomeAssistantOk("Cabin HA");

        var (status, body) = await PutAsync(fam.Jeff, "home_assistant", new { secret = Token, address = HaHostOrigin });
        status.ShouldBe(200, body);

        await using var q = f.Query();
        var dest = (await q.Query<InternalDestination>().ToListAsync()).ShouldHaveSingleItem();
        dest.Host.ShouldBe("ha.lan");
        dest.Port.ShouldBe(8123);
        dest.Addresses.ShouldBe(["10.0.0.40"]);
    }

    [Fact]
    public async Task declined_token_on_new_lan_address_stores_nothing_including_destination()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "home_assistant");
        f.Ha.Answer("/api/", 401, """{"message":"Unauthorized"}""");

        var (status, body) = await PutAsync(fam.Jeff, "home_assistant", new { secret = Token, address = HaIpOrigin });
        status.ShouldBe(400);
        body.ShouldContain(HomeAssistantKind.TokenRefused);
        body.ShouldNotContain(Token);

        (await CountAsync<Connection>()).ShouldBe(0);
        (await CountAsync<SecretBlob>()).ShouldBe(0);
        (await CountAsync<InternalDestination>()).ShouldBe(0);
        (await CountAsync<DestinationAudit>()).ShouldBe(0);
    }

    [Fact]
    public async Task non_admin_member_is_refused_unapproved_lan_address_with_403_and_can_use_admin_approved_address()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "home_assistant");
        AnswerHomeAssistantOk("Home");

        // Unapproved LAN IP -> 403, zero probes, zero writes.
        var (deniedStatus, deniedBody) = await PutAsync(fam.Amanda, "home_assistant", new { secret = Token, address = "http://10.0.0.25:8123" });
        deniedStatus.ShouldBe(403);
        deniedBody.ShouldContain(PutServiceConnectionEndpoint.AdminRequiredForLocalNetwork);
        f.Ha.Requests.ShouldBeEmpty();
        (await CountAsync<InternalDestination>()).ShouldBe(0);
        (await CountAsync<Connection>()).ShouldBe(0);

        // Admin connects at 10.0.0.20:8123 first (approving destination).
        (await PutAsync(fam.Jeff, "home_assistant", new { secret = Token, address = HaIpOrigin })).Status.ShouldBe(200);

        // Member can now connect their own token to the approved destination without duplicating InternalDestination.
        var (memberStatus, memberBody) = await PutAsync(fam.Amanda, "home_assistant", new { secret = SecondToken, address = HaIpOrigin });
        memberStatus.ShouldBe(200, memberBody);
        memberBody.ShouldNotContain(SecondToken);

        (await CountAsync<Connection>()).ShouldBe(2);
        (await CountAsync<SecretBlob>()).ShouldBe(2);
        (await CountAsync<InternalDestination>()).ShouldBe(1);
    }

    [Fact]
    public async Task replace_updates_connection_in_place_and_delete_removes_only_owners_record()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "home_assistant");
        AnswerHomeAssistantOk("First Name");
        var (firstStatus, firstBody) = await PutAsync(fam.Jeff, "home_assistant", new { secret = Token, address = HaIpOrigin });
        firstStatus.ShouldBe(200);
        var first = JsonSerializer.Deserialize<ServiceConnectionView>(firstBody, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        AnswerHomeAssistantOk("Updated Name");
        var (secondStatus, secondBody) = await PutAsync(fam.Jeff, "home_assistant", new { secret = SecondToken, address = HaIpOrigin });
        secondStatus.ShouldBe(200);
        var second = JsonSerializer.Deserialize<ServiceConnectionView>(secondBody, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        second.Id.ShouldNotBe(first.Id);
        second.Account.ShouldBe("Updated Name");

        (await CountAsync<Connection>()).ShouldBe(1);
        (await CountAsync<SecretBlob>()).ShouldBe(1);
        (await CountAsync<InternalDestination>()).ShouldBe(1);

        // Another member cannot delete Jeff's connection; unknown id is 404.
        (await DeleteAsync(fam.Amanda, second.Id!.Value)).ShouldBe(404);
        (await DeleteAsync(fam.Jeff, Guid.NewGuid())).ShouldBe(404);
        (await CountAsync<Connection>()).ShouldBe(1);

        // Owner deletes cleanly -> 204, connection and blob removed, InternalDestination preserved.
        (await DeleteAsync(fam.Jeff, second.Id!.Value)).ShouldBe(204);
        (await CountAsync<Connection>()).ShouldBe(0);
        (await CountAsync<SecretBlob>()).ShouldBe(0);
        (await CountAsync<InternalDestination>()).ShouldBe(1);

        // GET /api/me/connections reflects unconnected state again.
        var (listStatus, listBody) = await GetAsync(fam.Jeff);
        listStatus.ShouldBe(200);
        var cards = JsonSerializer.Deserialize<ServiceConnectionView[]>(listBody, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        cards.ShouldHaveSingleItem().Id.ShouldBeNull();
    }
}
