using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Decisions;

namespace Meshstead.Core.Tests.Decisions;

public class DecisionProvidersTests
{
    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return respond(request);
        }
    }

    private static DecisionRequest SampleRequest() => new(
        "Need help designing a distributed locking protocol across 3 Postgres nodes.",
        new Dictionary<string, DecisionQuestion>(StringComparer.Ordinal)
        {
            ["should_respond"] = new NoulQuestion("Should the agent respond?", "Asked for help", "Casual chatter"),
            ["complexity"] = new ChoiceQuestion("Complexity?", new Dictionary<string, string>
            {
                ["simple"] = "Quick reply",
                ["complex"] = "Deep design",
            }),
        },
        "test");

    [Fact]
    public async Task gemini_provider_sends_v1beta_decisions_payload_and_parses_answers_and_usage()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {
                  "answers": {
                    "should_respond": { "type": "noul", "noul": 0.91, "confidence": 0.93 },
                    "complexity": {
                      "type": "choice",
                      "choice": "complex",
                      "confidence": 0.89,
                      "probabilities": { "simple": 0.11, "complex": 0.89 }
                    }
                  },
                  "usage": { "totalInputTokens": 128, "totalOutputTokens": 0 }
                }
                """,
                Encoding.UTF8,
                "application/json"),
        });

        var provider = new GeminiDecisionProvider();
        var access = new DecisionAccess(
            DecisionClassifierSetting.Gemini,
            "https://generativelanguage.googleapis.com/v1beta",
            "AIzaSyTestSecretKey1234567890",
            "gemini-decision-2",
            1500);

        var result = await provider.EvaluateAsync(SampleRequest(), access, new HttpMessageInvoker(handler), CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        result.InputTokens.ShouldBe(128);
        result.Answers["should_respond"].Noul.ShouldBe(0.91);
        result.Answers["should_respond"].Confidence.ShouldBe(0.93);
        result.Answers["complexity"].Choice.ShouldBe("complex");

        handler.LastRequest!.RequestUri!.AbsoluteUri.ShouldBe("https://generativelanguage.googleapis.com/v1beta/decisions");
        handler.LastRequest.Headers.GetValues("x-goog-api-key").Single().ShouldBe("AIzaSyTestSecretKey1234567890");

        using var doc = JsonDocument.Parse(handler.LastBody!);
        doc.RootElement.GetProperty("model").GetString().ShouldBe("gemini-decision-2");
        doc.RootElement.GetProperty("input").GetString()!.ShouldContain("distributed locking");
        doc.RootElement.GetProperty("questions").GetProperty("should_respond").GetProperty("criteria")
            .GetProperty("true_description").GetString().ShouldBe("Asked for help");
    }

    [Fact]
    public async Task jev_provider_sends_systemone_payload_and_derives_noul_confidence_when_omitted()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {
                  "model": "jev-1.16.0",
                  "answers": {
                    "should_respond": { "type": "noul", "noul": 0.05 },
                    "complexity": {
                      "type": "choice",
                      "choice": "simple",
                      "confidence": 0.92,
                      "probabilities": { "simple": 0.94, "complex": 0.06 }
                    }
                  },
                  "usage": { "input_tokens": 64, "output_tokens": 0 }
                }
                """,
                Encoding.UTF8,
                "application/json"),
        });

        var provider = new JevDecisionProvider();
        var access = new DecisionAccess(
            DecisionClassifierSetting.Jev,
            "https://api.typesafe.ai/v1",
            "ts_live_secret_token_1234567890",
            "jev-latest",
            1500);

        var result = await provider.EvaluateAsync(SampleRequest(), access, new HttpMessageInvoker(handler), CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        result.Model.ShouldBe("jev-1.16.0");
        result.InputTokens.ShouldBe(64);
        result.Answers["should_respond"].Noul.ShouldBe(0.05);
        result.Answers["should_respond"].Confidence.ShouldBe(0.90, tolerance: 0.001);
        result.Answers["complexity"].Choice.ShouldBe("simple");

        handler.LastRequest!.RequestUri!.AbsoluteUri.ShouldBe("https://api.typesafe.ai/v1/systemone");
        handler.LastRequest.Headers.Authorization!.Scheme.ShouldBe("Bearer");
        handler.LastRequest.Headers.Authorization.Parameter.ShouldBe("ts_live_secret_token_1234567890");

        using var doc = JsonDocument.Parse(handler.LastBody!);
        doc.RootElement.GetProperty("state").GetString()!.ShouldContain("distributed locking");
        doc.RootElement.GetProperty("questions").GetProperty("should_respond").GetProperty("criteria")
            .GetProperty("false").GetString().ShouldBe("Casual chatter");
    }

    [Fact]
    public async Task http_failure_scrubs_api_key_and_maps_status_to_fault()
    {
        const string secret = "sk-decision-secret-abcdef123456";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent($"Invalid key {secret}", Encoding.UTF8, "text/plain"),
        });

        var provider = new JevDecisionProvider();
        var access = new DecisionAccess(DecisionClassifierSetting.Jev, "https://api.typesafe.ai/v1", secret, "jev-latest", 1500);

        var result = await provider.EvaluateAsync(SampleRequest(), access, new HttpMessageInvoker(handler), CancellationToken.None);

        result.Succeeded.ShouldBeFalse();
        result.Fault.ShouldBe(DecisionFault.KeyRefused);
        result.StatusCode.ShouldBe(401);
        result.Diagnostic.ShouldNotBeNull();
        result.Diagnostic.ShouldNotContain(secret);
        result.Diagnostic.ShouldContain("[redacted]");
    }

    [Theory]
    [InlineData("""{"answers":{"should_respond":{"type":"noul","noul":-1}}}""")]
    [InlineData("""{"answers":{"should_respond":{"type":"noul","noul":0.2,"confidence":1.5}}}""")]
    public async Task malformed_out_of_range_probabilities_fail_open_as_invalid_response(string json)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });

        var provider = new JevDecisionProvider();
        var access = new DecisionAccess(DecisionClassifierSetting.Jev, "https://api.typesafe.ai/v1", "ts_key_1234567890", "jev-latest", 1500);

        var result = await provider.EvaluateAsync(SampleRequest(), access, new HttpMessageInvoker(handler), CancellationToken.None);

        result.Succeeded.ShouldBeFalse();
        result.Fault.ShouldBe(DecisionFault.InvalidResponse);
    }
}
