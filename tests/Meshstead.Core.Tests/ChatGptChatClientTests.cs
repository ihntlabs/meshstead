using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Meshstead.Providers;
using Meshstead.Providers.ChatGpt;

namespace Meshstead.Core.Tests;

/// <summary>The ChatGPT-account client against a canned Codex endpoint: always streamed, account headers, one refresh on a 401, and every terminal failure an error.</summary>
public class ChatGptChatClientTests
{
    private const string Access = "access-token-0123456789abcdef";
    private const string Fresh = "fresh-access-token-0123456789";
    private const string Account = "acct-0123456789";

    [Fact]
    public async Task Non_streaming_call_is_sent_as_a_stream_and_assembled()
    {
        var fake = new FakeCodex(Ok(TextEvents("hello there")));
        var response = await Client(fake).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        fake.Requests[0].Body.RootElement.GetProperty("stream").GetBoolean().ShouldBeTrue();
        response.Text.ShouldBe("hello there");
    }

    [Fact]
    public async Task Request_carries_the_account_headers_and_response_options()
    {
        var fake = new FakeCodex(Ok(TextEvents("ok")));
        await Client(fake).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        var r = fake.Requests[0];
        r.Uri.ShouldBe("https://chatgpt.com/backend-api/codex/responses");
        r.Headers["Authorization"].ShouldBe("Bearer " + Access);
        r.Headers["chatgpt-account-id"].ShouldBe(Account);
        r.Headers["OpenAI-Beta"].ShouldBe("responses=experimental");
        r.Headers["originator"].ShouldBe("codex_cli_rs");
        r.Body.RootElement.GetProperty("store").GetBoolean().ShouldBeFalse();
        r.Body.RootElement.GetProperty("include").EnumerateArray().Select(e => e.GetString()).ShouldBe(["reasoning.encrypted_content"]);
    }

    [Fact]
    public async Task Unauthorized_refreshes_once_and_retries()
    {
        var first = new ChatGptCredential(Access, Account, Guid.NewGuid());
        var asked = new List<Guid?>();
        var fake = new FakeCodex(Status(401, """{"error":{"message":"expired"}}"""), Ok(TextEvents("ok")));
        var client = new StreamingOnlyChatClient(new ChatGptChatClient("m", (failed, _) =>
        {
            asked.Add(failed);
            return Task.FromResult(failed is null ? first : new ChatGptCredential(Fresh, Account, Guid.NewGuid()));
        }, new HttpClient(fake)));

        (await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")])).Text.ShouldBe("ok");
        asked.ShouldBe([null, first.Revision]);
        fake.Requests[1].Headers["Authorization"].ShouldBe("Bearer " + Fresh);
    }

    [Fact]
    public async Task Usage_limit_fails_without_retry_and_says_when()
    {
        var resets = DateTimeOffset.UtcNow.AddHours(2).AddMinutes(1).ToUnixTimeSeconds();
        var fake = new FakeCodex(Status(429, $$$"""{"error":{"type":"usage_limit_reached","resets_at":{{{resets}}}}}"""));
        var e = await Should.ThrowAsync<ProviderException>(() => Client(fake).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        e.Decision.ShouldBe(ErrorDecision.Fail);
        e.Message.ShouldBe("The ChatGPT account has reached its usage limit. It resets in about 2 hours.");
        fake.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Failure_inside_a_200_stream_is_an_error_not_a_reply()
    {
        var quota = new FakeCodex(Ok([.. PartialCall, """{"type":"error","sequence_number":3,"code":"insufficient_quota","message":"You exceeded your quota.","param":null}"""]));
        var e = await Should.ThrowAsync<ProviderException>(() => Client(quota).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        e.Decision.ShouldBe(ErrorDecision.Fail);
        e.Message.ShouldBe("The ChatGPT account has reached its usage limit.");

        var overloaded = new FakeCodex(Ok([.. PartialCall, RespEvent("response.failed", 3, Response("failed", """ "error":{"code":"server_is_overloaded","message":"Try again."} """))]));
        var e2 = await Should.ThrowAsync<ProviderException>(() => Client(overloaded).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        e2.Decision.ShouldBe(ErrorDecision.Retry);
    }

    [Fact]
    public async Task Incomplete_response_is_a_cut_off()
    {
        var fake = new FakeCodex(Ok([.. TextEvents("partial")[..^1], RespEvent("response.incomplete", 9, Response("incomplete", """ "incomplete_details":{"reason":"max_output_tokens"} """))]));
        var response = await Client(fake).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        response.FinishReason.ShouldBe(ChatFinishReason.Length);
    }

    [Fact]
    public async Task Errors_never_carry_a_token()
    {
        var fake = new FakeCodex(Status(400, $$$"""{"error":{"message":"bad token {{{Access}}} for {{{Account}}}"}}"""));
        var e = await Should.ThrowAsync<ProviderException>(() => Client(fake).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        e.Message.ShouldNotContain(Access);
        e.Message.ShouldNotContain(Account);
    }

    [Fact]
    public async Task System_messages_become_instructions_and_developer_notes()
    {
        var fake = new FakeCodex(Ok(TextEvents("ok")));
        await Client(fake).GetResponseAsync([new(ChatRole.System, "A"), new(ChatRole.User, "U"), new(ChatRole.System, "B")]);
        var body = fake.Requests[0].Body.RootElement;
        body.GetProperty("instructions").GetString().ShouldBe("A");
        var input = body.GetProperty("input").EnumerateArray().ToList();
        input.Select(i => i.GetProperty("role").GetString()).ShouldBe(["user", "developer"]);
        input[1].GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("B");
    }

    [Fact]
    public async Task Reasoning_without_protected_data_is_not_sent()
    {
        var fake = new FakeCodex(Ok(TextEvents("ok")));
        await Client(fake).GetResponseAsync(
        [
            new(ChatRole.User, "hi"),
            new(ChatRole.Assistant, [new TextReasoningContent("x"), new TextContent("hello")]),
            new(ChatRole.User, "again"),
        ]);
        fake.Requests[0].Body.RootElement.GetProperty("input").EnumerateArray()
            .Any(i => i.TryGetProperty("type", out var t) && t.GetString() == "reasoning").ShouldBeFalse();
    }

    [Fact]
    public async Task Two_reasoning_items_stay_apart()
    {
        var fake = new FakeCodex(Ok([.. TwoReasoningItems, .. CallThenComplete]));
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in new ChatGptChatClient("m", (_, _) => Task.FromResult(new ChatGptCredential(Access, Account, Guid.NewGuid())), new HttpClient(fake))
                           .GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            updates.Add(u);

        var items = ReasoningAssembly.Items(updates.SelectMany(u => u.Contents));
        items.Select(r => (r.Id, r.Summary, r.Encrypted)).ShouldBe([("rs_a", "think a", "blob-a"), ("rs_b", "think b", "blob-b")]);

        // A whole response (an optional turn's) keeps them apart too.
        var whole = await Client(new FakeCodex(Ok([.. TwoReasoningItems, .. CallThenComplete]))).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        ReasoningAssembly.Items(whole.Messages.SelectMany(m => m.Contents)).ShouldBe(items);
    }

    [Fact]
    public async Task Second_request_carries_the_reasoning_items()
    {
        var fake = new FakeCodex(Ok(TextEvents("ok")));
        List<AIContent> said = [.. ReasoningAssembly.Contents([new("rs_a", "think a", "blob-a"), new("rs_b", "think b", "blob-b")])];
        said.Add(new FunctionCallContent("call_1", "terminal", new Dictionary<string, object?> { ["command"] = "ls" }));
        await Client(fake).GetResponseAsync(
        [
            new(ChatRole.User, "hi"),
            new(ChatRole.Assistant, said),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", "exit code 0")]),
        ]);

        var reasoning = fake.Requests[0].Body.RootElement.GetProperty("input").EnumerateArray()
            .Where(i => i.TryGetProperty("type", out var t) && t.GetString() == "reasoning").ToList();
        reasoning.Select(r => r.GetProperty("encrypted_content").GetString()).ShouldBe(["blob-a", "blob-b"]);
        reasoning.Select(r => r.GetProperty("id").GetString()).ShouldBe(["rs_a", "rs_b"]);
    }

    private static readonly string[] TwoReasoningItems =
    [
        RespEvent("response.created", 0, Response("in_progress")),
        .. Reasoning(1, 0, "rs_a", "think a", "blob-a"),
        .. Reasoning(6, 1, "rs_b", "think b", "blob-b"),
    ];

    private static string[] Reasoning(int seq, int index, string id, string summary, string blob) =>
    [
        $$$"""{"type":"response.output_item.added","sequence_number":{{{seq}}},"output_index":{{{index}}},"item":{"type":"reasoning","id":"{{{id}}}","summary":[]}}""",
        $$$"""{"type":"response.reasoning_summary_part.added","sequence_number":{{{seq + 1}}},"item_id":"{{{id}}}","output_index":{{{index}}},"summary_index":0,"part":{"type":"summary_text","text":""}}""",
        $$$"""{"type":"response.reasoning_summary_text.delta","sequence_number":{{{seq + 2}}},"item_id":"{{{id}}}","output_index":{{{index}}},"summary_index":0,"delta":"{{{summary}}}"}""",
        $$$"""{"type":"response.reasoning_summary_text.done","sequence_number":{{{seq + 3}}},"item_id":"{{{id}}}","output_index":{{{index}}},"summary_index":0,"text":"{{{summary}}}"}""",
        $$$"""{"type":"response.output_item.done","sequence_number":{{{seq + 4}}},"output_index":{{{index}}},"item":{"type":"reasoning","id":"{{{id}}}","summary":[{"type":"summary_text","text":"{{{summary}}}"}],"encrypted_content":"{{{blob}}}"}}""",
    ];

    private static readonly string[] CallThenComplete =
    [
        """{"type":"response.output_item.added","sequence_number":11,"output_index":2,"item":{"type":"function_call","id":"fc_1","call_id":"c1","name":"terminal","arguments":"","status":"in_progress"}}""",
        """{"type":"response.output_item.done","sequence_number":12,"output_index":2,"item":{"type":"function_call","id":"fc_1","call_id":"c1","name":"terminal","arguments":"{}","status":"completed"}}""",
        RespEvent("response.completed", 13, Response("completed")),
    ];

    // ---- canned endpoint ----

    private static IChatClient Client(FakeCodex fake) =>
        new StreamingOnlyChatClient(new ChatGptChatClient("m",
            (_, _) => Task.FromResult(new ChatGptCredential(Access, Account, Guid.NewGuid())), new HttpClient(fake)));

    private static string RespEvent(string type, int seq, string response) =>
        "{\"type\":\"" + type + "\",\"sequence_number\":" + seq + ",\"response\":" + response + "}";

    private static string Response(string status, string extra = "") =>
        $$$"""{"id":"resp_1","object":"response","created_at":1,"status":"{{{status}}}","model":"m","output":[],"tools":[],"parallel_tool_calls":true,{{{extra}}}}""".Replace(",}", "}");

    private static string[] TextEvents(string text) =>
    [
        RespEvent("response.created", 0, Response("in_progress")),
        """{"type":"response.output_item.added","sequence_number":1,"output_index":0,"item":{"type":"message","id":"msg_1","status":"in_progress","role":"assistant","content":[]}}""",
        $$$"""{"type":"response.output_text.delta","sequence_number":2,"item_id":"msg_1","output_index":0,"content_index":0,"delta":{{{JsonSerializer.Serialize(text)}}}}""",
        $$$"""{"type":"response.output_item.done","sequence_number":3,"output_index":0,"item":{"type":"message","id":"msg_1","status":"completed","role":"assistant","content":[{"type":"output_text","text":{{{JsonSerializer.Serialize(text)}}},"annotations":[]}]}}""",
        RespEvent("response.completed", 4, Response("completed")),
    ];

    private static readonly string[] PartialCall =
    [
        RespEvent("response.created", 0, Response("in_progress")),
        """{"type":"response.output_item.added","sequence_number":1,"output_index":0,"item":{"type":"function_call","id":"fc_1","call_id":"c1","name":"terminal","arguments":"","status":"in_progress"}}""",
        """{"type":"response.function_call_arguments.delta","sequence_number":2,"item_id":"fc_1","output_index":0,"delta":"{\"comm"}""",
    ];

    private static HttpResponseMessage Ok(string[] events)
    {
        var sse = new StringBuilder();
        foreach (var e in events)
            sse.Append("event: ").Append(JsonDocument.Parse(e).RootElement.GetProperty("type").GetString()).Append('\n').Append("data: ").Append(e).Append("\n\n");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse.ToString(), Encoding.UTF8, "text/event-stream") };
    }

    private static HttpResponseMessage Status(int status, string body) =>
        new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record Sent(string Uri, Dictionary<string, string> Headers, JsonDocument Body);

    private sealed class FakeCodex(params HttpResponseMessage[] answers) : HttpMessageHandler
    {
        private int next;
        public List<Sent> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            Requests.Add(new Sent(request.RequestUri!.ToString(), headers, JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct))));
            return answers[next++];
        }
    }
}
