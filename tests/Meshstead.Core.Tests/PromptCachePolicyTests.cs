using Meshstead.Addressing;
using Meshstead.Agents;
using Meshstead.Rooms;
using Shouldly;

namespace Meshstead.Core.Tests;

public class PromptCachePolicyTests
{
    private static TurnContext InteractiveContext()
    {
        var person = new PersonId(Guid.NewGuid());
        return new(
            new OrgId(Guid.NewGuid()),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            person,
            new HashSet<PersonId> { person },
            new AgentId("jules"),
            null,
            [Initiators.Person(person)],
            new TurnId(Guid.NewGuid()));
    }

    private static TurnContext JobContext()
    {
        var person = new PersonId(Guid.NewGuid());
        return new(
            new OrgId(Guid.NewGuid()),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            person,
            new HashSet<PersonId> { person },
            new AgentId("jules"),
            null,
            [Initiators.Job(Guid.NewGuid())],
            new TurnId(Guid.NewGuid()));
    }

    [Fact]
    public void Settings_problem_validates_ttl_values_and_min_tokens()
    {
        new PromptCacheSettings().Problem().ShouldBeNull();

        new PromptCacheSettings { InteractiveTtlSeconds = 600 }.Problem()!
            .ShouldContain("InteractiveTtlSeconds");
        new PromptCacheSettings { ShortInteractiveTtlSeconds = 120 }.Problem()!
            .ShouldContain("ShortInteractiveTtlSeconds");
        new PromptCacheSettings { BackgroundTtlSeconds = 900 }.Problem()!
            .ShouldContain("BackgroundTtlSeconds");
        new PromptCacheSettings { ExtendedTtlMinTokens = -1 }.Problem()!
            .ShouldContain("ExtendedTtlMinTokens");
    }

    [Fact]
    public void Default_settings_keep_extended_anthropic_ttl_opt_in_at_5m()
    {
        var settings = new PromptCacheSettings();
        settings.EnableExtendedAnthropicTtl.ShouldBeFalse();

        var decision = PromptCachePolicy.Resolve(InteractiveContext(), "anthropic", 12_000, settings);
        decision.Tier.ShouldBe(PromptCacheTier.Interactive);
        decision.AllowExtendedAnthropicTtl.ShouldBeFalse();
        decision.SystemTtlSeconds.ShouldBe(300);
        decision.MessageTtlSeconds.ShouldBe(300);
        decision.EffectiveTtlSeconds.ShouldBe(300);
    }

    [Fact]
    public void Interactive_above_threshold_on_default_anthropic_uses_mixed_1h_system_5m_messages()
    {
        var settings = new PromptCacheSettings { EnableExtendedAnthropicTtl = true };
        var decision = PromptCachePolicy.Resolve(InteractiveContext(), "anthropic", 12_000, settings);

        decision.Tier.ShouldBe(PromptCacheTier.Interactive);
        decision.SystemTtlSeconds.ShouldBe(3600);
        decision.MessageTtlSeconds.ShouldBe(300);
        decision.EffectiveTtlSeconds.ShouldBe(3600);
        decision.AllowExtendedAnthropicTtl.ShouldBeTrue();
    }

    [Fact]
    public void Interactive_below_threshold_uses_5m_everywhere()
    {
        var settings = new PromptCacheSettings { ExtendedTtlMinTokens = 8000 };
        var decision = PromptCachePolicy.Resolve(InteractiveContext(), "anthropic", 4000, settings);

        decision.Tier.ShouldBe(PromptCacheTier.Interactive);
        decision.SystemTtlSeconds.ShouldBe(300);
        decision.MessageTtlSeconds.ShouldBe(300);
    }

    [Fact]
    public void Background_and_oneshot_calls_always_use_5m()
    {
        var settings = new PromptCacheSettings();

        var job = PromptCachePolicy.Resolve(JobContext(), "anthropic", 50_000, settings);
        job.Tier.ShouldBe(PromptCacheTier.Background);
        job.SystemTtlSeconds.ShouldBe(300);
        job.MessageTtlSeconds.ShouldBe(300);

        var oneShot = PromptCachePolicy.Resolve(InteractiveContext(), "anthropic", 50_000, settings, isOneShot: true);
        oneShot.Tier.ShouldBe(PromptCacheTier.Background);
        oneShot.SystemTtlSeconds.ShouldBe(300);
        oneShot.MessageTtlSeconds.ShouldBe(300);
    }

    [Fact]
    public void Custom_anthropic_base_url_downgrades_to_5m()
    {
        var settings = new PromptCacheSettings { EnableExtendedAnthropicTtl = true };
        var decision = PromptCachePolicy.Resolve(
            InteractiveContext(), "anthropic", 20_000, settings,
            baseUrl: "https://litellm.internal.example/anthropic");

        decision.AllowExtendedAnthropicTtl.ShouldBeFalse();
        decision.SystemTtlSeconds.ShouldBe(300);
        decision.MessageTtlSeconds.ShouldBe(300);
    }

    [Fact]
    public void ConversationThread_tracks_warm_cache_only_when_tokens_cached_and_clears_on_compaction()
    {
        var thread = new ConversationThread { Id = Guid.NewGuid(), RoomId = Guid.NewGuid(), OrgId = Guid.NewGuid() };
        var t0 = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

        // Prompt below min token threshold: neither read nor creation > 0 -> does not warm
        thread.Apply(new TurnStepDecided(
            Guid.NewGuid(), 1, Guid.NewGuid(), "jules", "hi", [],
            new TokenUsage("anthropic", "claude-sonnet-4", 500, 20, 0, CacheCreationInputTokens: 0, CacheTtlSeconds: 3600, CacheTier: PromptCacheTier.Interactive),
            t0));
        thread.PromptCache.ShouldBeEmpty();

        // Cache creation > 0 -> warms with 5s safety margin
        thread.Apply(new TurnStepDecided(
            Guid.NewGuid(), 1, Guid.NewGuid(), "jules", "hi", [],
            new TokenUsage("anthropic", "claude-sonnet-4", 10_000, 50, 0, CacheCreationInputTokens: 9000, CacheTtlSeconds: 3600, CacheTier: PromptCacheTier.Interactive),
            t0));
        thread.PromptCache.ShouldContainKey("jules");
        var state = thread.PromptCache["jules"];
        state.Tier.ShouldBe(PromptCacheTier.Interactive);
        state.TtlSeconds.ShouldBe(3600);
        state.WarmUntil.ShouldBe(t0 + TimeSpan.FromSeconds(3600 - 5));
        state.LastCacheCreationTokens.ShouldBe(9000);

        // Cache read refreshes WarmUntil
        var t1 = t0.AddMinutes(10);
        thread.Apply(new TurnStepDecided(
            Guid.NewGuid(), 2, Guid.NewGuid(), "jules", "hi again", [],
            new TokenUsage("anthropic", "claude-sonnet-4", 100, 30, 9000, CacheCreationInputTokens: 0, CacheTtlSeconds: 3600, CacheTier: PromptCacheTier.Interactive),
            t1));
        thread.PromptCache["jules"].WarmUntil.ShouldBe(t1 + TimeSpan.FromSeconds(3600 - 5));

        // Subsequent step with 0 read and 0 creation leaves existing state alone
        var t2 = t1.AddMinutes(1);
        thread.Apply(new TurnStepDecided(
            Guid.NewGuid(), 3, Guid.NewGuid(), "jules", "plain", [],
            new TokenUsage("anthropic", "claude-sonnet-4", 100, 10, 0, CacheCreationInputTokens: 0, CacheTtlSeconds: 300, CacheTier: PromptCacheTier.Interactive),
            t2));
        thread.PromptCache["jules"].WarmUntil.ShouldBe(t1 + TimeSpan.FromSeconds(3600 - 5));

        // Compaction clears warm cache
        thread.Apply(new ThreadCompacted(
            Guid.NewGuid(), thread.Id, thread.RoomId, thread.OrgId, Guid.NewGuid(), "jules",
            [], 10, "summary", null, t0.AddMinutes(5)));
        thread.PromptCache.ShouldBeEmpty();
    }

    [Fact]
    public void ConversationThread_persists_last_reasoning_effort_and_warm_cache_guard_pins_anthropic_only()
    {
        var thread = new ConversationThread { Id = Guid.NewGuid(), RoomId = Guid.NewGuid(), OrgId = Guid.NewGuid() };
        var t0 = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

        thread.Apply(new TurnStepDecided(
            Guid.NewGuid(), 1, Guid.NewGuid(), "jules", "hi", [],
            new TokenUsage("Claude", "claude-sonnet-4", 10_000, 50, 0, CacheCreationInputTokens: 9000, CacheTtlSeconds: 300, CacheTier: PromptCacheTier.Interactive, Effort: ReasoningEffort.Medium),
            t0));
        var warm = thread.PromptCache["jules"];
        warm.LastReasoningEffort.ShouldBe(ReasoningEffort.Medium);

        // Warm Anthropic cache with matching provider (case-insensitive) and model pins to LastReasoningEffort.
        WarmCacheEffortGuard.TryPin("anthropic", "claude", "claude-sonnet-4", warm, t0.AddMinutes(1), out var pinned).ShouldBeTrue();
        pinned.ShouldBe(ReasoningEffort.Medium);

        // Warm Anthropic cache with null LastReasoningEffort pins to null (keeps thinking off).
        var warmNoEffort = new PromptCacheState
        {
            Agent = "jules",
            Provider = "claude",
            Model = "claude-sonnet-4",
            WarmUntil = t0.AddMinutes(4),
            LastReasoningEffort = null,
        };
        WarmCacheEffortGuard.TryPin("anthropic", "claude", "claude-sonnet-4", warmNoEffort, t0.AddMinutes(1), out var pinnedNull).ShouldBeTrue();
        pinnedNull.ShouldBeNull();

        // Expired cache does NOT pin.
        WarmCacheEffortGuard.TryPin("anthropic", "claude", "claude-sonnet-4", warm, warm.WarmUntil, out _).ShouldBeFalse();

        // Non-Anthropic provider does NOT pin.
        WarmCacheEffortGuard.TryPin("openai-compatible", "claude", "claude-sonnet-4", warm, t0.AddMinutes(1), out _).ShouldBeFalse();

        // Different model or provider does NOT pin.
        WarmCacheEffortGuard.TryPin("anthropic", "claude", "claude-opus-4", warm, t0.AddMinutes(1), out _).ShouldBeFalse();
        WarmCacheEffortGuard.TryPin("anthropic", "other-anthropic", "claude-sonnet-4", warm, t0.AddMinutes(1), out _).ShouldBeFalse();

        // Null warm state does NOT pin.
        WarmCacheEffortGuard.TryPin("anthropic", "claude", "claude-sonnet-4", null, t0.AddMinutes(1), out _).ShouldBeFalse();
    }

    [Fact]
    public void MessageRecordProjection_maps_routing_note()
    {
        var proj = new MessageRecordProjection();
        var msgId = Guid.NewGuid();
        var threadId = Guid.NewGuid();
        var posted = new MessagePosted(
            msgId, threadId, Guid.NewGuid(), Guid.NewGuid(),
            AuthorKind.Agent, "jules", "hello", "room:x",
            DateTimeOffset.UtcNow, Guid.NewGuid(),
            Fallback: null,
            RoutingNote: "Reasoning effort: medium (auto).");

        var record = proj.Evolve(null, msgId, new JasperFx.Events.Event<MessagePosted>(posted) { StreamId = threadId, Version = 1 });
        record.ShouldNotBeNull();
        record.RoutingNote.ShouldBe("Reasoning effort: medium (auto).");
    }
}
