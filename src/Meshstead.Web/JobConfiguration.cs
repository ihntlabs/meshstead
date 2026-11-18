using Meshstead.Jobs;

namespace Meshstead.Web;

/// <summary>Job settings from configuration (<c>Meshstead:Jobs:*</c>).</summary>
public static class JobConfiguration
{
    public static JobSettings Read(IConfiguration config) => new()
    {
        DailyTokens = config.GetSection(JobSettings.Section).GetValue("DailyTokens", JobSettings.DefaultDailyTokens),
    };
}
