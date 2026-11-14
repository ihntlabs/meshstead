using Meshstead.Turns;

namespace Meshstead.Web;

/// <summary>Turn limits from configuration (<c>Meshstead:Turns:*</c>, <c>Meshstead:Approvals:ExpireHours</c> and <c>OptionalExpireSeconds</c>).</summary>
public static class TurnConfiguration
{
    /// <summary>
    /// Throws, naming the setting, when the limits cannot keep a tool call inside its turn's lease
    /// (<see cref="TurnSettings.LeaseProblem"/>): <c>Meshstead:Turns:TimeoutSeconds</c> must be at least 91 with the
    /// default tool start window, and <c>Meshstead:Turns:MaxSteps</c> at least 1; and when the approval lifetimes cannot hold
    /// (<see cref="TurnSettings.ApprovalProblem"/>), naming <c>Meshstead:Approvals:OptionalExpireSeconds</c> or <c>ExpireHours</c>.
    /// </summary>
    public static void Validate(TurnSettings settings)
    {
        if (settings.LeaseProblem() is { } problem)
            throw new InvalidOperationException(settings.MaxSteps < 1
                ? $"Meshstead:Turns:MaxSteps is too small: {problem}"
                : $"Meshstead:Turns:TimeoutSeconds is too short: {problem}");
        if (settings.ApprovalProblem() is { } approvals)
            throw new InvalidOperationException(approvals);
    }

    public static TurnSettings Read(IConfiguration config)
    {
        var turns = config.GetSection("Meshstead:Turns");
        return new TurnSettings
        {
            Timeout = TimeSpan.FromSeconds(turns.GetValue("TimeoutSeconds", (int)TurnSettings.DefaultTimeout.TotalSeconds)),
            MaxSteps = turns.GetValue("MaxSteps", new TurnSettings().MaxSteps),
            // How long a tool call may wait for a person's approval before it lapses and is declined.
            ApprovalLifetime = TimeSpan.FromHours(config.GetValue("Meshstead:Approvals:ExpireHours", TurnSettings.DefaultApprovalLifetime.TotalHours)),
            // How long a card on a turn nobody named waits: a minute unless set.
            OptionalApprovalLifetime = TimeSpan.FromSeconds(config.GetValue("Meshstead:Approvals:OptionalExpireSeconds", (int)TurnSettings.DefaultOptionalApprovalLifetime.TotalSeconds)),
        };
    }
}

/// <summary>
/// Checks the turn limits when the host starts, so a timeout too short for a tool call stops startup with its message
/// instead of leaving calls that can outlive their turn. Commands that build the host without starting it (such as
/// codegen) are not blocked, as with <see cref="PublicUrlCheck"/>.
/// </summary>
public sealed class TurnSettingsCheck(TurnSettings settings) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        TurnConfiguration.Validate(settings);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
