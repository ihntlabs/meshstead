using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Meshstead.Agents;
using Meshstead.Providers;

namespace Meshstead.Core.Tests;

/// <summary>A step's reasoning goes back to the provider as <c>reasoning_content</c> on its assistant message, as DeepSeek's thinking mode asks.</summary>
public class ReasoningReplayTests
{
    private const string Answer = """
        {"id":"x","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"done"}}]}
        """;

    [Fact]
    public async Task a_steps_reasoning_goes_back_as_reasoning_content()
    {
        var (client, handler) = await ClientAsync();
        await client.GetResponseAsync(History(withReasoning: true), new ChatOptions { Tools = [Terminal] });
        Assistant(handler).GetProperty("reasoning_content").GetString().ShouldBe("checked the socket");
    }

    [Fact]
    public async Task a_step_with_no_reasoning_sends_no_reasoning_field()
    {
        var (client, handler) = await ClientAsync();
        await client.GetResponseAsync(History(withReasoning: false), new ChatOptions { Tools = [Terminal] });
        Assistant(handler).TryGetProperty("reasoning_content", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Encrypted_reasoning_is_not_replayed_to_deepseek()
    {
        var (client, handler) = await ClientAsync();
        await client.GetResponseAsync(
        [
            new(ChatRole.User, "is podman there?"),
            new(ChatRole.Assistant, [new TextReasoningContent("s") { ProtectedData = "blob" }, new FunctionCallContent("c1", "terminal", new Dictionary<string, object?> { ["command"] = "ls" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "exit code 0")]),
        ], new ChatOptions { Tools = [Terminal] });
        Assistant(handler).TryGetProperty("reasoning_content", out _).ShouldBeFalse();
    }

    private static readonly AITool Terminal = AIFunctionFactory.Create((string command) => command, "terminal");

    private static List<ChatMessage> History(bool withReasoning)
    {
        List<AIContent> said = [new TextContent("Checking.")];
        if (withReasoning) said.Insert(0, new TextReasoningContent("checked the socket"));
        said.Add(new FunctionCallContent("c1", "terminal", new Dictionary<string, object?> { ["command"] = "ls" }));
        return
        [
            new(ChatRole.User, "is podman there?"),
            new(ChatRole.Assistant, said),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "exit code 0")]),
        ];
    }

    private static JsonElement Assistant(Capture handler) =>
        handler.Body!.RootElement.GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("role").GetString() == "assistant");

    private static async Task<(IChatClient, Capture)> ClientAsync()
    {
        var handler = new Capture();
        var configured = new Dictionary<string, ProviderSettings> { ["halo"] = new(ProviderKinds.OpenAiCompatible, "http://halo.test/v1", "sk-test-0123456789abcdef") };
        var factory = new OpenAiCompatibleClientFactory(new ProviderDirectory(configured, null!, null!), new HttpClient(handler));
        var client = await factory.CreateAsync(new AgentDefinition { Id = "a", DisplayName = "A", Provider = "halo", Model = "m" }, CancellationToken.None);
        return (client, handler);
    }

    /// <summary>Keeps the request's JSON and answers with one plain completion.</summary>
    private sealed class Capture : HttpMessageHandler
    {
        public JsonDocument? Body;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer, Encoding.UTF8, "application/json") };
        }
    }
}
