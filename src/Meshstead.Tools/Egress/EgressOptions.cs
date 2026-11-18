namespace Meshstead.Tools;

/// <summary>
/// The egress gate's settings, from <c>Meshstead:Egress</c>: operator ceilings in the configuration, not the admin UI. The same section's
/// <c>HostAddresses</c> and <c>FloorFromInterfaces</c> are <see cref="GuardFloorOptions"/>, which the gate's connector uses as
/// <c>web_fetch</c>'s does.
/// </summary>
public sealed class EgressOptions
{
    public const string Section = GuardFloor.Section;

    /// <summary>The token the sandbox service writes in every preamble. Without one the gate's listener does not start.</summary>
    public string? Token { get; set; }

    /// <summary>The listener's port on the compose <c>sandbox</c> network; not published.</summary>
    public int Port { get; set; } = 8091;

    public int MaxOpenPerWorkspace { get; set; } = 64;

    public int AttemptsPerSecond { get; set; } = 20;

    public int AttemptBurst { get; set; } = 100;

    public int ConnectSeconds { get; set; } = 10;

    public int IdleSeconds { get; set; } = 120;

    public int PreambleSeconds { get; set; } = 5;
}
