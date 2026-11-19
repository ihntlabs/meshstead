namespace Meshstead.Sandbox;

/// <summary>
/// What an idle machine runs of its own, as the engine's process list (<c>ListProcessesAsync</c>, column <c>CMD</c>, the full argv)
/// reports it on rootless Podman 5.7 (the agent-machine plan, Task 1 row 6): its init, <c>/run/podman-init -- </c> and the
/// forwarder's argv, and the forwarder itself. A machine running only these sleeps once idle; anything else (a server, a
/// <c>nohup</c> job) keeps it awake up to <see cref="SandboxSettings.AwakeHours"/>.
/// </summary>
static class IdleProcesses
{
    public static readonly string Forwarder = string.Join(' ', SealFlags.ForwarderCommand);
    public static readonly string Init = "/run/podman-init -- " + Forwarder;

    public static bool IsInfrastructure(string command) => command == Init || command == Forwarder;

    /// <summary>The command column of the engine's process list: <c>CMD</c> (Podman), or <c>COMMAND</c>; -1 when it has neither.</summary>
    public static int CommandColumn(IList<string> titles) => titles.IndexOf("CMD") is var i and >= 0 ? i : titles.IndexOf("COMMAND");
}
