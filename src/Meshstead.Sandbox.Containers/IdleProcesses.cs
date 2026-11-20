namespace Meshstead.Sandbox.Containers;

/// <summary>
/// What an idle machine runs of its own, as the engine's process list (<c>ListProcessesAsync</c>, column <c>CMD</c>, the full argv)
/// reports it on rootless Podman 5.7 (the agent-machine plan, Task 1 row 6): its init, <c>/run/podman-init -- </c> and the
/// forwarder's argv, the forwarder itself, and in a machine with containers the rootless pause process that a nested run leaves
/// behind (it holds the nested user namespace; its argv is <c>podman</c>). A machine running only these sleeps once idle; anything
/// else (a server, a <c>nohup</c> job, a nested container still running) keeps it awake up to <see cref="SandboxSettings.AwakeHours"/>.
/// A process the agent names <c>podman</c> itself only lets its machine sleep sooner, which ends it.
/// </summary>
static class IdleProcesses
{
    public static readonly string Forwarder = string.Join(' ', SealFlags.ForwarderCommand);
    public static readonly string Init = "/run/podman-init -- " + Forwarder;
    public const string Pause = "podman";

    public static bool IsInfrastructure(string command) => command == Init || command == Forwarder || command == Pause;

    /// <summary>The command column of the engine's process list: <c>CMD</c> (Podman), or <c>COMMAND</c>; -1 when it has neither.</summary>
    public static int CommandColumn(IList<string> titles) => titles.IndexOf("CMD") is var i and >= 0 ? i : titles.IndexOf("COMMAND");
}
