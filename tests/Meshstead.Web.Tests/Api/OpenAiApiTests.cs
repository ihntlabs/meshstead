using System.Net;
using System.Text.Json;
using Alba;
using Meshstead.Web.ApiKeys;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class OpenAiApiTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task personal_api_key_lifecycle_and_owner_gate()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin, id: "jules", displayName: "Jules", provider: "fake");

        // Create
        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new CreateApiKey("My CLI", "jules")).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(HttpStatusCode.Created);
        });
        var created = await createRes.ReadAsJsonAsync<ApiKeyCreated>();
        created.ShouldNotBeNull();
        created.Key.ShouldStartWith("msk_");
        created.Name.ShouldBe("My CLI");
        created.DefaultAgentId.ShouldBe("jules");

        // List shows prefix, never raw key
        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/me/api-keys");
            s.StatusCodeShouldBe(HttpStatusCode.OK);
        });
        var list = await listRes.ReadAsJsonAsync<List<ApiKeySummary>>();
        list.ShouldNotBeNull();
        var item = list.ShouldHaveSingleItem();
        item.Id.ShouldBe(created.Id);
        item.KeyPrefix.ShouldBe(created.KeyPrefix);

        // Another person cannot revoke it (404)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url($"/api/me/api-keys/{created.Id}");
            s.StatusCodeShouldBe(HttpStatusCode.NotFound);
        });

        // Bearer auth works
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {created.Key}");
            s.Get.Url("/v1/models");
            s.StatusCodeShouldBe(HttpStatusCode.OK);
        });

        // Owner revokes -> 204, and bearer auth immediately returns 401
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Delete.Url($"/api/me/api-keys/{created.Id}");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {created.Key}");
            s.Get.Url("/v1/models");
            s.StatusCodeShouldBe(HttpStatusCode.Unauthorized);
        });

        // Invalid bearer key -> 401
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", "Bearer msk_invalid_token_value");
            s.Get.Url("/v1/models");
            s.StatusCodeShouldBe(HttpStatusCode.Unauthorized);
        });
    }

    [Fact]
    public async Task v1_models_lists_org_agents()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await f.CreateAgentAsync(admin, id: "jules", displayName: "Jules", provider: "fake");

        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new CreateApiKey("Models key")).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(HttpStatusCode.Created);
        });
        var created = await createRes.ReadAsJsonAsync<ApiKeyCreated>();

        var modelsRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {created!.Key}");
            s.Get.Url("/v1/models");
            s.StatusCodeShouldBe(HttpStatusCode.OK);
        });
        using var doc = JsonDocument.Parse(await modelsRes.ReadAsTextAsync());
        doc.RootElement.GetProperty("object").GetString().ShouldBe("list");
        var data = doc.RootElement.GetProperty("data");
        data.GetArrayLength().ShouldBe(1);
        data[0].GetProperty("id").GetString().ShouldBe("jules");
        data[0].GetProperty("object").GetString().ShouldBe("model");
        data[0].GetProperty("owned_by").GetString().ShouldBe("meshstead");
    }

    [Fact]
    public async Task v1_chat_completions_sync_and_sse_and_session_continuity()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await f.CreateAgentAsync(admin, id: "jules", displayName: "Jules", provider: "fake");

        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new CreateApiKey("Chat key", "jules")).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(HttpStatusCode.Created);
        });
        var created = await createRes.ReadAsJsonAsync<ApiKeyCreated>();

        f.Model.Reply = _ => "Hello from Jules!";

        // Sync chat completion
        var syncRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {created!.Key}");
            s.WithRequestHeader("X-Meshstead-Session", "sess-1");
            s.Post.Json(new
            {
                model = "jules",
                messages = new[] { new { role = "user", content = "Hi there" } },
                stream = false,
            }).ToUrl("/v1/chat/completions");
            s.StatusCodeShouldBe(HttpStatusCode.OK);
        });
        using var syncJson = JsonDocument.Parse(await syncRes.ReadAsTextAsync());
        syncJson.RootElement.GetProperty("object").GetString().ShouldBe("chat.completion");
        syncJson.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()
            .ShouldBe("Hello from Jules!");

        // SSE streaming chat completion on same session
        f.Model.Reply = _ => "Streaming reply";
        var sseRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {created!.Key}");
            s.WithRequestHeader("X-Meshstead-Session", "sess-1");
            s.Post.Json(new
            {
                model = "jules",
                messages = new[] { new { role = "user", content = "Follow up" } },
                stream = true,
            }).ToUrl("/v1/chat/completions");
            s.StatusCodeShouldBe(HttpStatusCode.OK);
        });
        sseRes.Context.Response.ContentType.ShouldNotBeNull().ShouldContain("text/event-stream");
        var sseBody = await sseRes.ReadAsTextAsync();
        sseBody.ShouldContain("chat.completion.chunk");
        sseBody.ShouldContain("data: [DONE]");
        var assembled = string.Concat(sseBody.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.StartsWith("data: ") && l != "data: [DONE]")
            .Select(l =>
            {
                using var chunk = JsonDocument.Parse(l["data: ".Length..]);
                var delta = chunk.RootElement.GetProperty("choices")[0].GetProperty("delta");
                return delta.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
            }));
        assembled.ShouldBe("Streaming reply");
    }

    [Fact]
    public async Task v1_responses_sync_sse_and_previous_response_id()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await f.CreateAgentAsync(admin, id: "jules", displayName: "Jules", provider: "fake");

        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new CreateApiKey("Responses key")).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(HttpStatusCode.Created);
        });
        var created = await createRes.ReadAsJsonAsync<ApiKeyCreated>();

        f.Model.Reply = _ => "First answer";
        var resp1 = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {created!.Key}");
            s.Post.Json(new
            {
                model = "jules",
                input = "Hello",
                stream = false,
            }).ToUrl("/v1/responses");
            s.StatusCodeShouldBe(HttpStatusCode.OK);
        });
        using var doc1 = JsonDocument.Parse(await resp1.ReadAsTextAsync());
        var id1 = doc1.RootElement.GetProperty("id").GetString();
        id1.ShouldNotBeNullOrEmpty();
        id1.ShouldStartWith("resp_");
        doc1.RootElement.GetProperty("output_text").GetString().ShouldBe("First answer");

        // Follow-up with previous_response_id + SSE
        f.Model.Reply = _ => "Second answer";
        var resp2 = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {created!.Key}");
            s.Post.Json(new
            {
                model = "jules",
                input = "Continue",
                previous_response_id = id1,
                stream = true,
            }).ToUrl("/v1/responses");
            s.StatusCodeShouldBe(HttpStatusCode.OK);
        });
        resp2.Context.Response.ContentType.ShouldNotBeNull().ShouldContain("text/event-stream");
        var sseBody = await resp2.ReadAsTextAsync();
        sseBody.ShouldContain("event: response.output_text.delta");
        sseBody.ShouldContain("event: response.completed");
        sseBody.ShouldContain("Second answer");
    }
}
