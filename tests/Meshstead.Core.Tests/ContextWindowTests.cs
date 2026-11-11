using System.Net;
using System.Text;
using Microsoft.Extensions.AI;
using Meshstead.Agents;
using Meshstead.Providers;

namespace Meshstead.Core.Tests;

/// <summary>How big a model's context window is taken to be: the agent's setting, an overflow's lesson, the provider's word, or a guess.</summary>
public class ContextWindowTests
{
    private const string TwoModels = """
        {"object":"list","data":[
          {"id":"small","context_length":8192},
          {"id":"big","context_length":131072,"context_window":4096,"max_model_len":2048,"meta":{"n_ctx":1024}}
        ]}
        """;

    [Fact]
    public void reads_context_length_for_the_named_model_only()
    {
        ContextWindows.FromModelsJson(TwoModels, "small").ShouldBe(8192);
        ContextWindows.FromModelsJson(TwoModels, "big").ShouldBe(131072);
        // Ordinal: a model id differing only in case is another model.
        ContextWindows.FromModelsJson(TwoModels, "BIG").ShouldBeNull();
    }

    [Fact]
    public void falls_back_through_context_window_max_model_len_and_meta_n_ctx()
    {
        ContextWindows.FromModelsJson("""{"data":[{"id":"m","context_window":4096,"max_model_len":2048,"meta":{"n_ctx":1024}}]}""", "m").ShouldBe(4096);
        ContextWindows.FromModelsJson("""{"data":[{"id":"m","max_model_len":2048,"meta":{"n_ctx":1024}}]}""", "m").ShouldBe(2048);
        ContextWindows.FromModelsJson("""{"data":[{"id":"m","meta":{"n_ctx":1024}}]}""", "m").ShouldBe(1024);
        // A field that is not a positive integer is skipped, not taken.
        ContextWindows.FromModelsJson("""{"data":[{"id":"m","context_length":"lots","context_window":0,"max_model_len":2048.5,"meta":{"n_ctx":1024}}]}""", "m").ShouldBe(1024);
    }

    [Fact]
    public void a_model_not_listed_or_without_a_length_is_null()
    {
        ContextWindows.FromModelsJson(TwoModels, "other").ShouldBeNull();
        ContextWindows.FromModelsJson("""{"data":[{"id":"m","owned_by":"deepseek"}]}""", "m").ShouldBeNull();
        ContextWindows.FromModelsJson("""{"data":{}}""", "m").ShouldBeNull();
        ContextWindows.FromModelsJson("[]", "m").ShouldBeNull();
        ContextWindows.FromModelsJson("not json", "m").ShouldBeNull();
        ContextWindows.FromModelsJson("", "m").ShouldBeNull();
    }

    [Fact]
    public void zero_or_negative_is_null()
    {
        ContextWindows.FromModelsJson("""{"data":[{"id":"m","context_length":0}]}""", "m").ShouldBeNull();
        ContextWindows.FromModelsJson("""{"data":[{"id":"m","context_length":-5}]}""", "m").ShouldBeNull();
        ContextWindows.FromModelsJson("""{"data":[{"id":"m","context_length":99999999999999}]}""", "m").ShouldBeNull();
    }

    [Fact]
    public void reads_the_limit_from_an_overflow_message()
    {
        ContextWindows.FromOverflowMessage("This model's maximum context length is 131,072 tokens").ShouldBe(131072);
        ContextWindows.FromOverflowMessage("prompt is too long").ShouldBeNull();
        ContextWindows.FromOverflowMessage("HTTP 400: This model's MAXIMUM CONTEXT LENGTH IS 65536 tokens. However, you requested 70000").ShouldBe(65536);
        ContextWindows.FromOverflowMessage("exceeds the context window of 32768 tokens").ShouldBe(32768);
        ContextWindows.FromOverflowMessage("the request exceeds the model's context length of 8192").ShouldBe(8192);
        ContextWindows.FromOverflowMessage("input is 9000 tokens, over the maximum of 4096").ShouldBe(4096);
        // llama.cpp's server states the slot's size after the phrase, in brackets.
        ContextWindows.FromOverflowMessage("request (9000 tokens) exceeds the available context size (8192 tokens), try increasing it").ShouldBe(8192);
        ContextWindows.FromOverflowMessage("input (9000 tokens) is larger than the max context size (8192 tokens). skipping").ShouldBe(8192);
        // Three digits or nine are not a window; a number before the phrase is not the limit.
        ContextWindows.FromOverflowMessage("maximum context length is 512 tokens").ShouldBeNull();
        ContextWindows.FromOverflowMessage("maximum context length is 123456789 tokens").ShouldBeNull();
        ContextWindows.FromOverflowMessage("you sent 70000 tokens; too long").ShouldBeNull();
    }

    [Fact]
    public void an_overflow_is_remembered_only_when_it_is_below_the_window_in_use()
    {
        var windows = new ContextWindows();

        windows.Learn("halo", "m", "maximum context length is 8000 tokens", inUse: 4000).ShouldBeFalse();
        windows.Learned("halo", "m").ShouldBeNull();

        windows.Learn("halo", "m", "maximum context length is 2000 tokens", inUse: 4000).ShouldBeTrue();
        windows.Learned("halo", "m").ShouldBe(2000);
        // Provider names ignore case, as they do everywhere; models do not.
        windows.Learned("HALO", "m").ShouldBe(2000);
        windows.Learned("halo", "M").ShouldBeNull();

        windows.Learn("halo", "m", "prompt is too long", inUse: 2000).ShouldBeFalse();
        windows.Learned("halo", "m").ShouldBe(2000);

        windows.Clear();
        windows.Learned("halo", "m").ShouldBeNull();
    }

    private sealed class Reporting(int? window) : IAgentChatClientFactory
    {
        public int Asked;
        public Task<bool> HasProviderAsync(string provider, CancellationToken ct) => Task.FromResult(true);
        public Task<IChatClient> CreateAsync(AgentDefinition agent, CancellationToken ct) => throw new NotSupportedException();
        public Task<ProviderModels> ListModelsAsync(string provider, CancellationToken ct) => throw new NotSupportedException();
        public Task<int?> ContextWindowAsync(string provider, string model, CancellationToken ct)
        {
            Asked++;
            return Task.FromResult(window);
        }
    }

    private static AgentDefinition Agent(int? window = null) => new() { Id = "jules", Provider = "halo", Model = "m", ContextWindow = window };

    [Fact]
    public async Task the_smaller_of_the_agents_setting_and_an_overflow_then_the_provider_then_the_default()
    {
        var windows = new ContextWindows();
        var provider = new Reporting(100_000);

        (await windows.WindowAsync(Agent(), new Reporting(null), assumed: 32_000, default)).ShouldBe(32_000);
        (await windows.WindowAsync(Agent(), provider, assumed: 32_000, default)).ShouldBe(100_000);

        windows.Learn("halo", "m", "maximum context length is 50000 tokens", inUse: 100_000).ShouldBeTrue();
        (await windows.WindowAsync(Agent(), provider, assumed: 32_000, default)).ShouldBe(50_000);

        // The agent's setting overrules the provider, which is not asked at all...
        provider.Asked = 0;
        (await windows.WindowAsync(Agent(40_000), provider, assumed: 32_000, default)).ShouldBe(40_000);
        provider.Asked.ShouldBe(0);
        // ...but not what an overflow taught: the server's own refusal is the ground truth, so a larger setting gives way.
        (await windows.WindowAsync(Agent(200_000), provider, assumed: 32_000, default)).ShouldBe(50_000);
        provider.Asked.ShouldBe(0);
    }

    /// <summary>A clock tests move by hand.</summary>
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Answers every request with one canned response, and counts them.</summary>
    private sealed class Canned(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public int Requests;
        public HttpStatusCode Status = status;
        public string Body = body;
        public string? Authorization;
        public Uri? Url;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Authorization = request.Headers.Authorization?.ToString();
            Url = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") });
        }
    }

    private const string Key = "sk-test-0123456789abcdef";

    private static OpenAiCompatibleClientFactory Factory(Canned handler, ManualClock clock)
    {
        var configured = new Dictionary<string, ProviderSettings>
        {
            ["halo"] = new(ProviderKinds.OpenAiCompatible, "http://halo.test/v1", Key),
            ["echo"] = new(ProviderKinds.Echo, null, null),
        };
        // Configured providers never touch the store.
        return new OpenAiCompatibleClientFactory(new ProviderDirectory(configured, null!, null!), new HttpClient(handler), clock);
    }

    [Fact]
    public async Task the_provider_is_asked_once_an_hour_per_model()
    {
        var handler = new Canned(HttpStatusCode.OK, TwoModels);
        var clock = new ManualClock();
        var factory = Factory(handler, clock);

        (await factory.ContextWindowAsync("halo", "big", default)).ShouldBe(131072);
        handler.Url!.ToString().ShouldBe("http://halo.test/v1/models");
        handler.Authorization.ShouldBe("Bearer " + Key);
        (await factory.ContextWindowAsync("HALO", "big", default)).ShouldBe(131072);
        handler.Requests.ShouldBe(1);

        (await factory.ContextWindowAsync("halo", "small", default)).ShouldBe(8192);
        handler.Requests.ShouldBe(2);

        clock.Now += TimeSpan.FromMinutes(59);
        (await factory.ContextWindowAsync("halo", "big", default)).ShouldBe(131072);
        handler.Requests.ShouldBe(2);
        clock.Now += TimeSpan.FromMinutes(2);
        (await factory.ContextWindowAsync("halo", "big", default)).ShouldBe(131072);
        handler.Requests.ShouldBe(3);
    }

    [Fact]
    public async Task a_failed_listing_is_null_for_five_minutes()
    {
        var handler = new Canned(HttpStatusCode.Unauthorized, """{"error":{"message":"bad key sk-test-0123456789abcdef"}}""");
        var clock = new ManualClock();
        var factory = Factory(handler, clock);

        (await factory.ContextWindowAsync("halo", "big", default)).ShouldBeNull();
        handler.Status = HttpStatusCode.OK;
        handler.Body = TwoModels;
        clock.Now += TimeSpan.FromMinutes(4);
        (await factory.ContextWindowAsync("halo", "big", default)).ShouldBeNull();
        handler.Requests.ShouldBe(1);

        clock.Now += TimeSpan.FromMinutes(2);
        (await factory.ContextWindowAsync("halo", "big", default)).ShouldBe(131072);
        handler.Requests.ShouldBe(2);
    }

    [Fact]
    public async Task echo_reports_no_window()
    {
        var handler = new Canned(HttpStatusCode.OK, TwoModels);
        var factory = Factory(handler, new ManualClock());

        (await factory.ContextWindowAsync("echo", "big", default)).ShouldBeNull();
        handler.Requests.ShouldBe(0);
    }
}
