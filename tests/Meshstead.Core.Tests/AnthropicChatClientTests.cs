using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Providers.Anthropic;
using Meshstead.Providers.ChatGpt;
using Meshstead.Rooms;
using Microsoft.Extensions.AI;

namespace Meshstead.Core.Tests;

public class AnthropicChatClientTests
{
    private const string ApiKey = "sk-ant-api03-secret-key-0123456789";
    private const string Model = "claude-sonnet-4-20250514";

    [Theory]
    [InlineData(null, "https://api.anthropic.com/v1/messages", "https://api.anthropic.com/v1/models?limit=100")]
    [InlineData("https://api.anthropic.com", "https://api.anthropic.com/v1/messages", "https://api.anthropic.com/v1/models?limit=100")]
    [InlineData("https://api.anthropic.com/", "https://api.anthropic.com/v1/messages", "https://api.anthropic.com/v1/models?limit=100")]
    [InlineData("https://api.anthropic.com/v1", "https://api.anthropic.com/v1/messages", "https://api.anthropic.com/v1/models?limit=100")]
    [InlineData("https://proxy.example/anthropic", "https://proxy.example/anthropic/v1/messages", "https://proxy.example/anthropic/v1/models?limit=100")]
    [InlineData("https://proxy.example/anthropic/v1/", "https://proxy.example/anthropic/v1/messages", "https://proxy.example/anthropic/v1/models?limit=100")]
    public void Endpoint_uris_normalize_with_or_without_v1(string? baseUrl, string expectedMessages, string expectedModels)
    {
        AnthropicEndpoint.MessagesUri(baseUrl).ToString().ShouldBe(expectedMessages);
        AnthropicEndpoint.ModelsUri(baseUrl).ToString().ShouldBe(expectedModels);
    }

    [Fact]
    public async Task Non_streaming_request_carries_anthropic_headers_payload_and_parses_usage()
    {
        const string responseJson = """
            {
              "id": "msg_01",
              "type": "message",
              "role": "assistant",
              "model": "claude-sonnet-4-20250514",
              "content": [
                { "type": "thinking", "thinking": "Checking math.", "signature": "sig_abc" },
                { "type": "text", "text": "The answer is 42." }
              ],
              "stop_reason": "end_turn",
              "usage": {
                "input_tokens": 12,
                "cache_creation_input_tokens": 100,
                "cache_read_input_tokens": 500,
                "output_tokens": 25
              }
            }
            """;
        var fake = new FakeAnthropic(Json(HttpStatusCode.OK, responseJson));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var options = new ChatOptions
        {
            MaxOutputTokens = 1024,
            Temperature = 0.2f,
            TopP = 0.9f,
            StopSequences = ["DONE"],
        };
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);

        var req = fake.Requests.ShouldHaveSingleItem();
        req.Uri.ShouldBe("https://api.anthropic.com/v1/messages");
        req.Headers["x-api-key"].ShouldBe(ApiKey);
        req.Headers["anthropic-version"].ShouldBe("2023-06-01");
        req.Headers.ContainsKey("Authorization").ShouldBeFalse();

        var body = req.Body.RootElement;
        body.GetProperty("model").GetString().ShouldBe(Model);
        body.GetProperty("max_tokens").GetInt32().ShouldBe(1024);
        body.GetProperty("stream").GetBoolean().ShouldBeFalse();
        body.GetProperty("temperature").GetSingle().ShouldBe(0.2f);
        body.GetProperty("top_p").GetSingle().ShouldBe(0.9f);
        body.GetProperty("stop_sequences").EnumerateArray().Select(s => s.GetString()).ShouldBe(["DONE"]);

        response.ResponseId.ShouldBe("msg_01");
        response.ModelId.ShouldBe(Model);
        response.FinishReason.ShouldBe(ChatFinishReason.Stop);
        response.Text.ShouldBe("The answer is 42.");

        var reasoning = response.Messages[0].Contents.OfType<TextReasoningContent>().ShouldHaveSingleItem();
        reasoning.Text.ShouldBe("Checking math.");
        reasoning.ProtectedData.ShouldBe("sig_abc");

        response.Usage.ShouldNotBeNull();
        response.Usage.InputTokenCount.ShouldBe(612);
        response.Usage.OutputTokenCount.ShouldBe(25);
        response.Usage.CachedInputTokenCount.ShouldBe(500);
        response.Usage.TotalTokenCount.ShouldBe(637);
        response.Usage.AdditionalCounts!["input_tokens"].ShouldBe(12);
        response.Usage.AdditionalCounts["cache_creation_input_tokens"].ShouldBe(100);
        response.Usage.AdditionalCounts["cache_read_input_tokens"].ShouldBe(500);
    }

    [Fact]
    public async Task Streaming_parses_thinking_text_tool_use_and_cache_usage()
    {
        var sseEvents = new[]
        {
            """{"type":"message_start","message":{"id":"msg_s1","type":"message","role":"assistant","model":"claude-sonnet-4-20250514","content":[],"stop_reason":null,"usage":{"input_tokens":40,"cache_creation_input_tokens":200,"cache_read_input_tokens":1800,"output_tokens":1}}}""",
            """{"type":"ping"}""",
            """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"First "}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"thought."}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig_part1_"}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig_part2"}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"redacted_thinking","data":"opaque_redacted_blob"}}""",
            """{"type":"content_block_stop","index":1}""",
            """{"type":"content_block_start","index":2,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"Running "}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"ls."}}""",
            """{"type":"content_block_stop","index":2}""",
            """{"type":"content_block_start","index":3,"content_block":{"type":"tool_use","id":"toolu_01","name":"terminal","input":{}}}""",
            """{"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":"{\"command\":"}}""",
            """{"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":"\"ls -la\"}"}}""",
            """{"type":"content_block_stop","index":3}""",
            """{"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"output_tokens":77}}""",
            """{"type":"message_stop"}""",
        };

        var fake = new FakeAnthropic(Sse(sseEvents));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "list files")]))
            updates.Add(u);

        fake.Requests[0].Body.RootElement.GetProperty("stream").GetBoolean().ShouldBeTrue();

        var response = updates.ToChatResponse();
        response.ResponseId.ShouldBe("msg_s1");
        response.FinishReason.ShouldBe(ChatFinishReason.ToolCalls);
        response.Text.ShouldBe("Running ls.");

        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldHaveSingleItem();
        call.CallId.ShouldBe("toolu_01");
        call.Name.ShouldBe("terminal");
        call.Arguments!["command"]!.ToString().ShouldBe("ls -la");

        var items = ReasoningAssembly.Items(updates.SelectMany(u => u.Contents));
        items.Select(i => (i.Id, i.Summary, i.Encrypted)).ShouldBe(
        [
            ("thinking_0", "First thought.", "sig_part1_sig_part2"),
            ("thinking_1", null, "opaque_redacted_blob"),
        ]);

        response.Usage.ShouldNotBeNull();
        response.Usage.InputTokenCount.ShouldBe(2040);
        response.Usage.OutputTokenCount.ShouldBe(77);
        response.Usage.CachedInputTokenCount.ShouldBe(1800);
        response.Usage.AdditionalCounts!["cache_creation_input_tokens"].ShouldBe(200);
        response.Usage.AdditionalCounts["cache_read_input_tokens"].ShouldBe(1800);
        response.Usage.AdditionalCounts["input_tokens"].ShouldBe(40);
    }

    [Fact]
    public async Task Streaming_malformed_tool_json_produces_call_with_exception()
    {
        var sseEvents = new[]
        {
            """{"type":"message_start","message":{"id":"msg_cut","type":"message","role":"assistant","model":"claude-sonnet-4-20250514","content":[],"usage":{"input_tokens":10,"output_tokens":1}}}""",
            """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_cut","name":"terminal","input":{}}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"command\":\"unterminated"}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"message_delta","delta":{"stop_reason":"max_tokens"},"usage":{"output_tokens":15}}""",
            """{"type":"message_stop"}""",
        };

        var fake = new FakeAnthropic(Sse(sseEvents));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            updates.Add(u);

        var response = updates.ToChatResponse();
        response.FinishReason.ShouldBe(ChatFinishReason.Length);
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldHaveSingleItem();
        call.CallId.ShouldBe("toolu_cut");
        call.Exception.ShouldNotBeNull();
    }

    [Fact]
    public async Task Places_four_cache_control_breakpoints_across_system_tools_prefix_and_latest_stable_block()
    {
        var fake = new FakeAnthropic(Json(HttpStatusCode.OK, MinimalOkResponse));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "You are Jules, a concise coding agent."),
            new(ChatRole.User, "Step 1 prompt"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["path"] = "a.txt" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "contents of a")]),
            new(ChatRole.Assistant, [new FunctionCallContent("c2", "read_file", new Dictionary<string, object?> { ["path"] = "b.txt" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", "contents of b")]),
            new(ChatRole.System, "This turn: Jeff is speaking at 2026-12-03T22:00Z."),
        };

        var options = new ChatOptions
        {
            Tools = [Tool("read_file"), Tool("terminal")],
        };

        await client.GetResponseAsync(messages, options);
        var root = fake.Requests.ShouldHaveSingleItem().Body.RootElement;

        CountCacheBreakpoints(root).ShouldBe(4);

        // Breakpoint 1: system prompt (only the leading system head, NOT the trailing tail!)
        var system = root.GetProperty("system").EnumerateArray().ToList();
        system.Count.ShouldBe(1);
        system[0].GetProperty("text").GetString().ShouldBe("You are Jules, a concise coding agent.");
        HasEphemeralCache(system[0]).ShouldBeTrue();

        // Breakpoint 2: last tool definition only
        var tools = root.GetProperty("tools").EnumerateArray().ToList();
        tools.Count.ShouldBe(2);
        HasEphemeralCache(tools[0]).ShouldBeFalse();
        HasEphemeralCache(tools[1]).ShouldBeTrue();

        // Messages: [0]=user("Step 1"), [1]=assistant(c1), [2]=user(result c1), [3]=assistant(c2), [4]=user(result c2, tail)
        var reqMessages = root.GetProperty("messages").EnumerateArray().ToList();
        reqMessages.Count.ShouldBe(5);

        // Breakpoint 3: conversation history prefix at index 2 (the previous step's stable tool_result)
        HasEphemeralCache(reqMessages[2].GetProperty("content")[0]).ShouldBeTrue();

        // Breakpoint 4: latest stable block in index 4 (tool_result c2), NOT the volatile trailing system tail!
        var lastContent = reqMessages[4].GetProperty("content").EnumerateArray().ToList();
        lastContent.Count.ShouldBe(2);
        lastContent[0].GetProperty("type").GetString().ShouldBe("tool_result");
        HasEphemeralCache(lastContent[0]).ShouldBeTrue();
        lastContent[1].GetProperty("type").GetString().ShouldBe("text");
        lastContent[1].GetProperty("text").GetString()!.ShouldStartWith("This turn:");
        HasEphemeralCache(lastContent[1]).ShouldBeFalse();
    }

    [Fact]
    public async Task Cache_control_skips_thinking_blocks_and_drops_unsigned_reasoning()
    {
        var fake = new FakeAnthropic(Json(HttpStatusCode.OK, MinimalOkResponse));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "System prompt."),
            new(ChatRole.User, "Hello"),
            new(ChatRole.Assistant,
            [
                new TextReasoningContent("unsigned from another provider"),
                new TextReasoningContent("signed thinking") { ProtectedData = "sig_valid" },
                new TextContent("Final text"),
            ]),
        };

        await client.GetResponseAsync(messages, new ChatOptions { Tools = [Tool("terminal")] });
        var root = fake.Requests.ShouldHaveSingleItem().Body.RootElement;
        CountCacheBreakpoints(root).ShouldBe(4);

        var reqMessages = root.GetProperty("messages").EnumerateArray().ToList();
        var assistantBlocks = reqMessages[1].GetProperty("content").EnumerateArray().ToList();
        // Unsigned reasoning dropped; signed thinking + text remain.
        assistantBlocks.Select(b => b.GetProperty("type").GetString()).ShouldBe(["thinking", "text"]);
        assistantBlocks[0].GetProperty("signature").GetString().ShouldBe("sig_valid");
        HasEphemeralCache(assistantBlocks[0]).ShouldBeFalse();
        HasEphemeralCache(assistantBlocks[1]).ShouldBeTrue();
    }

    [Fact]
    public async Task Replays_redacted_thinking_and_merges_tool_errors_and_images()
    {
        var fake = new FakeAnthropic(Json(HttpStatusCode.OK, MinimalOkResponse));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, [new TextContent("Look at this"), new DataContent(new byte[] { 1, 2, 3 }, "image/png")]),
            new(ChatRole.Assistant,
            [
                new TextReasoningContent("") { ProtectedData = "redacted_blob", AdditionalProperties = new() { ["anthropicRedactedThinking"] = true } },
                new FunctionCallContent("c1", "terminal", new Dictionary<string, object?> { ["cmd"] = "bad" }),
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", null) { Exception = new InvalidOperationException("command failed") }]),
            new(ChatRole.User, "Try again"),
        };

        await client.GetResponseAsync(messages);
        var root = fake.Requests.ShouldHaveSingleItem().Body.RootElement;
        var reqMessages = root.GetProperty("messages").EnumerateArray().ToList();
        reqMessages.Count.ShouldBe(3); // user, assistant, merged user(tool_result + text)

        var user0 = reqMessages[0].GetProperty("content").EnumerateArray().ToList();
        user0[1].GetProperty("type").GetString().ShouldBe("image");
        user0[1].GetProperty("source").GetProperty("type").GetString().ShouldBe("base64");
        user0[1].GetProperty("source").GetProperty("media_type").GetString().ShouldBe("image/png");

        var assistant1 = reqMessages[1].GetProperty("content").EnumerateArray().ToList();
        assistant1[0].GetProperty("type").GetString().ShouldBe("redacted_thinking");
        assistant1[0].GetProperty("data").GetString().ShouldBe("redacted_blob");

        var user2 = reqMessages[2].GetProperty("content").EnumerateArray().ToList();
        user2[0].GetProperty("type").GetString().ShouldBe("tool_result");
        user2[0].GetProperty("is_error").GetBoolean().ShouldBeTrue();
        user2[0].GetProperty("content").GetString().ShouldBe("command failed");
        user2[1].GetProperty("type").GetString().ShouldBe("text");
        user2[1].GetProperty("text").GetString().ShouldBe("Try again");
    }

    [Fact]
    public async Task Extended_thinking_options_set_budget_raise_max_tokens_and_omit_sampling_params()
    {
        var fake = new FakeAnthropic(Json(HttpStatusCode.OK, MinimalOkResponse));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var options = new ChatOptions
        {
            Temperature = 0.5f,
            TopP = 0.8f,
            MaxOutputTokens = 4096,
            Reasoning = new ReasoningOptions { Effort = Microsoft.Extensions.AI.ReasoningEffort.High },
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "solve")], options);
        var body = fake.Requests.ShouldHaveSingleItem().Body.RootElement;
        body.GetProperty("thinking").GetProperty("type").GetString().ShouldBe("enabled");
        body.GetProperty("thinking").GetProperty("budget_tokens").GetInt32().ShouldBe(16384);
        body.GetProperty("max_tokens").GetInt32().ShouldBeGreaterThan(16384);
        body.TryGetProperty("temperature", out _).ShouldBeFalse();
        body.TryGetProperty("top_p", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Tool_modes_map_to_anthropic_tool_choice()
    {
        var fake = new FakeAnthropic(
            Json(HttpStatusCode.OK, MinimalOkResponse),
            Json(HttpStatusCode.OK, MinimalOkResponse),
            Json(HttpStatusCode.OK, MinimalOkResponse));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));
        var tools = new List<AITool> { Tool("terminal") };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "1")],
            new ChatOptions { Tools = tools, ToolMode = ChatToolMode.RequireAny, AllowMultipleToolCalls = false });
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "2")],
            new ChatOptions { Tools = tools, ToolMode = ChatToolMode.RequireSpecific("terminal") });
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "3")],
            new ChatOptions { Tools = tools, ToolMode = ChatToolMode.None });

        var tc0 = fake.Requests[0].Body.RootElement.GetProperty("tool_choice");
        tc0.GetProperty("type").GetString().ShouldBe("any");
        tc0.GetProperty("disable_parallel_tool_calls").GetBoolean().ShouldBeTrue();

        var tc1 = fake.Requests[1].Body.RootElement.GetProperty("tool_choice");
        tc1.GetProperty("type").GetString().ShouldBe("tool");
        tc1.GetProperty("name").GetString().ShouldBe("terminal");

        var tc2 = fake.Requests[2].Body.RootElement.GetProperty("tool_choice");
        tc2.GetProperty("type").GetString().ShouldBe("none");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"type":"error","error":{"type":"authentication_error","message":"invalid key sk-ant-api03-secret-key-0123456789"}}""", ErrorDecision.Fail)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"type":"error","error":{"type":"rate_limit_error","message":"rate limited"}}""", ErrorDecision.Retry)]
    [InlineData((HttpStatusCode)529, """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""", ErrorDecision.Retry)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, """{"type":"error","error":{"type":"request_too_large","message":"Request exceeds maximum"}}""", ErrorDecision.Compress)]
    [InlineData(HttpStatusCode.BadRequest, """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 210000 tokens > 200000 maximum"}}""", ErrorDecision.Compress)]
    public async Task Http_errors_map_decisions_and_scrub_api_key(HttpStatusCode status, string errorJson, ErrorDecision expected)
    {
        var fake = new FakeAnthropic(Json(status, errorJson));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var ex = await Should.ThrowAsync<ProviderException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        ex.Decision.ShouldBe(expected);
        ex.Status.ShouldBe((int)status);
        ex.Message.ShouldNotContain(ApiKey);
    }

    [Fact]
    public async Task Sse_stream_error_throws_scrubbed_provider_exception()
    {
        var fake = new FakeAnthropic(Sse(
        [
            """{"type":"message_start","message":{"id":"msg_e","type":"message","role":"assistant","model":"claude-sonnet-4-20250514","content":[],"usage":{"input_tokens":5,"output_tokens":0}}}""",
            $$$"""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded near {{{ApiKey}}}"}}""",
        ]));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var ex = await Should.ThrowAsync<ProviderException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])) { }
        });

        ex.Decision.ShouldBe(ErrorDecision.Retry);
        ex.Message.ShouldContain("[key]");
        ex.Message.ShouldNotContain(ApiKey);
    }

    [Fact]
    public async Task Factory_wires_anthropic_client_models_and_context_window()
    {
        const string modelsJson = """
            {
              "data": [
                { "id": "claude-sonnet-4-20250514", "display_name": "Claude Sonnet 4", "type": "model" },
                { "id": "claude-3-5-haiku-20241022", "display_name": "Claude 3.5 Haiku", "type": "model" }
              ],
              "has_more": false
            }
            """;
        var fake = new FakeAnthropic(
            Json(HttpStatusCode.OK, modelsJson),
            Json(HttpStatusCode.OK, modelsJson),
            Json(HttpStatusCode.OK, MinimalOkResponse));

        var configured = new Dictionary<string, ProviderSettings>
        {
            ["anthropic"] = new(ProviderKinds.Anthropic, null, ApiKey),
        };
        var factory = new OpenAiCompatibleClientFactory(new ProviderDirectory(configured, null!, null!), new HttpClient(fake));

        (await factory.HasProviderAsync("anthropic", CancellationToken.None)).ShouldBeTrue();

        var listed = await factory.ListModelsAsync("anthropic", CancellationToken.None);
        listed.Error.ShouldBeNull();
        listed.Models.ShouldBe(["claude-3-5-haiku-20241022", "claude-sonnet-4-20250514"]);
        fake.Requests[0].Uri.ShouldBe("https://api.anthropic.com/v1/models?limit=100");
        fake.Requests[0].Headers["x-api-key"].ShouldBe(ApiKey);
        fake.Requests[0].Headers["anthropic-version"].ShouldBe("2023-06-01");

        var window = await factory.ContextWindowAsync("anthropic", Model, CancellationToken.None);
        window.ShouldBe(200_000);

        var agent = new AgentDefinition { Id = "jules", DisplayName = "Jules", Provider = "anthropic", Model = Model };
        var client = await factory.CreateAsync(agent, CancellationToken.None);
        client.GetService<ChatClientMetadata>()!.ProviderName.ShouldBe("anthropic");
        var resp = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        resp.Text.ShouldBe("ok");
    }

    [Fact]
    public async Task Mixed_1h_system_and_5m_message_ttl_emits_exact_wire_json_and_beta_header()
    {
        var fake = new FakeAnthropic(Json(HttpStatusCode.OK, MinimalOkResponse));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var options = new ChatOptions
        {
            Instructions = "System prompt",
            Tools = [Tool("terminal")],
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [PromptCacheHints.SystemTtlProperty] = "1h",
                [PromptCacheHints.TtlProperty] = "5m",
            },
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], options);
        var req = fake.Requests.ShouldHaveSingleItem();
        req.Headers["anthropic-beta"].ShouldBe("extended-cache-ttl-2025-04-11");

        var root = req.Body.RootElement;
        var sysCache = root.GetProperty("system")[0].GetProperty("cache_control");
        sysCache.GetProperty("type").GetString().ShouldBe("ephemeral");
        sysCache.GetProperty("ttl").GetString().ShouldBe("1h");

        var toolCache = root.GetProperty("tools")[0].GetProperty("cache_control");
        toolCache.GetProperty("type").GetString().ShouldBe("ephemeral");
        toolCache.GetProperty("ttl").GetString().ShouldBe("1h");

        var msgCache = root.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("cache_control");
        msgCache.GetProperty("type").GetString().ShouldBe("ephemeral");
        msgCache.TryGetProperty("ttl", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Custom_base_url_downgrades_1h_hint_to_5m_and_omits_beta_header()
    {
        var fake = new FakeAnthropic(Json(HttpStatusCode.OK, MinimalOkResponse));
        var client = new AnthropicChatClient(Model, ApiKey, baseUrl: "https://proxy.example.com/anthropic", http: new HttpClient(fake));

        var options = new ChatOptions
        {
            Instructions = "System prompt",
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [PromptCacheHints.SystemTtlProperty] = "1h",
                [PromptCacheHints.TtlProperty] = "1h",
            },
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], options);
        var req = fake.Requests.ShouldHaveSingleItem();
        req.Headers.ContainsKey("anthropic-beta").ShouldBeFalse();

        var sysCache = req.Body.RootElement.GetProperty("system")[0].GetProperty("cache_control");
        sysCache.GetProperty("type").GetString().ShouldBe("ephemeral");
        sysCache.TryGetProperty("ttl", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Parses_cache_creation_ephemeral_5m_and_1h_usage_counts()
    {
        const string respJson = """
            {
              "id": "msg_cache",
              "type": "message",
              "role": "assistant",
              "model": "claude-sonnet-4-20250514",
              "content": [{ "type": "text", "text": "ok" }],
              "stop_reason": "end_turn",
              "usage": {
                "input_tokens": 50,
                "output_tokens": 12,
                "cache_creation_input_tokens": 1200,
                "cache_read_input_tokens": 8000,
                "cache_creation": {
                  "ephemeral_5m_input_tokens": 200,
                  "ephemeral_1h_input_tokens": 1000
                }
              }
            }
            """;
        var fake = new FakeAnthropic(Json(HttpStatusCode.OK, respJson));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var resp = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        resp.Usage.ShouldNotBeNull();
        resp.Usage.AdditionalCounts!["cache_creation_ephemeral_5m_input_tokens"].ShouldBe(200);
        resp.Usage.AdditionalCounts!["cache_creation_ephemeral_1h_input_tokens"].ShouldBe(1000);
    }

    [Fact]
    public async Task Retry_after_delta_seconds_and_http_date_are_parsed_and_preserved_by_scrubbing_client()
    {
        var resp429 = Json(HttpStatusCode.TooManyRequests, """{"type":"error","error":{"type":"rate_limit_error","message":"slow down"}}""");
        resp429.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(42));

        var fake = new FakeAnthropic(resp429);
        var inner = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));
        var scrubbing = new ScrubbingChatClient(inner, ApiKey);

        var ex = await Should.ThrowAsync<ProviderException>(() => scrubbing.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        ex.Status.ShouldBe(429);
        ex.RetryAfter.ShouldBe(TimeSpan.FromSeconds(42));

        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        RetryAfterParser.Parse("Fri, 11 Dec 2026 12:01:30 GMT", now).ShouldBe(TimeSpan.FromSeconds(90));
        RetryAfterParser.Parse("15", now).ShouldBe(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Explicit_breakpoint_applies_on_step1_merged_user_message_for_shared_context()
    {
        var fake = new FakeAnthropic(Json(HttpStatusCode.OK, MinimalOkResponse));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var userMsg = new ChatMessage(ChatRole.User,
        [
            new TextContent("## Provided context\nShared repo summary")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [PromptCacheHints.ExplicitBreakpointProperty] = true,
                },
            },
            new TextContent("## Delegated task\nInspect file A"),
        ]);

        var options = new ChatOptions
        {
            Instructions = "Subagent system prompt",
            Tools = [Tool("read_file")],
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [PromptCacheHints.TtlProperty] = "5m",
            },
        };

        await client.GetResponseAsync([userMsg], options);
        var req = fake.Requests.ShouldHaveSingleItem();
        var root = req.Body.RootElement;
        CountCacheBreakpoints(root).ShouldBe(4);

        var content = root.GetProperty("messages")[0].GetProperty("content");
        content.GetArrayLength().ShouldBe(2);
        HasEphemeralCache(content[0]).ShouldBeTrue();
        HasEphemeralCache(content[1]).ShouldBeTrue();
    }

    [Fact]
    public async Task Explicit_breakpoint_does_not_displace_history_prefix_on_later_steps()
    {
        var fake = new FakeAnthropic(Json(HttpStatusCode.OK, MinimalOkResponse));
        var client = new AnthropicChatClient(Model, ApiKey, http: new HttpClient(fake));

        var userMsg = new ChatMessage(ChatRole.User,
        [
            new TextContent("## Provided context\nShared repo summary")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [PromptCacheHints.ExplicitBreakpointProperty] = true,
                },
            },
            new TextContent("## Delegated task\nInspect file A"),
        ]);
        var assistantMsg = new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("call_1", "read_file", new Dictionary<string, object?> { ["path"] = "a.cs" }),
        ]);
        var toolMsg = new ChatMessage(ChatRole.Tool,
        [
            new FunctionResultContent("call_1", "contents of a.cs"),
        ]);

        var options = new ChatOptions
        {
            Instructions = "Subagent system prompt",
            Tools = [Tool("read_file")],
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [PromptCacheHints.TtlProperty] = "5m",
            },
        };

        await client.GetResponseAsync([userMsg, assistantMsg, toolMsg], options);
        var req = fake.Requests.ShouldHaveSingleItem();
        var root = req.Body.RootElement;
        CountCacheBreakpoints(root).ShouldBe(4);

        var msgs = root.GetProperty("messages");
        // Message 0: explicit breakpoint on block 0 must NOT displace history-prefix;
        // instead, block 1 (task) is the history-prefix (latest - 2) and latest is message 2 (tool_result).
        HasEphemeralCache(msgs[0].GetProperty("content")[0]).ShouldBeFalse();
        HasEphemeralCache(msgs[0].GetProperty("content")[1]).ShouldBeTrue();
        HasEphemeralCache(msgs[2].GetProperty("content")[0]).ShouldBeTrue();
    }

    [Fact]
    public async Task OpenAi_compatible_client_never_leaks_meshstead_cache_properties_into_request_json()
    {
        const string okJson = """
            {
              "id": "chatcmpl-1",
              "object": "chat.completion",
              "created": 1700000000,
              "model": "deepseek-chat",
              "choices": [
                {
                  "index": 0,
                  "message": { "role": "assistant", "content": "ok" },
                  "finish_reason": "stop"
                }
              ],
              "usage": { "prompt_tokens": 10, "completion_tokens": 2, "total_tokens": 12 }
            }
            """;

        var fake = new FakeAnthropic(Json(HttpStatusCode.OK, okJson));
        var configured = new Dictionary<string, ProviderSettings>
        {
            ["deepseek"] = new(ProviderKinds.OpenAiCompatible, "https://api.deepseek.example/v1", "sk-test-key"),
        };
        var factory = new OpenAiCompatibleClientFactory(new ProviderDirectory(configured, null!, null!), new HttpClient(fake));
        var agent = new AgentDefinition { Id = "coder", DisplayName = "Coder", Provider = "deepseek", Model = "deepseek-chat" };
        var client = await factory.CreateAsync(agent, CancellationToken.None);

        var userMsg = new ChatMessage(ChatRole.User,
        [
            new TextContent("## Provided context\nShared summary")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [PromptCacheHints.ExplicitBreakpointProperty] = true,
                },
            },
            new TextContent("## Delegated task\nDo work"),
        ]);

        var options = new ChatOptions
        {
            Instructions = "System prompt",
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [PromptCacheHints.TtlProperty] = "5m",
                [PromptCacheHints.SystemTtlProperty] = "1h",
            },
        };

        await client.GetResponseAsync([userMsg], options);
        var req = fake.Requests.ShouldHaveSingleItem();
        var rawJson = req.Body.RootElement.GetRawText();
        rawJson.ShouldNotContain("meshstead:", Case.Insensitive);
        rawJson.ShouldNotContain("prompt_cache_key", Case.Insensitive);
        rawJson.ShouldNotContain("cache_control", Case.Insensitive);
    }

    private const string MinimalOkResponse = """
        {
          "id": "msg_ok",
          "type": "message",
          "role": "assistant",
          "model": "claude-sonnet-4-20250514",
          "content": [{ "type": "text", "text": "ok" }],
          "stop_reason": "end_turn",
          "usage": { "input_tokens": 10, "output_tokens": 5 }
        }
        """;

    private static AIFunctionDeclaration Tool(string name) =>
        AIFunctionFactory.CreateDeclaration(name, $"Run {name}", JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}}}""").RootElement);

    private static bool HasEphemeralCache(JsonElement el) =>
        el.TryGetProperty("cache_control", out var cc)
        && cc.ValueKind == JsonValueKind.Object
        && cc.TryGetProperty("type", out var t)
        && t.GetString() == "ephemeral";

    private static int CountCacheBreakpoints(JsonElement root)
    {
        var count = 0;
        if (root.TryGetProperty("system", out var sys))
            count += sys.EnumerateArray().Count(HasEphemeralCache);
        if (root.TryGetProperty("tools", out var tools))
            count += tools.EnumerateArray().Count(HasEphemeralCache);
        if (root.TryGetProperty("messages", out var msgs))
        {
            foreach (var m in msgs.EnumerateArray())
                count += m.GetProperty("content").EnumerateArray().Count(HasEphemeralCache);
        }
        return count;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Sse(string[] events)
    {
        var sb = new StringBuilder();
        foreach (var e in events)
        {
            var type = JsonDocument.Parse(e).RootElement.GetProperty("type").GetString();
            sb.Append("event: ").Append(type).Append('\n').Append("data: ").Append(e).Append("\n\n");
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream") };
    }

    private sealed record RecordedRequest(string Uri, Dictionary<string, string> Headers, JsonDocument Body);

    private sealed class FakeAnthropic(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private int next;
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var bodyText = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "{}";
            Requests.Add(new RecordedRequest(request.RequestUri!.ToString(), headers, JsonDocument.Parse(bodyText)));
            return responses[next++];
        }
    }
}
