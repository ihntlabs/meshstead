using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Providers.ChatGpt;
using Meshstead.Providers.Gemini;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Turns;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Core.Tests;

public class GeminiChatClientTests
{
    private const string ApiKey = "AIzaSy-secret-gemini-key-0123456789";
    private const string Model = "gemini-4-hydrogen";

    [Theory]
    [InlineData(null, "https://generativelanguage.googleapis.com", "v1beta")]
    [InlineData("https://generativelanguage.googleapis.com", "https://generativelanguage.googleapis.com", "v1beta")]
    [InlineData("https://generativelanguage.googleapis.com/", "https://generativelanguage.googleapis.com", "v1beta")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta", "https://generativelanguage.googleapis.com", "v1beta")]
    [InlineData("https://generativelanguage.googleapis.com/v1", "https://generativelanguage.googleapis.com", "v1")]
    [InlineData("https://proxy.example/gemini", "https://proxy.example/gemini", "v1beta")]
    [InlineData("https://proxy.example/gemini/v1beta/", "https://proxy.example/gemini", "v1beta")]
    public void Endpoint_parses_base_url_and_defaults_to_v1beta(string? baseUrl, string expectedBase, string expectedVersion)
    {
        var (parsedBase, version) = GeminiEndpoint.ParseBaseUrl(baseUrl);
        parsedBase.ShouldBe(expectedBase);
        version.ShouldBe(expectedVersion);
    }

    [Theory]
    [InlineData("models/gemini-2.5-pro", "gemini-2.5-pro")]
    [InlineData("MODELS/gemini-4-hydrogen", "gemini-4-hydrogen")]
    [InlineData("  gemini-2.5-flash  ", "gemini-2.5-flash")]
    public void Normalize_model_id_strips_models_prefix(string input, string expected)
    {
        GeminiEndpoint.NormalizeModelId(input).ShouldBe(expected);
        GeminiEndpoint.DefaultWindowFor(input).ShouldBe(GeminiEndpoint.DefaultGeminiContextWindow);
    }

    [Fact]
    public async Task Non_streaming_request_uses_native_v1beta_endpoint_header_auth_and_parses_usage()
    {
        const string responseJson = """
            {
              "responseId": "resp_01",
              "modelVersion": "gemini-4-hydrogen",
              "candidates": [
                {
                  "content": {
                    "role": "model",
                    "parts": [
                      { "thought": true, "text": "Checking math." },
                      { "text": "The answer is 42." }
                    ]
                  },
                  "finishReason": "STOP"
                }
              ],
              "usageMetadata": {
                "promptTokenCount": 120,
                "cachedContentTokenCount": 80,
                "candidatesTokenCount": 25,
                "thoughtsTokenCount": 10,
                "totalTokenCount": 155
              }
            }
            """;

        var fake = new FakeGemini(Json(HttpStatusCode.OK, responseJson));
        var client = new GeminiChatClient(Model, ApiKey, http: new HttpClient(fake));

        var options = new ChatOptions
        {
            MaxOutputTokens = 1024,
            Temperature = 0.2f,
            TopP = 0.9f,
            StopSequences = ["DONE"],
            Tools = [AIFunctionFactory.CreateDeclaration("list_files", "List workspace files", JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement)],
        };

        var response = await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, "You are Morgan."),
                new ChatMessage(ChatRole.User, "hi"),
            ],
            options);

        var req = fake.Requests.ShouldHaveSingleItem();
        req.Uri.ShouldBe("https://generativelanguage.googleapis.com/v1beta/models/gemini-4-hydrogen:generateContent");
        req.Headers["x-goog-api-key"].ShouldBe(ApiKey);
        req.Headers.ContainsKey("Authorization").ShouldBeFalse();

        var body = req.Body!.RootElement;
        body.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString().ShouldBe("You are Morgan.");
        body.GetProperty("tools")[0].GetProperty("functionDeclarations")[0].GetProperty("name").GetString().ShouldBe("list_files");

        response.Text.ShouldBe("The answer is 42.");
        response.FinishReason.ShouldBe(ChatFinishReason.Stop);
        response.Usage.ShouldNotBeNull();
        response.Usage.InputTokenCount.ShouldBe(120);
        response.Usage.CachedInputTokenCount.ShouldBe(80);
        response.Usage.OutputTokenCount.ShouldBe(35);
        response.Usage.ReasoningTokenCount.ShouldBe(10);
    }

    [Fact]
    public async Task Trailing_system_message_stays_at_end_of_contents_and_does_not_mutate_system_instruction()
    {
        const string okJson = """
            {"candidates":[{"content":{"role":"model","parts":[{"text":"ok"}]},"finishReason":"STOP"}]}
            """;
        var fake = new FakeGemini(Json(HttpStatusCode.OK, okJson), Json(HttpStatusCode.OK, okJson));
        var client = new GeminiChatClient(Model, ApiKey, http: new HttpClient(fake));

        await client.GetResponseAsync(
        [
            new ChatMessage(ChatRole.System, "You are Morgan."),
            new ChatMessage(ChatRole.User, "hi"),
            new ChatMessage(ChatRole.Assistant, "hello"),
            new ChatMessage(ChatRole.User, "next"),
            new ChatMessage(ChatRole.System, "## This turn\nIt is 11:00 UTC."),
        ]);

        await client.GetResponseAsync(
        [
            new ChatMessage(ChatRole.System, "You are Morgan."),
            new ChatMessage(ChatRole.User, "hi"),
            new ChatMessage(ChatRole.Assistant, "hello"),
            new ChatMessage(ChatRole.User, "next"),
            new ChatMessage(ChatRole.System, "## This turn\nIt is 11:05 UTC."),
        ]);

        fake.Requests.Count.ShouldBe(2);
        var body1 = fake.Requests[0].Body!.RootElement;
        var body2 = fake.Requests[1].Body!.RootElement;

        // SystemInstruction only contains the leading byte-stable head.
        body1.GetProperty("systemInstruction").GetRawText().ShouldBe(body2.GetProperty("systemInstruction").GetRawText());
        var sysParts1 = body1.GetProperty("systemInstruction").GetProperty("parts");
        sysParts1.GetArrayLength().ShouldBe(1);
        sysParts1[0].GetProperty("text").GetString().ShouldBe("You are Morgan.");

        // Trailing volatile system note sits at the end of contents[] as a user turn, leaving prefix identical.
        var contents1 = body1.GetProperty("contents");
        var contents2 = body2.GetProperty("contents");
        contents1.GetArrayLength().ShouldBe(4);
        contents2.GetArrayLength().ShouldBe(4);
        for (var i = 0; i < 3; i++)
            contents1[i].GetRawText().ShouldBe(contents2[i].GetRawText());

        contents1[3].GetProperty("role").GetString().ShouldBe("user");
        contents1[3].GetProperty("parts")[0].GetProperty("text").GetString().ShouldBe("## This turn\nIt is 11:00 UTC.");
        contents2[3].GetProperty("role").GetString().ShouldBe("user");
        contents2[3].GetProperty("parts")[0].GetProperty("text").GetString().ShouldBe("## This turn\nIt is 11:05 UTC.");
    }

    [Fact]
    public async Task Streaming_usage_folds_thoughts_token_count_into_output_token_count()
    {
        const string sse = """
            data: {"candidates":[{"content":{"role":"model","parts":[{"text":"Done."}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":1000,"cachedContentTokenCount":800,"candidatesTokenCount":20,"thoughtsTokenCount":45,"totalTokenCount":1065}}

            """;
        var fake = new FakeGemini(Sse(sse));
        var client = new GeminiChatClient(Model, ApiKey, http: new HttpClient(fake));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            updates.Add(u);

        var response = updates.ToChatResponse();
        response.Usage.ShouldNotBeNull();
        response.Usage.InputTokenCount.ShouldBe(1000);
        response.Usage.CachedInputTokenCount.ShouldBe(800);
        response.Usage.OutputTokenCount.ShouldBe(65);
        response.Usage.ReasoningTokenCount.ShouldBe(45);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Streaming_tool_call_round_trips_thought_signature_through_reasoning_assembly(bool includeExplicitCallId)
    {
        var sigBytes = Encoding.UTF8.GetBytes("sig-opaque-token-123");
        var sigBase64 = Convert.ToBase64String(sigBytes);
        var callIdField = includeExplicitCallId ? "\"id\": \"call_gem_1\", " : "";

        var sse = """
            data: {"candidates":[{"content":{"role":"model","parts":[{"thought":true,"text":"Need to list files.","thoughtSignature":"__SIG__"}]}}]}

            data: {"candidates":[{"content":{"role":"model","parts":[{"functionCall":{__CALLID__"name":"list_files","args":{"path":".","depth":2,"recursive":true,"filter":{"ext":".md"}}},"thoughtSignature":"__SIG__"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":100,"candidatesTokenCount":20,"totalTokenCount":120}}

            """.Replace("__CALLID__", callIdField).Replace("__SIG__", sigBase64);

        const string step2Json = """
            {
              "candidates": [
                {
                  "content": {
                    "role": "model",
                    "parts": [ { "text": "Here are the files." } ]
                  },
                  "finishReason": "STOP"
                }
              ],
              "usageMetadata": { "promptTokenCount": 140, "candidatesTokenCount": 10, "totalTokenCount": 150 }
            }
            """;

        var fake = new FakeGemini(Sse(sse), Json(HttpStatusCode.OK, step2Json));
        var client = new GeminiChatClient(Model, ApiKey, http: new HttpClient(fake));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "edit soul.md")]))
            updates.Add(u);

        var step1Response = updates.ToChatResponse();
        var call = step1Response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldHaveSingleItem();
        call.CallId.ShouldNotBeNullOrWhiteSpace();
        if (includeExplicitCallId) call.CallId.ShouldBe("call_gem_1");

        var encrypted = DecideNextHandler.Encrypted(updates.SelectMany(u => u.Contents), $"gemini:gemini:{Model}");
        encrypted.ShouldNotBeNull();
        encrypted!.Value.Items.Count.ShouldBe(2);
        encrypted.Value.Items.ShouldContain(i => i.Id == $"fc:{call.CallId}" && i.Encrypted == sigBase64);

        // Simulate Marten + PromptBuilder reassembling Step 1 + tool result for Step 2 (RawRepresentation = null, JsonElement args)
        var serializedArgs = DecideNextHandler.ArgumentsJson(call);
        var replayedArgs = JsonSerializer.Deserialize<Dictionary<string, object?>>(serializedArgs);
        var replayedCall = new FunctionCallContent(call.CallId, call.Name, replayedArgs);

        var assistantContents = new List<AIContent>();
        assistantContents.AddRange(ReasoningAssembly.Contents(encrypted.Value.Items));
        assistantContents.Add(replayedCall);

        var step2Messages = new List<ChatMessage>
        {
            new(ChatRole.User, "edit soul.md"),
            new(ChatRole.Assistant, assistantContents),
            new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "soul.md")]),
        };

        var step2 = await client.GetResponseAsync(step2Messages);
        step2.Text.ShouldBe("Here are the files.");

        fake.Requests.Count.ShouldBe(2);
        var req2 = fake.Requests[1];
        req2.Uri.ShouldBe("https://generativelanguage.googleapis.com/v1beta/models/gemini-4-hydrogen:generateContent");
        var modelTurn = req2.Body!.RootElement.GetProperty("contents")[1];
        var parts = modelTurn.GetProperty("parts").EnumerateArray().ToList();
        var fcPart = parts.Single(p => p.TryGetProperty("functionCall", out _));
        fcPart.GetProperty("thoughtSignature").GetString().ShouldBe(sigBase64);
        var fcArgs = fcPart.GetProperty("functionCall").GetProperty("args");
        fcArgs.GetProperty("path").GetString().ShouldBe(".");
        fcArgs.GetProperty("depth").GetInt32().ShouldBe(2);
        fcArgs.GetProperty("recursive").GetBoolean().ShouldBeTrue();
        fcArgs.GetProperty("filter").GetProperty("ext").GetString().ShouldBe(".md");
    }

    [Fact]
    public async Task Unsigned_historical_function_call_sends_skip_thought_signature_validator()
    {
        const string okJson = """
            {"candidates":[{"content":{"role":"model","parts":[{"text":"Done."}]},"finishReason":"STOP"}]}
            """;
        var fake = new FakeGemini(Json(HttpStatusCode.OK, okJson));
        var client = new GeminiChatClient(Model, ApiKey, http: new HttpClient(fake));

        await client.GetResponseAsync(
        [
            new ChatMessage(ChatRole.User, "hi"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("old_1", "list_files", new Dictionary<string, object?>())]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("old_1", "ok")]),
        ]);

        var parts = fake.Requests.ShouldHaveSingleItem().Body!.RootElement.GetProperty("contents")[1].GetProperty("parts");
        var fcPart = parts.EnumerateArray().Single(p => p.TryGetProperty("functionCall", out _));
        var expectedSkip = Convert.ToBase64String(Encoding.UTF8.GetBytes("skip_thought_signature_validator"));
        fcPart.GetProperty("thoughtSignature").GetString().ShouldBe(expectedSkip);
    }

    [Theory]
    [InlineData("gemini-4-hydrogen", "MEDIUM", null)]
    [InlineData("gemini-3-pro", "MEDIUM", null)]
    [InlineData("gemini-2.5-pro", null, 8192)]
    [InlineData("gemini-1.5-pro", null, null)]
    [InlineData("gemini-2.0-flash", null, null)]
    public async Task Thinking_effort_maps_per_gemini_generation(string targetModel, string? expectedLevel, int? expectedBudget)
    {
        const string okJson = """
            {"candidates":[{"content":{"role":"model","parts":[{"text":"ok"}]},"finishReason":"STOP"}]}
            """;
        var fake = new FakeGemini(Json(HttpStatusCode.OK, okJson));
        var client = new GeminiChatClient(targetModel, ApiKey, http: new HttpClient(fake));

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = Microsoft.Extensions.AI.ReasoningEffort.Medium } });

        var genCfg = fake.Requests.ShouldHaveSingleItem().Body!.RootElement.GetProperty("generationConfig");
        if (expectedLevel is null && expectedBudget is null)
        {
            genCfg.TryGetProperty("thinkingConfig", out _).ShouldBeFalse();
        }
        else
        {
            var thinking = genCfg.GetProperty("thinkingConfig");
            if (expectedLevel is not null)
            {
                thinking.GetProperty("thinkingLevel").GetString().ShouldBe(expectedLevel);
                thinking.TryGetProperty("thinkingBudget", out _).ShouldBeFalse();
            }
            if (expectedBudget is not null)
            {
                thinking.GetProperty("thinkingBudget").GetInt32().ShouldBe(expectedBudget.Value);
                thinking.TryGetProperty("thinkingLevel", out _).ShouldBeFalse();
            }
        }
    }

    [Fact]
    public async Task Unsupported_thinking_400_retries_once_without_thinking_config()
    {
        const string errJson = """
            {"error":{"code":400,"message":"Unknown name \"thinkingLevel\" at 'generation_config.thinking_config'","status":"INVALID_ARGUMENT"}}
            """;
        const string okJson = """
            {"candidates":[{"content":{"role":"model","parts":[{"text":"Recovered."}]},"finishReason":"STOP"}]}
            """;

        var fake = new FakeGemini(Json(HttpStatusCode.BadRequest, errJson), Json(HttpStatusCode.OK, okJson));
        var client = new GeminiChatClient("gemini-future-unknown", ApiKey, http: new HttpClient(fake));

        var res = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = Microsoft.Extensions.AI.ReasoningEffort.Medium } });

        res.Text.ShouldBe("Recovered.");
        fake.Requests.Count.ShouldBe(2);
        fake.Requests[1].Body!.RootElement.GetProperty("generationConfig").TryGetProperty("thinkingConfig", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "Invalid request payload", ErrorDecision.Fail, null)]
    [InlineData(HttpStatusCode.BadRequest, "The input token count (2000000) exceeds the maximum number of tokens allowed (1048576).", ErrorDecision.Compress, null)]
    [InlineData(HttpStatusCode.Unauthorized, "API key not valid", ErrorDecision.Fail, FallbackReason.KeyRefused)]
    [InlineData(HttpStatusCode.NotFound, "Model not found", ErrorDecision.Fail, FallbackReason.ModelMissing)]
    [InlineData(HttpStatusCode.TooManyRequests, "Resource exhausted", ErrorDecision.Retry, FallbackReason.NotAnswering)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Overloaded", ErrorDecision.Retry, FallbackReason.NotAnswering)]
    public async Task Api_errors_translate_to_provider_exception_with_key_scrubbed(
        HttpStatusCode status,
        string errorMessage,
        ErrorDecision expectedDecision,
        FallbackReason? expectedFallback)
    {
        var body = JsonSerializer.Serialize(new
        {
            error = new { code = (int)status, message = $"{errorMessage} (key={ApiKey})", status = "ERR" },
        });
        var fake = new FakeGemini(Json(status, body));
        var scrubbed = new ScrubbingChatClient(new GeminiChatClient(Model, ApiKey, http: new HttpClient(fake)), ApiKey);

        var ex = await Should.ThrowAsync<ProviderException>(async () =>
            await scrubbed.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        ex.Status.ShouldBe((int)status);
        ex.Decision.ShouldBe(expectedDecision);
        ex.Message.ShouldNotContain(ApiKey);
        ex.Message.ShouldContain("[key]");
        ProviderFallback.ReasonFor(ex, timedOut: false).ShouldBe(expectedFallback);
    }

    [Fact]
    public void Provider_errors_unwraps_google_json_array_error_body()
    {
        const string jsonArray = """
            [{"error":{"code":400,"message":"Function call is missing a thought_signature in functionCall parts.","status":"INVALID_ARGUMENT"}}]
            """;
        var response = new FakePipelineResponse(400, jsonArray);
        var ex = new ClientResultException(response);

        var described = ProviderErrors.Describe(ex);
        described.ShouldContain("400");
        described.ShouldContain("thought_signature");
    }

    [Fact]
    public async Task Factory_lists_models_reads_window_and_tests_connection()
    {
        const string listJson = """
            {
              "models": [
                { "name": "models/gemini-2.5-pro", "supportedGenerationMethods": ["generateContent"], "inputTokenLimit": 1048576 },
                { "name": "models/text-embedding-004", "supportedGenerationMethods": ["embedContent"], "inputTokenLimit": 2048 },
                { "name": "models/gemini-4-hydrogen", "supportedGenerationMethods": ["generateContent", "countTokens"], "inputTokenLimit": 2000000 }
              ]
            }
            """;
        const string getJson = """
            { "name": "models/gemini-4-hydrogen", "inputTokenLimit": 2000000 }
            """;

        var fake = new FakeGemini(Json(HttpStatusCode.OK, listJson), Json(HttpStatusCode.OK, getJson), Json(HttpStatusCode.OK, listJson));
        var configured = new Dictionary<string, ProviderSettings>
        {
            ["gemini"] = new(ProviderKinds.Gemini, "https://generativelanguage.googleapis.com", ApiKey),
        };
        var factory = new OpenAiCompatibleClientFactory(new ProviderDirectory(configured, null!, null!), new HttpClient(fake));

        (await factory.HasProviderAsync("gemini", CancellationToken.None)).ShouldBeTrue();

        var models = await factory.ListModelsAsync("gemini", CancellationToken.None);
        models.Error.ShouldBeNull();
        models.Models.ShouldBe(["gemini-2.5-pro", "gemini-4-hydrogen"]);

        var window = await factory.ContextWindowAsync("gemini", "gemini-4-hydrogen", CancellationToken.None);
        window.ShouldBe(2_000_000);

        var test = await factory.TestAsync(ProviderKinds.Gemini, null, ApiKey, CancellationToken.None);
        test.Ok.ShouldBeTrue();
        test.ModelCount.ShouldBe(2);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Sse(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body.Replace("\r\n", "\n").TrimEnd('\n') + "\n\n", Encoding.UTF8, "text/event-stream") };

    private sealed record RecordedRequest(string Uri, Dictionary<string, string> Headers, JsonDocument? Body);

    private sealed class FakeGemini(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private int index;
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
                headers[h.Key] = string.Join(",", h.Value);
            JsonDocument? doc = null;
            if (request.Content is not null)
            {
                var raw = await request.Content.ReadAsStringAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(raw))
                    doc = JsonDocument.Parse(raw);
            }
            Requests.Add(new RecordedRequest(request.RequestUri!.ToString(), headers, doc));
            return responses[Math.Min(index++, responses.Length - 1)];
        }
    }

    private sealed class FakePipelineResponse(int status, string body) : PipelineResponse
    {
        private readonly BinaryData content = BinaryData.FromString(body);
        public override int Status => status;
        public override string ReasonPhrase => "Bad Request";
        protected override PipelineResponseHeaders HeadersCore => throw new NotImplementedException();
        public override Stream? ContentStream { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public override BinaryData Content => content;
        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => content;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(content);
        public override void Dispose() { }
    }
}
