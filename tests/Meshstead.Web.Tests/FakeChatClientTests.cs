using Microsoft.Extensions.AI;

namespace Meshstead.Web.Tests;

public class FakeChatClientTests
{
    private static readonly ChatMessage[] Hi = [new(ChatRole.User, "hi")];

    private static async Task<List<ChatResponseUpdate>> StreamAsync(FakeChatClient fake)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in fake.GetStreamingResponseAsync(Hi)) updates.Add(u);
        return updates;
    }

    [Fact]
    public async Task scripted_step_streams_text_then_calls_then_usage()
    {
        var fake = new FakeChatClient();
        fake.Script(new FakeStep("thinking", [new FakeCall("c1", "echo_tool", """{"text":"hi"}""")], InputTokens: 120, OutputTokens: 7, CachedInputTokens: 100));

        var updates = await StreamAsync(fake);

        string.Concat(updates.Select(u => u.Text)).ShouldBe("thinking");
        var call = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().ShouldHaveSingleItem();
        call.CallId.ShouldBe("c1");
        call.Name.ShouldBe("echo_tool");
        call.Arguments!["text"]!.ToString().ShouldBe("hi");
        var usage = updates[^1].Contents.OfType<UsageContent>().ShouldHaveSingleItem().Details;
        usage.InputTokenCount.ShouldBe(120);
        usage.OutputTokenCount.ShouldBe(7);
        usage.CachedInputTokenCount.ShouldBe(100);
    }

    [Fact]
    public async Task scripted_steps_are_used_in_order_then_reply_takes_over()
    {
        var fake = new FakeChatClient { Reply = _ => "fallback" };
        fake.Script(new FakeStep("one"), new FakeStep("two"));

        string.Concat((await StreamAsync(fake)).Select(u => u.Text)).ShouldBe("one");
        (await fake.GetResponseAsync(Hi)).Text.ShouldBe("two");
        string.Concat((await StreamAsync(fake)).Select(u => u.Text)).ShouldBe("fallback");
        fake.Calls.Count.ShouldBe(3);
    }

    [Fact]
    public async Task a_held_call_says_it_was_made_and_waits_for_its_release_while_the_others_do_not()
    {
        var fake = new FakeChatClient();
        fake.Script(new FakeStep("one"), new FakeStep("two"), new FakeStep("three"));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.HoldCall(2, reached, release);

        (await fake.GetResponseAsync(Hi)).Text.ShouldBe("one");
        reached.Task.IsCompleted.ShouldBeFalse("the first call is not the held one");
        var second = StreamAsync(fake);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        second.IsCompleted.ShouldBeFalse("the held call waits for its release");
        release.SetResult();
        string.Concat((await second).Select(u => u.Text)).ShouldBe("two");
        (await fake.GetResponseAsync(Hi)).Text.ShouldBe("three");
    }

    [Fact]
    public async Task unparseable_arguments_surface_as_an_exception_on_the_call()
    {
        var fake = new FakeChatClient();
        fake.Script(new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"hi""")]));

        var call = (await StreamAsync(fake)).SelectMany(u => u.Contents).OfType<FunctionCallContent>().ShouldHaveSingleItem();

        call.Arguments.ShouldBeNull();
        call.Exception.ShouldBeOfType<System.Text.Json.JsonException>();
    }

    [Fact]
    public async Task scripted_throw_is_thrown()
    {
        var fake = new FakeChatClient();
        fake.Script(new FakeStep(Throw: new HttpRequestException("boom")));
        (await Should.ThrowAsync<HttpRequestException>(() => StreamAsync(fake))).Message.ShouldBe("boom");
    }

    [Fact]
    public async Task a_step_without_counts_reports_no_usage_and_offered_tools_are_recorded()
    {
        var fake = new FakeChatClient();
        fake.Script(new FakeStep("plain"));
        var tool = AIFunctionFactory.Create(() => "x", "echo_tool", "d");

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in fake.GetStreamingResponseAsync(Hi, new ChatOptions { Tools = [tool] })) updates.Add(u);

        updates.SelectMany(u => u.Contents).OfType<UsageContent>().ShouldBeEmpty();
        fake.OfferedTools.ShouldHaveSingleItem().ShouldHaveSingleItem().Name.ShouldBe("echo_tool");
    }

    [Fact]
    public async Task a_scripted_step_leaves_throw_after_chunks_for_the_next_unscripted_call()
    {
        var fake = new FakeChatClient { Reply = _ => "abcdef", ThrowAfterChunks = 0 };
        fake.Script(new FakeStep("scripted"));

        string.Concat((await StreamAsync(fake)).Select(u => u.Text)).ShouldBe("scripted");
        await Should.ThrowAsync<HttpRequestException>(() => StreamAsync(fake));
    }

    [Fact]
    public async Task a_scripted_non_streaming_call_with_tools_takes_one_step_and_is_recorded_once()
    {
        var fake = new FakeChatClient();
        fake.Script(new FakeStep("one"), new FakeStep("two"));
        var tool = AIFunctionFactory.Create(() => "x", "echo_tool", "d");

        (await fake.GetResponseAsync(Hi, new ChatOptions { Tools = [tool] })).Text.ShouldBe("one");
        (await fake.GetResponseAsync(Hi)).Text.ShouldBe("two");
        fake.Calls.Count.ShouldBe(2);
        fake.OfferedTools.Count.ShouldBe(2);
    }

    [Fact]
    public async Task the_finish_reason_rides_on_the_last_update()
    {
        var fake = new FakeChatClient();
        fake.Script(new FakeStep(Calls: [new FakeCall("c1", "echo_tool", "{}")], Finish: ChatFinishReason.Length), new FakeStep("x", Finish: ChatFinishReason.Length));

        (await StreamAsync(fake))[^1].FinishReason.ShouldBe(ChatFinishReason.Length);
        (await fake.GetResponseAsync(Hi)).FinishReason.ShouldBe(ChatFinishReason.Length);
    }

    [Fact]
    public async Task reset_clears_the_script()
    {
        var fake = new FakeChatClient();
        fake.Script(new FakeStep("scripted"));
        fake.Reset();
        string.Concat((await StreamAsync(fake)).Select(u => u.Text)).ShouldBe("ok");
    }

    /// <summary>
    /// Under OwnCallsOnly the fake takes back a call it made, with no reasoning beside it, and refuses a request holding one it never made,
    /// streamed or not, after recording it and before taking a scripted step; Reset turns the rule off.
    /// </summary>
    [Fact]
    public async Task own_calls_only_takes_back_its_own_calls_and_refuses_any_other()
    {
        var fake = new FakeChatClient { OwnCallsOnly = true };
        fake.Script(new FakeStep(Calls: [new FakeCall("c1", "echo_tool", "{}")]));
        await StreamAsync(fake);
        static ChatMessage[] Back(string id) =>
        [
            .. Hi,
            new(ChatRole.Assistant, [new FunctionCallContent(id, "echo_tool", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent(id, "out")]),
        ];

        (await fake.GetResponseAsync(Back("c1"))).Text.ShouldBe("ok");
        fake.Script(new FakeStep("kept"));
        (await Should.ThrowAsync<InvalidOperationException>(() => fake.GetResponseAsync(Back("job_check_1"))))
            .Message.ShouldContain(FakeChatClient.ForeignCallRefusal);
        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in fake.GetStreamingResponseAsync(Back("job_check_1"))) { }
        });
        fake.Calls.Count.ShouldBe(4, "a refused request still reached the provider");
        (await fake.GetResponseAsync(Hi)).Text.ShouldBe("kept", "a refused request, streamed or not, uses up no scripted step");

        fake.Reset();
        (await fake.GetResponseAsync(Back("job_check_1"))).Text.ShouldBe("ok");
    }
}
