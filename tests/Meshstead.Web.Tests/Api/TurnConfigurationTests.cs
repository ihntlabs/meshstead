using Microsoft.Extensions.Configuration;
using Wolverine;
using Meshstead.Turns;

namespace Meshstead.Web.Tests.Api;

/// <summary>What <c>Meshstead:Turns:*</c> sets, and the limits a host refuses to start without.</summary>
public class TurnConfigurationTests
{
    private static IConfiguration Config(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();

    [Fact]
    public void nothing_configured_is_the_defaults()
    {
        var turns = TurnConfiguration.Read(Config());
        turns.Timeout.ShouldBe(TurnSettings.DefaultTimeout);
        turns.MaxSteps.ShouldBe(new TurnSettings().MaxSteps);
        // Pinned to the number: raised from 60 to 250 alongside configurable wall-clock time and token-budget guards.
        turns.MaxSteps.ShouldBe(250);
        turns.MaxTurnDuration.ShouldBe(TurnSettings.DefaultMaxTurnDuration);
        turns.MaxTurnTokens.ShouldBe(TurnSettings.DefaultMaxTurnTokens);
        turns.ApprovalLifetime.ShouldBe(TurnSettings.DefaultApprovalLifetime);
    }

    [Fact]
    public void every_documented_turn_setting_is_read()
    {
        var turns = TurnConfiguration.Read(Config(
            ("Meshstead:Turns:TimeoutSeconds", "150"), ("Meshstead:Turns:MaxSteps", "3"), ("Meshstead:Approvals:ExpireHours", "2")));
        turns.Timeout.ShouldBe(TimeSpan.FromSeconds(150));
        turns.MaxSteps.ShouldBe(3);
        turns.ApprovalLifetime.ShouldBe(TimeSpan.FromHours(2));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(90)] // a call started 60 s after its step, running 90 s, ends exactly as the 150 s lease does
    public void a_timeout_too_short_for_a_tool_call_is_refused(int seconds)
    {
        var turns = TurnConfiguration.Read(Config(("Meshstead:Turns:TimeoutSeconds", seconds.ToString())));
        Should.Throw<InvalidOperationException>(() => TurnConfiguration.Validate(turns)).Message
            .ShouldStartWith($"Meshstead:Turns:TimeoutSeconds is too short: the timeout is {seconds} s; it must be at least 91 s.");
    }

    [Theory]
    [InlineData(91)]
    [InlineData(120)]
    public void a_timeout_that_holds_a_tool_call_is_accepted(int seconds)
    {
        var turns = TurnConfiguration.Read(Config(("Meshstead:Turns:TimeoutSeconds", seconds.ToString())));
        // An ordinary call fits the lease; a long one moves the lease itself (TurnLease), so it needs no room here.
        (TurnSettings.Lease(turns.Timeout) - turns.ToolStartWindow - TurnSettings.OrdinaryCallLimit).ShouldBeGreaterThan(TimeSpan.Zero);
        Should.NotThrow(() => TurnConfiguration.Validate(turns));
    }

    [Fact]
    public void an_approval_life_of_zero_stops_startup_naming_its_key()
    {
        var turns = TurnConfiguration.Read(Config(("Meshstead:Approvals:ExpireHours", "0")));
        Should.Throw<InvalidOperationException>(() => TurnConfiguration.Validate(turns)).Message
            .ShouldStartWith("Meshstead:Approvals:ExpireHours is 0; it must be more than 0.", Case.Sensitive);
    }

    [Fact]
    public void an_approval_life_over_thirty_days_stops_startup_naming_its_key()
    {
        Should.NotThrow(() => TurnConfiguration.Validate(TurnConfiguration.Read(Config(("Meshstead:Approvals:ExpireHours", "720")))));
        var turns = TurnConfiguration.Read(Config(("Meshstead:Approvals:ExpireHours", "721")));
        Should.Throw<InvalidOperationException>(() => TurnConfiguration.Validate(turns)).Message
            .ShouldStartWith("Meshstead:Approvals:ExpireHours is 721; it must be at most 720 (30 days).", Case.Sensitive);
    }

    [Fact]
    public void an_approval_life_too_long_to_count_is_refused_in_the_same_words()
    {
        // Too many hours for a TimeSpan: refused with the setting's own sentence, not an overflow.
        Should.Throw<InvalidOperationException>(() => TurnConfiguration.Read(Config(("Meshstead:Approvals:ExpireHours", "1e300")))).Message
            .ShouldStartWith("Meshstead:Approvals:ExpireHours is 1E+300; it must be at most 720 (30 days).", Case.Sensitive);
    }

    /// <summary>The short-card setting was removed: a value left in a deployment's config is not read, even one that once stopped startup.</summary>
    [Fact]
    public void a_leftover_short_card_setting_is_ignored() =>
        Should.NotThrow(() => TurnConfiguration.Validate(TurnConfiguration.Read(Config(("Meshstead:Approvals:OptionalExpireSeconds", "0")))));

    [Fact]
    public void a_step_limit_below_one_is_refused() =>
        Should.Throw<InvalidOperationException>(() => TurnConfiguration.Validate(TurnConfiguration.Read(Config(("Meshstead:Turns:MaxSteps", "0")))))
            .Message.ShouldStartWith("Meshstead:Turns:MaxSteps is too small");
}

[Collection("meshstead")]
public class TurnConfigurationHostTests(MeshsteadFixture fixture)
{
    [Fact]
    public async Task the_host_refuses_to_start_with_a_timeout_too_short_for_a_tool_call()
    {
        // Startup, not the first tool call: building and starting the host throws, naming the setting.
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var host = await AlbaHost.For<Program>(x =>
            {
                x.UseSetting("ConnectionStrings:Meshstead", fixture.ConnectionString);
                x.UseSetting("Meshstead:DataDir", fixture.DataDir);
                x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
                x.UseSetting("Meshstead:Turns:TimeoutSeconds", "60");
                x.ConfigureServices(services => services.DisableAllExternalWolverineTransports());
            });
        });
        ex.Message.ShouldContain("Meshstead:Turns:TimeoutSeconds");
    }
}
