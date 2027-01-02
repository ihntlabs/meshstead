using Meshstead.Providers;

namespace Meshstead.Core.Tests.Providers;

public class OllamaModelNameTests
{
    private const string ValidHexUpper = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
    private const string ValidHexLower = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("llama3.2", "llama3.2", "llama3.2:latest")]
    [InlineData("llama3.2:3b", "llama3.2:3b", "llama3.2:3b")]
    [InlineData("  qwen2.5-coder:14b  ", "qwen2.5-coder:14b", "qwen2.5-coder:14b")]
    [InlineData("nomic-embed-text", "nomic-embed-text", "nomic-embed-text:latest")]
    [InlineData("ollama pull llama3.2:3b", "llama3.2:3b", "llama3.2:3b")]
    [InlineData("OLLAMA   PULL   llama3.2", "llama3.2", "llama3.2:latest")]
    [InlineData("Ollama\tRun\t  nomic-embed-text", "nomic-embed-text", "nomic-embed-text:latest")]
    [InlineData("library/llama3.2", "library/llama3.2", "library/llama3.2:latest")]
    [InlineData("bartowski/Llama-3.2-3B-GGUF:Q4_K_M", "bartowski/Llama-3.2-3B-GGUF:Q4_K_M", "bartowski/Llama-3.2-3B-GGUF:Q4_K_M")]
    [InlineData("hf.co/bartowski/Llama-3.2-3B-Instruct-GGUF:Q4_K_M", "hf.co/bartowski/Llama-3.2-3B-Instruct-GGUF:Q4_K_M", "hf.co/bartowski/Llama-3.2-3B-Instruct-GGUF:Q4_K_M")]
    [InlineData("HF.CO/bartowski/Llama-3.2-3B-Instruct-GGUF:Q4_K_M", "hf.co/bartowski/Llama-3.2-3B-Instruct-GGUF:Q4_K_M", "hf.co/bartowski/Llama-3.2-3B-Instruct-GGUF:Q4_K_M")]
    [InlineData("HuggingFace.co/bartowski/Llama-3.2-3B-Instruct-GGUF", "hf.co/bartowski/Llama-3.2-3B-Instruct-GGUF", "hf.co/bartowski/Llama-3.2-3B-Instruct-GGUF:latest")]
    [InlineData("HUGGINGFACE.CO/org/repo:Q8_0", "hf.co/org/repo:Q8_0", "hf.co/org/repo:Q8_0")]
    [InlineData("REGISTRY.OLLAMA.AI/library/llama3.2:3b", "registry.ollama.ai/library/llama3.2:3b", "registry.ollama.ai/library/llama3.2:3b")]
    public void parses_valid_models_and_normalizes_registries(string raw, string expectedSubmitted, string expectedCanonical)
    {
        OllamaModelName.TryParse(raw, out var submitted, out var canonical, out var error).ShouldBeTrue();
        error.ShouldBeNull();
        submitted.ShouldBe(expectedSubmitted);
        canonical.ShouldBe(expectedCanonical);
    }

    [Fact]
    public void parses_and_lowercases_sha256_digests_with_and_without_tag()
    {
        var withoutTag = $"llama3.2@sha256:{ValidHexUpper}";
        OllamaModelName.TryParse(withoutTag, out var sub1, out var can1, out var err1).ShouldBeTrue();
        err1.ShouldBeNull();
        sub1.ShouldBe($"llama3.2@sha256:{ValidHexLower}");
        can1.ShouldBe($"llama3.2@sha256:{ValidHexLower}");

        var withTag = $"hf.co/bartowski/Model:Q4_K_M@sha256:{ValidHexUpper}";
        OllamaModelName.TryParse(withTag, out var sub2, out var can2, out var err2).ShouldBeTrue();
        err2.ShouldBeNull();
        sub2.ShouldBe($"hf.co/bartowski/Model:Q4_K_M@sha256:{ValidHexLower}");
        can2.ShouldBe($"hf.co/bartowski/Model:Q4_K_M@sha256:{ValidHexLower}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ollama pull")]
    [InlineData("ollama pull a b")]
    [InlineData("llama..3")]
    [InlineData("..")]
    [InlineData("owner/repo..x")]
    [InlineData("owner..x/repo")]
    [InlineData("hf.co/owner/repo..x")]
    [InlineData("model:Q4..K")]
    [InlineData("model@sha256:..")]
    [InlineData("169.254.169.254/a/b")]
    [InlineData("evil.lan:5000/a/b")]
    [InlineData("evil.lan/a/b")]
    [InlineData("localhost/a/b")]
    [InlineData("LOCALHOST/model")]
    [InlineData("evil.lan:5000/model")]
    [InlineData("my.namespace/model")]
    [InlineData("a/b/c/d")]
    [InlineData("/llama3.2")]
    [InlineData("llama3.2/")]
    [InlineData("owner//repo")]
    [InlineData("./llama3.2")]
    [InlineData("owner/./repo")]
    [InlineData("http://evil.lan/model")]
    [InlineData("llama3.2\\bad")]
    [InlineData("llama3.2?foo=1")]
    [InlineData("llama3.2#frag")]
    [InlineData("llama3.2%20tag")]
    [InlineData("llama3.2\nbad")]
    [InlineData("llama3.2\u202Ebad")]
    [InlineData("llama3.2\u200B")]
    [InlineData("llama3.2:tag:extra")]
    [InlineData("llama3.2@sha256:short")]
    [InlineData("llama3.2@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("-leading-dash")]
    [InlineData("model:-tag")]
    public void rejects_invalid_and_unsafe_model_names(string? raw)
    {
        OllamaModelName.TryParse(raw, out var submitted, out var canonical, out var error).ShouldBeFalse();
        submitted.ShouldBeEmpty();
        canonical.ShouldBeEmpty();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void enforces_length_boundaries()
    {
        // Segment max is 128, so use valid 2-segment name totaling 200 and 201 chars.
        var ns = new string('a', 64);
        var model200 = new string('b', 128);
        // ns (64) + "/" (1) + model (128) = 193; add 7-char tag ":123456" => 200.
        var exact200 = $"{ns}/{model200}:123456";
        exact200.Length.ShouldBe(200);
        OllamaModelName.TryParse(exact200, out _, out _, out _).ShouldBeTrue();

        var over200 = $"{ns}/{model200}:1234567";
        over200.Length.ShouldBe(201);
        OllamaModelName.TryParse(over200, out _, out _, out _).ShouldBeFalse();

        // Raw length > 260 is rejected even with cli prefix.
        var over260 = "ollama pull " + new string('x', 249);
        over260.Length.ShouldBe(261);
        OllamaModelName.TryParse(over260, out _, out _, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("llama3.2", "llama3.2:latest", true)]
    [InlineData("LLAMA3.2", "llama3.2:LATEST", true)]
    [InlineData("library/llama3.2", "llama3.2:latest", true)]
    [InlineData("registry.ollama.ai/library/llama3.2:latest", "llama3.2", true)]
    [InlineData("huggingface.co/bartowski/Llama-3.2-3B-GGUF:Q4_K_M", "hf.co/bartowski/llama-3.2-3b-gguf:q4_k_m", true)]
    [InlineData("llama3.2:3b", "llama3.2:latest", false)]
    [InlineData("llama3.2", "qwen2.5", false)]
    [InlineData("legacy:weird:tag", "LEGACY:WEIRD:TAG", true)]
    [InlineData(null, "llama3.2", false)]
    public void compares_model_equivalence(string? a, string? b, bool expected) =>
        OllamaModelName.Equivalent(a, b).ShouldBe(expected);

    [Fact]
    public void active_key_is_length_prefixed_and_collision_free()
    {
        var k1 = OllamaModelPull.LiveActiveKey("Ollama|a", "b");
        var k2 = OllamaModelPull.LiveActiveKey("Ollama", "a|b");
        k1.ShouldNotBe(k2);
        k1.ShouldBe("8:ollama|a|b");
        k2.ShouldBe("6:ollama|a|b");

        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        OllamaModelPull.TerminalActiveKey("Ollama", "Llama3.2:latest", id)
            .ShouldBe($"6:ollama|llama3.2:latest|{id:N}");
    }

    [Fact]
    public void cancellation_registry_tracks_queued_intents_ttl_and_disposal_safely()
    {
        var now = new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var clock = new FixedClock(now);
        var registry = new OllamaPullCancellationRegistry(clock);

        var orgA = Guid.NewGuid();
        var orgB = Guid.NewGuid();
        var queuedId = Guid.NewGuid();

        // Cancel before register (queued pull).
        registry.RequestCancel(queuedId).ShouldBeFalse();
        registry.IsCancelRequested(queuedId).ShouldBeTrue();

        using var queuedCts = new CancellationTokenSource();
        using (registry.Register(queuedId, orgA, "ollama", queuedCts))
        {
            queuedCts.IsCancellationRequested.ShouldBeTrue();
        }

        // Calling RequestCancel after unregister/dispose never throws ObjectDisposedException.
        var disposedCts = new CancellationTokenSource();
        var activeId = Guid.NewGuid();
        var reg = registry.Register(activeId, orgA, "ollama", disposedCts);
        reg.Dispose();
        disposedCts.Dispose();
        registry.RequestCancel(activeId).ShouldBeFalse();

        // CancelForProvider is scoped by org and case-insensitive provider name.
        using var ctsMatch = new CancellationTokenSource();
        using var ctsOtherOrg = new CancellationTokenSource();
        using var ctsOtherProvider = new CancellationTokenSource();
        using var r1 = registry.Register(Guid.NewGuid(), orgA, "Ollama-GPU", ctsMatch);
        using var r2 = registry.Register(Guid.NewGuid(), orgB, "Ollama-GPU", ctsOtherOrg);
        using var r3 = registry.Register(Guid.NewGuid(), orgA, "ollama-cpu", ctsOtherProvider);

        registry.CancelForProvider(orgA, "ollama-gpu").ShouldBe(1);
        ctsMatch.IsCancellationRequested.ShouldBeTrue();
        ctsOtherOrg.IsCancellationRequested.ShouldBeFalse();
        ctsOtherProvider.IsCancellationRequested.ShouldBeFalse();

        // Intent expires after TTL.
        var expiringId = Guid.NewGuid();
        registry.RequestCancel(expiringId);
        clock.Advance(OllamaPullCancellationRegistry.IntentTtl + TimeSpan.FromSeconds(1));
        registry.IsCancelRequested(expiringId).ShouldBeFalse();
    }

    private sealed class FixedClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
