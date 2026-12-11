using Meshstead.Turns;

namespace Meshstead.Agent.Subagents;

internal static class SubagentLease
{
    private static readonly TimeSpan ToolBudgetHeadroom = TimeSpan.FromMinutes(5);

    public static TimeSpan Duration(TurnSettings turnSettings) =>
        TurnSettings.Lease(turnSettings.Timeout) + ToolBudgetHeadroom;
}
