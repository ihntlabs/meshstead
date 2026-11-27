using System.Text;
using Meshstead.Providers;
using Meshstead.Secrets;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Core.Tests;

/// <summary>What a prompt's past calls look like after the prompt check: their arguments by the arguments' rule, never by an answer's views.</summary>
public class SecretScrubbingChatClientTests
{
    private const string Token = "ztk-PLAIN-content-7Qf2Lm9XaB4c";

    [Fact]
    public async Task a_past_calls_arguments_are_shown_by_the_arguments_rule_and_its_text_by_the_answers()
    {
        // A file the agent wrote earlier, holding the held token as base64 wrapped over lines: only a view finds it.
        var wrapped = string.Join("\n", Convert.ToBase64String(Encoding.UTF8.GetBytes(Token)).Chunk(16).Select(c => new string(c)));
        var content = $"config:\n{wrapped}\nend";
        var inner = new Recording();
        var client = SecretScrubbingChatClient.Wrap(inner, [new Held(Token)], NullLogger.Instance);

        await client.GetResponseAsync(
        [
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "write_file", new Dictionary<string, object?> { ["content"] = content })]),
            new ChatMessage(ChatRole.User, content),
        ]);

        var sent = inner.Sent.ShouldNotBeNull();
        sent[0].Contents.OfType<FunctionCallContent>().Single().Arguments!["content"]?.ToString().ShouldBe(content, "the call is shown as it was stored");
        sent[1].Text.ShouldBe(SecretForms.Removed, "the control: the same text as a message, by an answer's views");
    }

    [Fact]
    public async Task Scrubbing_reasoning_keeps_its_encrypted_part()
    {
        var inner = new Recording();
        var client = SecretScrubbingChatClient.Wrap(inner, [new Held(Token)], NullLogger.Instance);
        var reasoning = new TextReasoningContent($"the token is {Token}")
        {
            ProtectedData = "blob",
            AdditionalProperties = new AdditionalPropertiesDictionary { ["reasoningItemId"] = "rs_a" },
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.Assistant, [reasoning, new FunctionCallContent("c1", "t")])]);

        var sent = inner.Sent.ShouldNotBeNull()[0].Contents.OfType<TextReasoningContent>().Single();
        sent.Text.ShouldNotContain(Token);
        sent.ProtectedData.ShouldBe("blob");
        sent.AdditionalProperties!["reasoningItemId"].ShouldBe("rs_a");
    }

    private sealed class Held(string secret) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([secret]);
    }

    private sealed class Recording : IChatClient
    {
        public List<ChatMessage>? Sent { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Sent = [.. messages];
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
