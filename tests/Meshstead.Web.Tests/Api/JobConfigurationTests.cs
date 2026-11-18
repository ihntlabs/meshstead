using Microsoft.Extensions.Configuration;
using Meshstead.Jobs;

namespace Meshstead.Web.Tests.Api;

/// <summary>What <c>Meshstead:Jobs:*</c> sets: the one job setting, the daily token budget.</summary>
public class JobConfigurationTests
{
    private static IConfiguration Config(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();

    [Fact]
    public void nothing_configured_is_one_million_tokens_a_day()
    {
        JobConfiguration.Read(Config()).DailyTokens.ShouldBe(1_000_000);
    }

    [Fact]
    public void the_daily_budget_is_read_from_meshstead_jobs_dailytokens()
    {
        // The admin's way to change the budget today; a misspelled key would be ignored without a word.
        JobConfiguration.Read(Config(("Meshstead:Jobs:DailyTokens", "250000"))).DailyTokens.ShouldBe(250_000);
    }
}
