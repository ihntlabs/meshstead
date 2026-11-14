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
    public void a_new_turn_settings_has_a_one_minute_short_card_life() =>
        new TurnSettings().OptionalApprovalLifetime.ShouldBe(TimeSpan.FromSeconds(60));

    [Fact]
    public void nothing_configured_is_a_one_minute_short_card_life() =>
        TurnConfiguration.Read(Config()).OptionalApprovalLifetime.ShouldBe(TimeSpan.FromSeconds(60));

    [Fact]
    public void the_short_card_life_is_read_from_its_key() =>
        TurnConfiguration.Read(Config(("Meshstead:Approvals:OptionalExpireSeconds", "90"))).OptionalApprovalLifetime
            .ShouldBe(TimeSpan.FromSeconds(90));

    [Fact]
    public void a_short_card_life_equal_to_the_long_one_is_accepted()
    {
        var turns = TurnConfiguration.Read(Config(("Meshstead:Approvals:OptionalExpireSeconds", "86400"), ("Meshstead:Approvals:ExpireHours", "24")));
        turns.OptionalApprovalLifetime.ShouldBe(turns.ApprovalLifetime);
        Should.NotThrow(() => TurnConfiguration.Validate(turns));
    }

    [Theory]
    [InlineData("0", "24", "Meshstead:Approvals:OptionalExpireSeconds is 0; it must be more than 0.")]
    [InlineData("-5", "24", "Meshstead:Approvals:OptionalExpireSeconds is -5; it must be more than 0.")]
    // One second past the long card's day.
    [InlineData("86401", "24", "Meshstead:Approvals:OptionalExpireSeconds is 86401; it must not be more than Meshstead:Approvals:ExpireHours (86400 s).")]
    [InlineData("60", "0", "Meshstead:Approvals:ExpireHours is 0; it must be more than 0.")]
    public void a_card_life_that_cannot_hold_stops_startup_naming_its_key(string optionalSeconds, string expireHours, string expected)
    {
        var turns = TurnConfiguration.Read(Config(
            ("Meshstead:Approvals:OptionalExpireSeconds", optionalSeconds), ("Meshstead:Approvals:ExpireHours", expireHours)));
        Should.Throw<InvalidOperationException>(() => TurnConfiguration.Validate(turns)).Message.ShouldStartWith(expected, Case.Sensitive);
    }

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
