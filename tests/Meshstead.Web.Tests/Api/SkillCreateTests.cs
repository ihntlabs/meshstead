using System.Text.Json;
using Meshstead.Skills;
using Meshstead.Web.Skills;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class SkillCreateTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Org(Guid Admin, Guid Member, Guid Outsider, Guid SharedRoom, string Agent);

    private async Task<Org> SetupAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(admin, "Shared", [member], ["jules"]);
        return new Org(admin, member, outsider, room, "jules");
    }

    [Fact]
    public async Task create_agent_skill_enforces_auth_validation_and_409_on_duplicate()
    {
        var org = await SetupAsync();

        // Member cannot create a library skill -> 403
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Post.Json(new
            {
                name = "release-guide",
                description = "How to cut a release",
                body = "1. Build.\n2. Verify.",
                scope = "library",
            }).ToUrl($"/api/agents/{org.Agent}/skills");
            s.StatusCodeShouldBe(403);
        });

        // Outsider cannot create in a room they are not in -> 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Outsider);
            s.Post.Json(new
            {
                name = "release-guide",
                description = "How to cut a release",
                body = "1. Build.",
                scope = "room",
                roomId = org.SharedRoom,
            }).ToUrl($"/api/agents/{org.Agent}/skills");
            s.StatusCodeShouldBe(404);
        });

        // Invalid slug -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Post.Json(new
            {
                name = "Bad Slug!",
                description = "How to cut a release",
                body = "1. Build.",
                scope = "room",
                roomId = org.SharedRoom,
            }).ToUrl($"/api/agents/{org.Agent}/skills");
            s.StatusCodeShouldBe(400);
        });

        // Member creates a room skill with a support file -> 200
        var createdRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Post.Json(new
            {
                name = "release-guide",
                description = "How to cut a release",
                body = "1. Build.\n2. Tag.",
                files = new[] { new SkillFile("references/steps.md", "- Run CI") },
                scope = "room",
                roomId = org.SharedRoom,
            }).ToUrl($"/api/agents/{org.Agent}/skills");
            s.StatusCodeShouldBe(200);
        });
        var created = createdRes.ReadAsJson<SkillCreated>()!;
        created.Name.ShouldBe("release-guide");
        created.Version.ShouldBe(1);

        // Verify persisted skill uses SkillChangeKind.Created, SkillAuthor.Person, and Imported == false.
        var pageRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Get.Url($"/api/skills/{created.SkillId}");
            s.StatusCodeShouldBe(200);
        });
        using var pageJson = JsonDocument.Parse(await pageRes.ReadAsTextAsync());
        pageJson.RootElement.GetProperty("row").GetProperty("imported").GetBoolean().ShouldBeFalse();
        pageJson.RootElement.GetProperty("history")[0].GetProperty("kind").GetString().ShouldBe("Created");
        pageJson.RootElement.GetProperty("history")[0].GetProperty("by").GetString().ShouldBe("Person");

        // Creating the same skill name in the same room again -> 409 Conflict (never silently overwrites).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Post.Json(new
            {
                name = "release-guide",
                description = "Updated description",
                body = "Different body",
                scope = "room",
                roomId = org.SharedRoom,
            }).ToUrl($"/api/agents/{org.Agent}/skills");
            s.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task create_shared_skill_is_admin_only_and_returns_409_on_duplicate()
    {
        var org = await SetupAsync();

        // Member cannot create shared skill -> 403
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Post.Json(new
            {
                name = "org-style",
                description = "House writing style",
                body = "Keep sentences short.",
                allAgents = true,
            }).ToUrl("/api/skills/shared");
            s.StatusCodeShouldBe(403);
        });

        // Admin creates shared skill -> 200
        var created = (await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Admin);
            s.Post.Json(new
            {
                name = "org-style",
                description = "House writing style",
                body = "Keep sentences short.",
                allAgents = false,
                sharedAgents = new[] { org.Agent },
            }).ToUrl("/api/skills/shared");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<SkillCreated>()!;
        created.Name.ShouldBe("org-style");
        created.Version.ShouldBe(1);

        // Duplicate shared skill name -> 409 Conflict
        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Admin);
            s.Post.Json(new
            {
                name = "org-style",
                description = "Duplicate",
                body = "Duplicate body",
                allAgents = true,
            }).ToUrl("/api/skills/shared");
            s.StatusCodeShouldBe(409);
        });
    }
}
