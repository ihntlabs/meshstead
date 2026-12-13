using System.Net;
using System.Text.Json;
using Marten;
using Meshstead.Artifacts;
using Meshstead.ImageGen;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Admin;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ImageGenTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        f.Ha.Resolver.Answer("provider.test", "93.184.216.34");
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string AdminRoute = "/api/admin/image-gen";
    private const string TestRoute = "/api/admin/image-gen/test";
    private const string OpenAiKey = "wx7-PLAIN-img-111222333444";
    private const string GeminiKey = "gm9-PLAIN-img-555666777888";

    private ISecretProtector Protector => f.Host.Services.GetRequiredService<ISecretProtector>();

    private async Task<string> PutAsync(Guid person, object body, int expect = 204)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(body).ToUrl(AdminRoute);
            s.StatusCodeShouldBe(expect);
        });
        return await r.ReadAsTextAsync();
    }

    private async Task<JsonElement> GetAsync(Guid person, int expect = 200)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url(AdminRoute);
            s.StatusCodeShouldBe(expect);
        });
        using var doc = JsonDocument.Parse(await r.ReadAsTextAsync());
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task admin_image_gen_settings_round_trip_and_secret_hygiene()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;

        var initial = await GetAsync(admin);
        initial.GetProperty("kind").GetString().ShouldBe("off");
        initial.GetProperty("keySet").GetBoolean().ShouldBeFalse();

        // Non-admin refused
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url(AdminRoute);
            s.StatusCodeShouldBe(403);
        });
        await PutAsync(member, new { kind = "openai", apiKey = OpenAiKey }, 403);

        // Save OpenAI config
        await PutAsync(admin, new
        {
            kind = "openai",
            apiKey = OpenAiKey,
            model = "gpt-image-1",
            defaultSize = "1536x1024",
            defaultQuality = "high",
        });

        var view = await GetAsync(admin);
        view.GetProperty("kind").GetString().ShouldBe("openai");
        view.GetProperty("model").GetString().ShouldBe("gpt-image-1");
        view.GetProperty("defaultSize").GetString().ShouldBe("1536x1024");
        view.GetProperty("defaultQuality").GetString().ShouldBe("high");
        view.GetProperty("keySet").GetBoolean().ShouldBeTrue();
        view.GetProperty("keyLast4").GetString().ShouldBe("3444");
        view.ToString().ShouldNotContain(OpenAiKey);

        // Update without re-sending key keeps stored key
        await PutAsync(admin, new
        {
            kind = "openai",
            apiKey = (string?)null,
            model = "dall-e-3",
            defaultSize = "1024x1024",
            defaultQuality = "medium",
        });

        var updated = await GetAsync(admin);
        updated.GetProperty("model").GetString().ShouldBe("dall-e-3");
        updated.GetProperty("keySet").GetBoolean().ShouldBeTrue();
        updated.GetProperty("keyLast4").GetString().ShouldBe("3444");

        // Secret is listed in IKnownSecrets
        var secretProvider = f.Host.Services.GetServices<IKnownSecrets>().OfType<ImageGenKeySecret>().Single();
        var known = await secretProvider.ListAsync(CancellationToken.None);
        known.ShouldContain(OpenAiKey);

        // Switching to Gemini without a key is refused (400), and response never echoes key
        var bad = await PutAsync(admin, new { kind = "gemini", apiKey = "" }, 400);
        bad.ShouldNotContain(OpenAiKey);

        // Switch to Gemini with new key
        await PutAsync(admin, new
        {
            kind = "gemini",
            apiKey = GeminiKey,
            model = "gemini-2.5-flash-image",
            defaultSize = "1024x1024",
            defaultQuality = "auto",
        });
        var gemView = await GetAsync(admin);
        gemView.GetProperty("kind").GetString().ShouldBe("gemini");
        gemView.GetProperty("keyLast4").GetString().ShouldBe("7888");
        gemView.ToString().ShouldNotContain(GeminiKey);

        // Turn off deletes setting
        await PutAsync(admin, new { kind = "off" });
        (await GetAsync(admin)).GetProperty("kind").GetString().ShouldBe("off");
    }

    [Fact]
    public async Task admin_image_gen_validation_refuses_bad_inputs()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;

        await PutAsync(admin, new { kind = "bogus" }, 400);
        await PutAsync(admin, new { kind = "openai", apiKey = "short" }, 400);
        await PutAsync(admin, new { kind = "openai", apiKey = "has space 1234" }, 400);
        await PutAsync(admin, new { kind = "openai-custom", url = "ftp://bad.example" }, 400);
        await PutAsync(admin, new { kind = "openai-custom", url = "https://user:pass@bad.example/v1" }, 400);
        await PutAsync(admin, new { kind = "gemini", apiKey = GeminiKey, model = "../escape" }, 400);
        await PutAsync(admin, new { kind = "openai", apiKey = OpenAiKey, defaultSize = "999x999" }, 400);
        await PutAsync(admin, new { kind = "openai", apiKey = OpenAiKey, defaultQuality = "ultra" }, 400);
        await PutAsync(admin, new { kind = "provider", provider = "does-not-exist" }, 400);
    }

    [Fact]
    public async Task admin_image_gen_test_endpoint_returns_metrics_and_scrubs_keys()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;

        f.ImageGen.Serve(TestImageGen.OpenAiB64Fixture);
        var okResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new
            {
                kind = "openai",
                apiKey = OpenAiKey,
                model = "gpt-image-1",
                defaultSize = "1024x1024",
                defaultQuality = "low",
            }).ToUrl(TestRoute);
            s.StatusCodeShouldBe(200);
        });
        var okJson = JsonDocument.Parse(await okResp.ReadAsTextAsync()).RootElement;
        okJson.GetProperty("ok").GetBoolean().ShouldBeTrue();
        okJson.GetProperty("imageBytes").GetInt32().ShouldBe(TestImageGen.PngBytes.Length);
        okJson.GetProperty("mediaType").GetString().ShouldBe("image/png");

        f.ImageGen.Status(HttpStatusCode.Unauthorized, $$$"""{"error":{"message":"Rejected {{{OpenAiKey}}}"}}""");
        var failResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new
            {
                kind = "openai",
                apiKey = OpenAiKey,
                model = "gpt-image-1",
            }).ToUrl(TestRoute);
            s.StatusCodeShouldBe(200);
        });
        var failText = await failResp.ReadAsTextAsync();
        failText.ShouldNotContain(OpenAiKey);
        var failJson = JsonDocument.Parse(failText).RootElement;
        failJson.GetProperty("ok").GetBoolean().ShouldBeFalse();
        failJson.GetProperty("statusCode").GetInt32().ShouldBe(401);
        failJson.GetProperty("error").GetString()!.ShouldContain("[redacted]");
    }

    [Fact]
    public async Task generate_image_tool_is_gated_when_off_and_attaches_inline_artifact_when_configured()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [ImageGenSetting.ToolName]);
        var (admin, outsider, thread) = (fam.Jeff, fam.Gus, fam.GThread);

        // When image gen is off, generate_image is NOT offered to the model
        f.Model.Script();
        f.Model.Reply = _ => "not offered";
        await f.PostAndWaitAsync(admin, thread, "@jules draw a cat");
        f.Model.OfferedTools[^1].Select(t => t.Name).ShouldNotContain(ImageGenSetting.ToolName);

        // Configure OpenAI image gen
        await PutAsync(admin, new
        {
            kind = "openai",
            apiKey = OpenAiKey,
            model = "gpt-image-1",
            defaultSize = "1024x1024",
            defaultQuality = "auto",
        });

        // Script a tool call to generate_image
        f.ImageGen.Serve(TestImageGen.OpenAiB64Fixture);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("img-1", ImageGenSetting.ToolName, JsonSerializer.Serialize(new { prompt = "a blue circle" }))]));
        f.Model.Reply = _ => "Here is your image!";

        await f.PostAndWaitAsync(admin, thread, "@jules draw a blue circle");
        f.Model.OfferedTools[^1].Select(t => t.Name).ShouldContain(ImageGenSetting.ToolName);

        var events = await f.ThreadEventsAsync(thread);
        var completed = events.OfType<ToolCallCompleted>().Single(c => c.CallId == "img-1");
        completed.Outcome.ShouldBe(ToolOutcome.Succeeded);

        var part = events.OfType<TurnPartAdded>().Single(p => p.Kind == TurnPartKinds.File);
        var filePart = FilePartData.TryParse(part.DataJson).ShouldNotBeNull();
        filePart.MediaType.ShouldBe("image/png");
        filePart.Display.ShouldBe(FileDisplay.Image);
        filePart.Provenance.ShouldBe(FileProvenance.GeneratedBy(ImageGenSetting.ToolName));
        filePart.Title.ShouldEndWith(".png");

        // Room member can fetch the generated PNG; non-member gets 404
        var fetched = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url($"/api/threads/{thread}/artifacts/{filePart.ArtifactId}");
            s.StatusCodeShouldBe(200);
            s.ContentTypeShouldBe("image/png");
        });
        using var ms = new MemoryStream();
        await fetched.Context.Response.Body.CopyToAsync(ms);
        ms.ToArray().ShouldBe(TestImageGen.PngBytes);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(outsider);
            s.Get.Url($"/api/threads/{thread}/artifacts/{filePart.ArtifactId}");
            s.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task generate_image_refuses_prompt_carrying_secret_and_supports_provider_reuse()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [ImageGenSetting.ToolName]);
        var (admin, thread) = (fam.Jeff, fam.GThread);

        // Add an OpenAI-compatible provider and point ImageGen at it
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { kind = "openai-compatible", baseUrl = "https://provider.test/v1", apiKey = OpenAiKey })
                .ToUrl("/api/admin/providers/img-prov");
            s.StatusCodeShouldBe(204);
        });
        await PutAsync(admin, new
        {
            kind = "provider",
            provider = "img-prov",
            model = "gpt-image-1",
            defaultSize = "1024x1024",
            defaultQuality = "auto",
        });

        // Prompt containing the key is refused before any HTTP request is sent
        f.Model.Script(new FakeStep(Calls: [new FakeCall("img-leak", ImageGenSetting.ToolName, JsonSerializer.Serialize(new { prompt = $"draw {OpenAiKey}" }))]));
        f.Model.Reply = _ => "could not draw";
        await f.PostAndWaitAsync(admin, thread, "@jules leak test");

        f.ImageGen.Requests.ShouldBeEmpty();
        var events = await f.ThreadEventsAsync(thread);
        events.OfType<ToolCallCompleted>().Single(c => c.CallId == "img-leak").Outcome.ShouldBe(ToolOutcome.Failed);
    }

    private async Task LinkChatGptAccountAsync(Guid admin, string name = "chatgpt")
    {
        f.ChatGptAuth.Approved = true;
        var start = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url($"/api/admin/providers/{name}/chatgpt-sign-in");
            s.StatusCodeShouldBe(200);
        });
        var signInId = JsonDocument.Parse(await start.ReadAsTextAsync()).RootElement.GetProperty("signInId").GetString();
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        var check = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url($"/api/admin/providers/{name}/chatgpt-sign-in/{signInId}/check");
            s.StatusCodeShouldBe(200);
        });
        JsonDocument.Parse(await check.ReadAsTextAsync()).RootElement.GetProperty("state").GetString().ShouldBe("done");
    }

    [Fact]
    public async Task chatgpt_account_auto_default_enables_image_gen_and_explicit_off_suppresses_it()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [ImageGenSetting.ToolName]);
        var (admin, thread) = (fam.Jeff, fam.GThread);

        var before = await GetAsync(admin);
        before.GetProperty("kind").GetString().ShouldBe("off");
        before.GetProperty("chatGptAvailable").GetBoolean().ShouldBeFalse();
        before.GetProperty("usingChatGptDefault").GetBoolean().ShouldBeFalse();

        await LinkChatGptAccountAsync(admin);

        // Auto-default kicks in immediately on GET /api/admin/image-gen and /api/admin/tools
        var autoView = await GetAsync(admin);
        autoView.GetProperty("kind").GetString().ShouldBe(ImageGenSetting.ChatGptAccount);
        autoView.GetProperty("model").GetString().ShouldBe(ImageGenSetting.DefaultChatGptModel);
        autoView.GetProperty("chatGptAvailable").GetBoolean().ShouldBeTrue();
        autoView.GetProperty("usingChatGptDefault").GetBoolean().ShouldBeTrue();

        var toolsResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/tools");
            s.StatusCodeShouldBe(200);
        });
        var toolsJson = JsonDocument.Parse(await toolsResp.ReadAsTextAsync()).RootElement;
        var imgTool = toolsJson.EnumerateArray().Single(t => t.GetProperty("name").GetString() == ImageGenSetting.ToolName);
        imgTool.GetProperty("note").ValueKind.ShouldBe(JsonValueKind.Null);

        // Test endpoint works for chatgpt-account and scrubs access token on error
        f.ImageGen.Serve(TestImageGen.OpenAiB64Fixture);
        var testOk = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { kind = "chatgpt-account", model = "gpt-image-2.5", defaultSize = "1024x1024", defaultQuality = "auto" }).ToUrl(TestRoute);
            s.StatusCodeShouldBe(200);
        });
        var testOkJson = JsonDocument.Parse(await testOk.ReadAsTextAsync()).RootElement;
        testOkJson.GetProperty("ok").GetBoolean().ShouldBeTrue();

        var activeToken = f.ChatGptAuth.Issued.Last().Access;
        f.ImageGen.Status(HttpStatusCode.BadRequest, $"rejected {activeToken}");
        var testFail = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { kind = "chatgpt-account", model = "gpt-image-2.5", defaultSize = "1024x1024", defaultQuality = "auto" }).ToUrl(TestRoute);
            s.StatusCodeShouldBe(200);
        });
        var testFailJson = JsonDocument.Parse(await testFail.ReadAsTextAsync()).RootElement;
        testFailJson.GetProperty("ok").GetBoolean().ShouldBeFalse();
        testFailJson.GetProperty("error").GetString()!.ShouldNotContain(activeToken);
        testFailJson.GetProperty("error").GetString()!.ShouldContain("[redacted]");

        // Agent gets generate_image automatically and executes it against ChatGPT endpoint
        f.ImageGen.Reset();
        f.ImageGen.Serve(TestImageGen.OpenAiB64Fixture);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("img-cgpt", ImageGenSetting.ToolName, JsonSerializer.Serialize(new { prompt = "a pine tree" }))]));
        f.Model.Reply = _ => "Here is your pine tree!";

        await f.PostAndWaitAsync(admin, thread, "@jules draw a pine tree");
        f.Model.OfferedTools[^1].Select(t => t.Name).ShouldContain(ImageGenSetting.ToolName);

        var sent = f.ImageGen.Requests.Last();
        sent.Url.ShouldBe(ImageGenSetting.DefaultChatGptImagesUrl);
        sent.Headers["Authorization"].ShouldBe($"Bearer {activeToken}");
        sent.Headers["OpenAI-Beta"].ShouldBe("responses=experimental");
        sent.Headers["originator"].ShouldBe("codex_cli_rs");
        sent.Headers.ContainsKey("chatgpt-account-id").ShouldBeTrue();

        var events = await f.ThreadEventsAsync(thread);
        events.OfType<ToolCallCompleted>().Single(c => c.CallId == "img-cgpt").Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Explicit turn-off stores Disabled = true and suppresses auto-default
        await PutAsync(admin, new { kind = "off" });
        var offView = await GetAsync(admin);
        offView.GetProperty("kind").GetString().ShouldBe("off");
        offView.GetProperty("chatGptAvailable").GetBoolean().ShouldBeTrue();
        offView.GetProperty("usingChatGptDefault").GetBoolean().ShouldBeFalse();

        var toolsAfterOff = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/tools");
            s.StatusCodeShouldBe(200);
        });
        var imgToolOff = JsonDocument.Parse(await toolsAfterOff.ReadAsTextAsync()).RootElement
            .EnumerateArray().Single(t => t.GetProperty("name").GetString() == ImageGenSetting.ToolName);
        imgToolOff.GetProperty("note").GetString().ShouldBe(AdminToolsEndpoint.ImageGenNotSetUp);

        f.Model.Reply = _ => "cannot draw";
        await f.PostAndWaitAsync(admin, thread, "@jules draw again");
        f.Model.OfferedTools[^1].Select(t => t.Name).ShouldNotContain(ImageGenSetting.ToolName);
    }

    [Fact]
    public async Task chatgpt_account_401_triggers_refresh_and_retries_once()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [ImageGenSetting.ToolName]);
        var admin = fam.Jeff;
        await LinkChatGptAccountAsync(admin);

        var firstToken = f.ChatGptAuth.Issued.Last().Access;
        var attempts = 0;
        f.ImageGen.Respond((_, _) =>
        {
            attempts++;
            return Task.FromResult(attempts == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new System.Net.Http.StringContent("""{"error":"expired"}""", System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(TestImageGen.OpenAiB64Fixture, System.Text.Encoding.UTF8, "application/json") });
        });

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { kind = "chatgpt-account", model = "gpt-image-2.5", defaultSize = "1024x1024", defaultQuality = "auto" }).ToUrl(TestRoute);
            s.StatusCodeShouldBe(200);
        });
        var json = JsonDocument.Parse(await res.ReadAsTextAsync()).RootElement;
        json.GetProperty("ok").GetBoolean().ShouldBeTrue();

        attempts.ShouldBe(2);
        f.ChatGptAuth.Refreshes.ShouldBe(1);
        var refreshedToken = f.ChatGptAuth.Issued.Last().Access;
        refreshedToken.ShouldNotBe(firstToken);

        var reqs = f.ImageGen.Requests.ToArray();
        reqs.Length.ShouldBe(2);
        reqs[0].Headers["Authorization"].ShouldBe($"Bearer {firstToken}");
        reqs[1].Headers["Authorization"].ShouldBe($"Bearer {refreshedToken}");
    }
}
