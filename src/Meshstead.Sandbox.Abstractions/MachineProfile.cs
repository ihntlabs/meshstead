using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Abstractions;

/// <summary>
/// What every backend's machine for a key is, whatever makes it: the key's kind, where its workspace is, the variables every command
/// sees, who ends a command's process group, whether it has a network socket, and the image's one start-time grant. The container
/// backend's seal and a microVM's guest are both made to this.
/// </summary>
public static class MachineProfile
{
    /// <summary>The workspace folder in every machine, and every command's <c>HOME</c>.</summary>
    public const string WorkspacePath = "/workspace";

    /// <summary>The forwarder's address inside a machine, which the proxy variables name.</summary>
    public const string Proxy = "http://127.0.0.1:3128";
    public const string NoProxy = "localhost,127.0.0.1";

    /// <summary>
    /// The image's root-owned script that gives the agent the two folders <c>pip install</c> writes as typed (<c>/usr/local/bin</c>
    /// and Python's purelib folder; the folders, not what is in them). Run by its absolute path, as the machine's root, in a person's
    /// own workspace only, each time its machine starts.
    /// </summary>
    public const string AgentDirsCommand = "/usr/local/libexec/meshstead/agent-dirs";

    /// <summary>The key's kind: <c>p-</c> a person's, <c>r-</c> a room's, <c>s-</c> (and anything that is not a key) a scratch run's.</summary>
    public static MachineKind KindOf(string key) =>
        !WorkspaceKey.IsValid(key) || WorkspaceKey.IsScratch(key) ? MachineKind.Scratch
        : key[0] == 'p' ? MachineKind.Person
        : MachineKind.Room;

    /// <summary>Whether the key's machine has a network socket: every kind but a scratch run's.</summary>
    public static bool HasNetworkSocket(string key) => KindOf(key) != MachineKind.Scratch;

    /// <summary>
    /// Who ends a command's process group, unless the backend says otherwise (<see cref="IMachineBackend.KillerOf"/>): in a person's own machine its root, since a command's group may hold root processes
    /// (through <c>sudo</c>) and the agent's own; elsewhere a command's processes are the agent's, so the agent is the one that can.
    /// </summary>
    public static ExecUser KillerOf(string key) => KindOf(key) == MachineKind.Person ? ExecUser.Root : ExecUser.Agent;

    /// <summary>
    /// Exactly these, nothing from the service: eight for a scratch machine, fifteen for a room's, fourteen for a person's (the seven,
    /// the proxy variables where there is a socket, and <c>PIP_REQUIRE_VIRTUALENV=1</c> where the system folders cannot be written:
    /// scratch and rooms, but not a room's machine that gives root, <paramref name="root"/>). <paramref name="imagePath"/> is the image's own <c>PATH=</c> entry. Why each one is there: the container
    /// seal's <c>Environment</c>.
    /// </summary>
    public static IList<string> Variables(MachineKind kind, string imagePath, bool root = false)
    {
        List<string> env = ["HOME=" + WorkspacePath, imagePath, "LANG=C.UTF-8", "TZ=UTC", "PYTHONNOUSERSITE=1", "DOTNET_CLI_TELEMETRY_OPTOUT=1", "DOTNET_NOLOGO=1"];
        if (kind != MachineKind.Person && !root) env.Add("PIP_REQUIRE_VIRTUALENV=1");
        if (kind != MachineKind.Scratch)
            env.AddRange(["HTTP_PROXY=" + Proxy, "HTTPS_PROXY=" + Proxy, "http_proxy=" + Proxy, "https_proxy=" + Proxy,
                "NO_PROXY=" + NoProxy, "no_proxy=" + NoProxy, "NODE_USE_ENV_PROXY=1"]);
        return env;
    }
}
