using Meshstead.Agents;
using Meshstead.Providers;
using Microsoft.Extensions.AI;

namespace Meshstead.Core.Tests;

public class ProviderFallbackTests
{
    [Fact]
    public void a_usage_limit_moves() =>
        ProviderFallback.ReasonFor(new ProviderException("limit", ErrorDecision.Fail, null, usageLimit: true), false).ShouldBe(FallbackReason.UsageLimit);

    [Fact]
    public void a_transient_error_moves_as_not_answering() =>
        ProviderFallback.ReasonFor(new ProviderException("HTTP 503: busy", ErrorDecision.Retry, 503), false).ShouldBe(FallbackReason.NotAnswering);

    [Fact]
    public void a_timeout_moves_as_not_answering() =>
        ProviderFallback.ReasonFor(new OperationCanceledException(), timedOut: true).ShouldBe(FallbackReason.NotAnswering);

    [Theory, InlineData(401, FallbackReason.KeyRefused), InlineData(403, FallbackReason.KeyRefused), InlineData(404, FallbackReason.ModelMissing),
        InlineData(402, FallbackReason.UsageLimit)]
    public void an_auth_or_missing_model_answer_moves(int status, FallbackReason reason) =>
        ProviderFallback.ReasonFor(new ProviderException("no", ErrorDecision.Fail, status), false).ShouldBe(reason);

    [Fact]
    public void a_bad_request_or_a_full_context_does_not_move()
    {
        ProviderFallback.ReasonFor(new ProviderException("HTTP 400: bad", ErrorDecision.Fail, 400), false).ShouldBeNull();
        ProviderFallback.ReasonFor(new ProviderException("context length", ErrorDecision.Compress, 400), false).ShouldBeNull();
    }

    [Fact]
    public void a_prompt_that_was_never_sent_does_not_move() =>
        ProviderFallback.ReasonFor(new ProviderException("x", ErrorDecision.Retry, null, notSent: true), false).ShouldBeNull();

    [Fact]
    public void a_failure_is_skipped_for_ten_minutes()
    {
        var time = new ManualTime();
        var skips = new ProviderSkips(time);
        skips.Fail("Chat", "m", FallbackReason.UsageLimit);

        skips.Skipped("chat", "m").ShouldBe(FallbackReason.UsageLimit);
        skips.Skipped("chat", "M").ShouldBeNull();
        time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        skips.Skipped("chat", "m").ShouldBe(FallbackReason.UsageLimit);
        time.Advance(TimeSpan.FromSeconds(1));
        skips.Skipped("chat", "m").ShouldBeNull();
    }

    [Fact]
    public void pick_passes_a_skipped_entry()
    {
        var skips = new ProviderSkips(new ManualTime());
        skips.Fail("primary", "m", FallbackReason.UsageLimit);

        ProviderChain.Pick(Agent("primary", "m", ("b", "m1"), ("c", "m2")), 0, skips).ShouldBe(new ChainPick(1, 0, FallbackReason.UsageLimit));
    }

    [Fact]
    public void pick_starts_from_the_top_when_from_is_past_the_chain()
    {
        var skips = new ProviderSkips(new ManualTime());
        ProviderChain.Pick(Agent("p", "m"), 1, skips).ShouldBe(new ChainPick(0, null, null));

        skips.Fail("p", "m", FallbackReason.UsageLimit);
        ProviderChain.Pick(Agent("p", "m", ("b", "m1")), 2, skips).ShouldBe(new ChainPick(1, 0, FallbackReason.UsageLimit));
    }

    [Fact]
    public void pick_keeps_from_when_every_entry_left_is_skipped()
    {
        var skips = new ProviderSkips(new ManualTime());
        foreach (var (p, m) in new[] { ("p", "m"), ("b", "m1"), ("c", "m2") }) skips.Fail(p, m, FallbackReason.NotAnswering);

        ProviderChain.Pick(Agent("p", "m", ("b", "m1"), ("c", "m2")), 1, skips).Entry.ShouldBe(1);
    }

    [Fact]
    public void the_line_names_who_answered_and_why() =>
        FallbackLine.For(new("deepseek", "deepseek-flash"), new("chatgpt", "gpt-6-luna"), FallbackReason.UsageLimit)
            .ShouldBe("Answered with deepseek-flash: gpt-6-luna hit its usage limit.");

    [Fact]
    public void the_line_names_providers_when_the_models_match() =>
        FallbackLine.For(new("openrouter", "m"), new("halo", "m"), FallbackReason.NotAnswering).ShouldBe("Answered with openrouter: halo isn't answering.");

    [Theory, InlineData(FallbackReason.KeyRefused, "refused its key"), InlineData(FallbackReason.ModelMissing, "isn't available"),
        InlineData(FallbackReason.Unusable, "can't be used")]
    public void the_line_words_the_other_reasons(FallbackReason reason, string why) =>
        FallbackLine.For(new("b", "to"), new("a", "from"), reason).ShouldBe($"Answered with to: from {why}.");

    [Fact]
    public void a_backup_entry_uses_its_providers_window()
    {
        var agent = Agent("a", "m", ("b", "m2"));
        agent.ContextWindow = 50_000;
        agent.Tools = ["read_file"];

        var backup = agent.On(1);
        backup.Provider.ShouldBe("b");
        backup.Model.ShouldBe("m2");
        backup.ContextWindow.ShouldBeNull();
        backup.Id.ShouldBe(agent.Id);
        backup.Tools.ShouldBe(["read_file"]);
        agent.On(0).ShouldBeSameAs(agent);
    }

    [Fact]
    public async Task scrubbing_keeps_the_usage_limit_mark()
    {
        var client = new ScrubbingChatClient(new Throwing(), "secret");

        var e = await Should.ThrowAsync<ProviderException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        e.UsageLimit.ShouldBeTrue();
    }

    private static AgentDefinition Agent(string provider, string model, params (string Provider, string Model)[] fallbacks) => new()
    {
        Id = "ada",
        Provider = provider,
        Model = model,
        Fallbacks = [.. fallbacks.Select(f => new ProviderChoice(f.Provider, f.Model))],
    };

    private sealed class Throwing : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new ProviderException("limit", ErrorDecision.Fail, 429, usageLimit: true);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
