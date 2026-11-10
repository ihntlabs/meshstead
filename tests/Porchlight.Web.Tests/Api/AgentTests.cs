using Microsoft.Extensions.AI;
using Porchlight.Agents;
using Porchlight.Providers;

namespace Porchlight.Web.Tests.Api;

[Collection("porchlight")]
public class AgentTests(PorchlightFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static object Jules(string id = "jules", string provider = "echo") =>
        new { id, displayName = "Jules", soul = "# Jules\nWarm and direct.", provider, model = "echo-1" };

    [Fact]
    public async Task admin_creates_agent()
    {
        var setup = await f.SetupCircleAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });

        await using var q = f.Query();
        var agent = await q.LoadAsync<AgentDefinition>("jules");
        agent.ShouldNotBeNull();
        agent.DisplayName.ShouldBe("Jules");
        agent.Soul.ShouldContain("Warm and direct.");
        agent.Provider.ShouldBe("echo");
        agent.Model.ShouldBe("echo-1");
        (await q.Query<Porchlight.Circles.Circle>().SingleAsync()).Id.ShouldBe(agent.CircleId);
    }

    [Fact]
    public async Task duplicate_agent_is_409()
    {
        var setup = await f.SetupCircleAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(409); });
    }

    [Theory]
    [InlineData("Jules!")]
    [InlineData("j")]
    [InlineData("Jules")]
    [InlineData("")]
    public async Task agent_slug_validated(string id)
    {
        var setup = await f.SetupCircleAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules(id)).ToUrl("/api/agents"); s.StatusCodeShouldBe(400); });
    }

    [Fact]
    public async Task unknown_provider_rejected()
    {
        var setup = await f.SetupCircleAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules(provider: "nope")).ToUrl("/api/agents"); s.StatusCodeShouldBe(400); });
        await using var q = f.Query();
        (await q.LoadAsync<AgentDefinition>("jules")).ShouldBeNull();
    }

    [Fact]
    public async Task member_cannot_edit_agent()
    {
        var setup = await f.SetupCircleAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await f.Host.Scenario(s => { s.AsPerson(amanda.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.Put.Json(new { displayName = "Hacked", soul = "evil", provider = "echo", model = "x" }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(403);
        });
        await using var q = f.Query();
        (await q.LoadAsync<AgentDefinition>("jules"))!.DisplayName.ShouldBe("Jules");
    }

    [Fact]
    public async Task admin_edits_agent()
    {
        var setup = await f.SetupCircleAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules II", soul = "new soul", provider = "echo", model = "echo-2" }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "X", soul = "x", provider = "echo", model = "x" }).ToUrl("/api/agents/nobody");
            s.StatusCodeShouldBe(404);
        });
        await using var q = f.Query();
        var agent = (await q.LoadAsync<AgentDefinition>("jules"))!;
        agent.DisplayName.ShouldBe("Jules II");
        agent.Soul.ShouldBe("new soul");
        agent.Model.ShouldBe("echo-2");
    }

    [Fact]
    public async Task member_list_hides_soul()
    {
        var setup = await f.SetupCircleAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });

        var asMember = await (await f.Host.Scenario(s => { s.AsPerson(amanda.PersonId); s.Get.Url("/api/agents"); })).ReadAsTextAsync();
        asMember.ShouldContain("\"id\":\"jules\"");
        asMember.ShouldContain("\"displayName\":\"Jules\"");
        asMember.ShouldNotContain("Warm and direct");
        asMember.ShouldNotContain("soul");

        var asAdmin = await (await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Get.Url("/api/agents"); })).ReadAsTextAsync();
        asAdmin.ShouldContain("Warm and direct");
    }
}

public class ProviderFactoryTests
{
    private static OpenAiCompatibleClientFactory Factory() => new(new Dictionary<string, ProviderSettings>
    {
        ["echo"] = new("echo", null, null),
        ["deepseek"] = new("openai-compatible", "https://api.deepseek.example/v1", "sk-test"),
        ["weird"] = new("carrier-pigeon", null, null),
    });

    private static AgentDefinition Agent(string provider) =>
        new() { Id = "jules", DisplayName = "Jules", Provider = provider, Model = "m" };

    [Fact]
    public async Task factory_builds_echo_client()
    {
        var client = Factory().Create(Agent("echo"));
        var text = "";
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            text += update.Text;
        text.ShouldBe("echo: hi");
    }

    [Fact]
    public void factory_builds_openai_compatible_client()
    {
        var client = Factory().Create(Agent("deepseek"));
        client.GetService<ChatClientMetadata>()!.ProviderUri.ShouldBe(new Uri("https://api.deepseek.example/v1"));
    }

    [Fact]
    public void factory_knows_only_configured_supported_providers()
    {
        var factory = Factory();
        factory.HasProvider("echo").ShouldBeTrue();
        factory.HasProvider("deepseek").ShouldBeTrue();
        factory.HasProvider("weird").ShouldBeFalse();
        factory.HasProvider("nope").ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => factory.Create(Agent("nope")));
    }
}
