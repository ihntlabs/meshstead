using System.Net.Http.Headers;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.ApiKeys;
using Meshstead.Channels;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.ApiKeys;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class LaunchHardeningTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task security_headers_are_set_on_responses()
    {
        await f.SetupOrgAsync();
        var res = await f.Host.Scenario(s =>
        {
            s.Get.Url("/health");
            s.StatusCodeShouldBe(200);
        });

        res.Context.Response.Headers["X-Content-Type-Options"].ToString().ShouldBe("nosniff");
        res.Context.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        res.Context.Response.Headers["Permissions-Policy"].ToString().ShouldContain("camera=()");
        res.Context.Response.Headers["X-Frame-Options"].ToString().ShouldBe("DENY");
    }

    [Fact]
    public async Task scoped_api_keys_enforce_admin_scope_and_non_admin_refusal()
    {
        var setup = await f.SetupOrgAsync();
        var member = await f.AddPersonAsync(setup.PersonId, "Member");

        // Member cannot request allowAdmin: true -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Post.Json(new { name = "Escalated", allowAdmin = true }).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(400);
        });

        // Admin creates default (chat-only) key -> cannot call /api/admin/tools (403), can call /v1/models (200)
        var chatRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { name = "Chat only" }).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(201);
        });
        var chatCreated = await chatRes.ReadAsJsonAsync<ApiKeyCreated>();
        chatCreated.ShouldNotBeNull();
        chatCreated.Scopes.ShouldBe([ApiKeyScopes.Chat]);

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {chatCreated.Key}");
            s.Get.Url("/v1/models");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {chatCreated.Key}");
            s.Post.Json(new { name = "Self-minted" }).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {chatCreated.Key}");
            s.Get.Url("/api/people");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {chatCreated.Key}");
            s.Get.Url("/api/admin/tools");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {chatCreated.Key}");
            s.Post.Url("/hubs/chat/negotiate");
            s.StatusCodeShouldBe(403);
        });

        // Admin creates admin-scoped key -> can call /api/admin/tools (200) and /v1/models (200),
        // but NOT personal /api/people, /api/me/api-keys, or /hubs/chat/negotiate (403)
        var adminRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { name = "Admin key", allowAdmin = true }).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(201);
        });
        var adminCreated = await adminRes.ReadAsJsonAsync<ApiKeyCreated>();
        adminCreated.ShouldNotBeNull();
        adminCreated.Scopes.ShouldBe([ApiKeyScopes.Chat, ApiKeyScopes.Admin]);

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {adminCreated.Key}");
            s.Get.Url("/api/admin/tools");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {adminCreated.Key}");
            s.Get.Url("/v1/models");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {adminCreated.Key}");
            s.Get.Url("/api/people");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {adminCreated.Key}");
            s.Post.Json(new { name = "Admin-key minted" }).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {adminCreated.Key}");
            s.Post.Url("/hubs/chat/negotiate");
            s.StatusCodeShouldBe(403);
        });

        // Legacy key with empty Scopes -> gets ApiKeyScopes.Chat, can call /v1/models (200), refused on /api/people (403)
        var (legacyRaw, legacyPrefix, legacyHash) = ApiKeyCrypto.Generate();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var admin = (await session.LoadAsync<Person>(setup.PersonId))!;
            session.Store(new PersonalApiKey
            {
                Id = Guid.NewGuid(),
                OrgId = admin.OrgId,
                PersonId = setup.PersonId,
                Name = "Legacy key",
                KeyPrefix = legacyPrefix,
                KeyHash = legacyHash,
                Scopes = [],
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await session.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {legacyRaw}");
            s.Get.Url("/v1/models");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {legacyRaw}");
            s.Get.Url("/api/people");
            s.StatusCodeShouldBe(403);
        });

        // List returns scopes
        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/me/api-keys");
            s.StatusCodeShouldBe(200);
        });
        var list = await listRes.ReadAsJsonAsync<List<ApiKeySummary>>();
        list.ShouldNotBeNull();
        list.Count.ShouldBe(3);
    }

    [Fact]
    public async Task person_role_and_lifecycle_with_last_admin_guard()
    {
        var setup = await f.SetupOrgAsync();
        var member = await f.AddPersonAsync(setup.PersonId, "Alice");

        // Cannot demote or deactivate self (409)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { role = "Member" }).ToUrl($"/api/admin/people/{setup.PersonId}/role");
            s.StatusCodeShouldBe(409);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url($"/api/admin/people/{setup.PersonId}/deactivate");
            s.StatusCodeShouldBe(409);
        });

        // Promote Alice to Admin, then demote back to Member
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { role = "Admin" }).ToUrl($"/api/admin/people/{member.PersonId}/role");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
        {
            var p = await q.LoadAsync<Person>(member.PersonId);
            p!.Role.ShouldBe(OrgRole.Admin);
        }

        // Now Alice can demote herself? No, self-demote is still 409; setup admin can demote Alice
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { role = "Member" }).ToUrl($"/api/admin/people/{member.PersonId}/role");
            s.StatusCodeShouldBe(204);
        });

        // Create an API key for Alice and add Alice to a shared room
        var keyRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Post.Json(new { name = "Alice key" }).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(201);
        });
        var aliceKey = (await keyRes.ReadAsJsonAsync<ApiKeyCreated>())!;

        var roomId = await f.CreateSharedRoomAsync(setup.PersonId, "Team", [setup.PersonId, member.PersonId], []);

        var unusedCodeHash = ChannelLinkCodeFormat.Hash("UNUSED-CODE-1");
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var admin = (await session.LoadAsync<Person>(setup.PersonId))!;
            session.Store(new ChannelLinkCode
            {
                Id = unusedCodeHash,
                OrgId = admin.OrgId,
                PersonId = member.PersonId,
                ChannelId = "telegram",
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15),
            });
            await session.SaveChangesAsync();
        }

        // Deactivate Alice -> revokes key, removes from shared room, deletes unused link codes, sets DisabledAt
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url($"/api/admin/people/{member.PersonId}/deactivate");
            s.StatusCodeShouldBe(204);
        });

        await using (var q = f.Query())
        {
            var p = await q.LoadAsync<Person>(member.PersonId);
            p!.DisabledAt.ShouldNotBeNull();
            p.IsActive.ShouldBeFalse();

            var key = await q.LoadAsync<PersonalApiKey>(aliceKey.Id);
            key!.RevokedAt.ShouldNotBeNull();

            var room = await q.LoadAsync<Room>(roomId);
            room!.People.ShouldNotContain(member.PersonId);

            var linkCode = await q.LoadAsync<ChannelLinkCode>(unusedCodeHash);
            linkCode.ShouldBeNull();
        }

        // Disabled person rejected on API calls and API key auth
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Get.Url("/api/people");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {aliceKey.Key}");
            s.Get.Url("/v1/models");
            s.StatusCodeShouldBe(401);
        });

        // Reactivate Alice
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url($"/api/admin/people/{member.PersonId}/reactivate");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member.PersonId);
            s.Get.Url("/api/people");
            s.StatusCodeShouldBe(200);
        });
    }

    [Fact]
    public async Task delete_agent_archives_it_and_removes_from_shared_rooms()
    {
        var setup = await f.SetupOrgAsync();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { id = "helper", displayName = "Helper", soul = "", provider = "echo", model = "echo-1" })
                .ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });

        var roomId = await f.CreateSharedRoomAsync(setup.PersonId, "Lab", [setup.PersonId], ["helper"]);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Delete.Url("/api/agents/helper");
            s.StatusCodeShouldBe(204);
        });

        await using (var q = f.Query())
        {
            var agent = await q.LoadAsync<AgentDefinition>("helper");
            agent!.ArchivedAt.ShouldNotBeNull();

            var room = await q.LoadAsync<Room>(roomId);
            room!.Agents.ShouldNotContain("helper");
            room.FormerAgents.ShouldContain("helper");
        }

        // Hidden from GET /api/agents and GET /v1/models
        var agentsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/agents");
            s.StatusCodeShouldBe(200);
        });
        var agentsJson = await agentsRes.ReadAsTextAsync();
        agentsJson.ShouldNotContain("helper");

        var modelsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/v1/models");
            s.StatusCodeShouldBe(200);
        });
        var modelsJson = await modelsRes.ReadAsTextAsync();
        modelsJson.ShouldNotContain("helper");
    }
}
