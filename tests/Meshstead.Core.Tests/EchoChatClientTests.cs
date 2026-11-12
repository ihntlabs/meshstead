using System.Text.Json;
using Microsoft.Extensions.AI;
using Meshstead.Providers;

namespace Meshstead.Core.Tests;

/// <summary>The dev provider: echoes the last user message, asks for a call on <c>!tool</c>, and echoes a tool result.</summary>
public class EchoChatClientTests
{
    private static readonly EchoChatClient Echo = new();

    private static ChatOptions Offering(params string[] names) => new()
    {
        Tools = [.. names.Select(n => (AITool)AIFunctionFactory.CreateDeclaration(n, n, JsonDocument.Parse("{}").RootElement.Clone()))],
    };

    private static List<ChatMessage> Said(string text) => [new(ChatRole.System, "soul"), new(ChatRole.User, text)];

    [Fact]
    public async Task a_tool_command_for_an_offered_tool_asks_for_that_one_call()
    {
        var response = await Echo.GetResponseAsync(Said("""[Jeff] look this up !tool echo_tool {"text":"hi"}"""), Offering("echo_tool"));

        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldHaveSingleItem();
        call.Name.ShouldBe("echo_tool");
        call.CallId.ShouldStartWith("echo-");
        call.Exception.ShouldBeNull();
        call.Arguments.ShouldNotBeNull()["text"]!.ToString().ShouldBe("hi");
    }

    [Fact]
    public async Task a_tool_that_is_not_offered_gets_no_call()
    {
        var response = await Echo.GetResponseAsync(Said("""[Jeff] !tool danger_tool {}"""), Offering("echo_tool"));

        response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldBeEmpty();
        response.Text.ShouldBe("""echo: [Jeff] !tool danger_tool {}""");
    }

    [Fact]
    public async Task bad_json_is_a_call_with_an_exception()
    {
        var response = await Echo.GetResponseAsync(Said("""[Jeff] !tool echo_tool {"text":"hi"""), Offering("echo_tool"));

        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldHaveSingleItem();
        call.Exception.ShouldNotBeNull();
        call.Arguments.ShouldBeNull();
    }

    [Fact]
    public async Task a_tool_result_last_is_echoed()
    {
        var messages = Said("""[Jeff] !tool echo_tool {"text":"hi"}""");
        messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("echo-1", "echo_tool")]));
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("echo-1", "the result")]));

        var response = await Echo.GetResponseAsync(messages, Offering("echo_tool"));

        response.Text.ShouldBe("echo: the result");
        response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldBeEmpty();
    }

    [Fact]
    public async Task system_notes_after_the_conversation_do_not_hide_what_it_ends_with()
    {
        // The per-turn "This turn" note (and a step-limit note) are system messages after the last real message.
        var messages = Said("""[Jeff] !tool echo_tool {"text":"hi"}""");
        messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("echo-1", "echo_tool")]));
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("echo-1", "the result")]));
        messages.Add(new ChatMessage(ChatRole.System, "## This turn\nYou are talking with Jeff."));

        var response = await Echo.GetResponseAsync(messages, Offering("echo_tool"));

        response.Text.ShouldBe("echo: the result");
        response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldBeEmpty();

        // And a plain message followed by the note still echoes that message, not the note.
        (await Echo.GetResponseAsync([.. Said("[Jeff] hello"), new ChatMessage(ChatRole.System, "## This turn\nx")], null)).Text.ShouldBe("echo: [Jeff] hello");
    }

    [Fact]
    public async Task streaming_a_call_finishes_with_tool_calls()
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in Echo.GetStreamingResponseAsync(Said("""[Jeff] !tool echo_tool {"text":"hi"}"""), Offering("echo_tool")))
            updates.Add(u);

        var response = updates.ToChatResponse();
        response.FinishReason.ShouldBe(ChatFinishReason.ToolCalls);
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldHaveSingleItem();
        call.Name.ShouldBe("echo_tool");
        call.CallId.ShouldStartWith("echo-");
        response.Text.ShouldBeEmpty();
    }
}
