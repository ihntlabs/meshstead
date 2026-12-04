using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Turns;

public class TurnGuardsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void default_max_steps_is_raised_to_250_with_time_and_token_guards()
    {
        var settings = new TurnSettings();
        TurnSettings.DefaultMaxSteps.ShouldBe(250);
        settings.MaxSteps.ShouldBe(250);
        settings.MaxTurnDuration.ShouldBe(TimeSpan.FromMinutes(30));
        settings.MaxTurnTokens.ShouldBe(5_000_000);
        settings.GuardProblem().ShouldBeNull();
    }

    [Fact]
    public void step_duration_and_token_guards_trigger_cleanly()
    {
        var settings = new TurnSettings
        {
            MaxSteps = 10,
            MaxTurnDuration = TimeSpan.FromMinutes(5),
            MaxTurnTokens = 100_000,
        };
        var ok = new TurnRecord { StartedAt = T0, InputTokens = 40_000, OutputTokens = 10_000 };
        TurnGuards.Check(ok, step: 10, settings, T0.AddMinutes(4), "Jules").ShouldBeNull();

        var stepHit = TurnGuards.Check(ok, step: 11, settings, T0.AddMinutes(4), "Jules").ShouldNotBeNull();
        stepHit.Kind.ShouldBe(TurnGuardKind.Step);
        stepHit.SystemNote.ShouldBe(TurnGuards.StepLimitNote);
        stepHit.FailureReason.ShouldStartWith("step limit:");

        var timeHit = TurnGuards.Check(ok, step: 5, settings, T0.AddMinutes(5), "Jules").ShouldNotBeNull();
        timeHit.Kind.ShouldBe(TurnGuardKind.Duration);
        timeHit.SystemNote.ShouldBe(TurnGuards.TimeLimitNote);
        timeHit.FailureReason.ShouldStartWith("time limit:");
        timeHit.UserMessage.ShouldContain("5 minutes");

        var tokenRecord = new TurnRecord { StartedAt = T0, InputTokens = 90_000, OutputTokens = 10_000 };
        var tokenHit = TurnGuards.Check(tokenRecord, step: 5, settings, T0.AddMinutes(1), "Jules").ShouldNotBeNull();
        tokenHit.Kind.ShouldBe(TurnGuardKind.TokenBudget);
        tokenHit.SystemNote.ShouldBe(TurnGuards.TokenLimitNote);
        tokenHit.FailureReason.ShouldStartWith("token budget:");
        tokenHit.UserMessage.ShouldContain("100,000");
    }

    [Fact]
    public void zero_duration_or_zero_tokens_disables_those_guards()
    {
        var settings = new TurnSettings
        {
            MaxSteps = 250,
            MaxTurnDuration = TimeSpan.Zero,
            MaxTurnTokens = 0,
        };
        var heavy = new TurnRecord { StartedAt = T0, InputTokens = 50_000_000, OutputTokens = 1_000_000 };

        TurnGuards.Check(heavy, step: 200, settings, T0.AddHours(5), "Jules").ShouldBeNull();
    }

    [Fact]
    public void invalid_guard_settings_report_clear_setting_names()
    {
        new TurnSettings { MaxTurnDuration = TimeSpan.FromSeconds(-1) }.GuardProblem()
            .ShouldNotBeNull().ShouldContain("Meshstead:Turns:MaxDurationSeconds");
        new TurnSettings { MaxTurnTokens = -1 }.GuardProblem()
            .ShouldNotBeNull().ShouldContain("Meshstead:Turns:MaxTokens");
        new TurnSettings { DoomLoopNudgeThreshold = -1 }.GuardProblem()
            .ShouldNotBeNull().ShouldContain("Meshstead:Turns:DoomLoopNudgeThreshold");
        new TurnSettings { DoomLoopBreakThreshold = -1 }.GuardProblem()
            .ShouldNotBeNull().ShouldContain("Meshstead:Turns:DoomLoopBreakThreshold");
    }
}
