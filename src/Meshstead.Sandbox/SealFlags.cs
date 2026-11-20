using System.Globalization;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Containers;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The five flag sets a workspace container is made with, chosen by its key and, for a person's own workspace or a room's, the container
/// flag (<see cref="SealFlags.ProfileOf(string, bool)"/>, the flag an admin sets and the core sends): what a container may do follows
/// whose workspace it is and what an admin allowed, never what the container itself says.
/// </summary>
enum SealProfile
{
    /// <summary>
    /// A scheduled check's scratch workspace (<c>s-</c>): user 10001, no capability, a read-only root,
    /// <c>no-new-privileges</c>, its own volume as its only mount, no network socket and no forwarder.
    /// </summary>
    Sealed,
    /// <summary>
    /// A shared room's workspace (<c>r-</c>): the flags of <see cref="Sealed"/>, plus its own network socket's folder,
    /// read-only, the proxy variables and the forwarder (the core decides whether its connections go anywhere). Its root is
    /// writable only on an image whose system paths are all root's (<see cref="SystemPathsLabel"/>), and read-only on any
    /// other. No root here, and system paths that belong to root, keep one person's agent from planting code in the system
    /// paths that the next person's command runs (on an older image, the read-only root keeps it). It covers system paths
    /// only: the room's own places, <c>$HOME</c> (<c>/workspace</c>), <c>/tmp</c> and <c>/var/tmp</c> included, are shared by
    /// everyone in the room, so a setting one person's agent leaves there (a <c>~/.gitconfig</c> hook, an <c>.npmrc</c>
    /// <c>script-shell</c>, a <c>pip.conf</c> index, a <c>~/.curlrc</c>) is honoured by the next person's command. That is
    /// accepted under the owner's rooms ruling (2026-11-18).
    /// </summary>
    Shared,
    /// <summary>
    /// A person's own workspace (<c>p-</c>): made as <c>0:0</c> with seven capabilities, no <c>no-new-privileges</c> and
    /// a writable root, so the agent (every command still runs as 10001 with no capability) can <c>sudo</c>; the
    /// engine's writable <c>/etc/hosts</c>, <c>/etc/hostname</c> and <c>/run/.containerenv</c> are replaced by read-only
    /// binds of fixed files. The network socket, the proxy variables and the forwarder as <see cref="Shared"/>.
    /// </summary>
    Private,
    /// <summary>
    /// A person's own workspace whose agent an admin allowed containers inside its machine (<c>p-</c> with the flag <c>n=1</c>):
    /// <see cref="Private"/>, plus <c>SYS_CHROOT</c> in its bounding set (image unpacking and a build's <c>COPY</c>), the machine
    /// seccomp profile (<see cref="SeccompProfile.Machine"/>: user namespaces, <c>mount</c>, <c>pivot_root</c>, <c>setns</c>; never a new
    /// cgroup or network namespace, so nested containers share the machine's and its limits cannot be raised) in place
    /// of the pinned one, and <c>unmask=/proc/*</c> (a nested container mounts its own <c>/proc</c>). Nothing else: still no network,
    /// no <c>SYS_ADMIN</c> or <c>NET_ADMIN</c>, no device; the keyring, <c>bpf</c>, <c>io_uring</c> and the new mount API stay refused.
    /// </summary>
    Machine,
    /// <summary>
    /// A shared room's workspace with containers inside its machine (<c>r-</c> with the flag <c>n=1</c>: any agent of the room has it):
    /// <see cref="Shared"/> with what a nested rootless Podman with more than one id needs, and nothing that gives the agent root. The
    /// container is made as <c>0:0</c> with exactly <c>SETUID</c>, <c>SETGID</c> and <c>SYS_CHROOT</c> in its bounding set and no
    /// <c>no-new-privileges</c>, so the file capabilities of <c>newuidmap</c>/<c>newgidmap</c> apply; every command still runs as
    /// <c>10001:10001</c>, another user than the container's, so it holds no capability at all (Podman gives a container's added
    /// capabilities to an exec only as the container's own user: made as 10001, every command could <c>setuid(0)</c>). Init and the
    /// forwarder are root with those three. The machine seccomp profile and <c>unmask=/proc/*</c>, as <see cref="Machine"/>. An empty
    /// file is bound read-only over <c>/etc/sudoers.d/agent</c>, so <c>sudo</c> finds no rule (the image's real rule would give
    /// root), and the three fixed files of <see cref="Private"/> over the engine's writable ones (a root process here, a setuid
    /// binary's, must not fill the sandbox account's runtime tmpfs). Its root is writable as a room's is: only on an image whose
    /// system paths are root's. Not <see cref="IsPrivate"/>: no sudo, no grant of pip's folders.
    /// </summary>
    RoomMachine,
}

/// <summary>
/// The flags every workspace container is created with, per <see cref="SealProfile"/>, and the one check
/// (<see cref="Difference"/>) that a container found by name still carries exactly its key's set. For every profile: no
/// network, every capability dropped but the profile's own, the pinned seccomp profile, or a machine's own (<see cref="ProfileFile"/>,
/// compared by its whole host path), an init process, a size-limited /tmp, memory without swap, a pids limit, a CPU
/// limit where the engine can apply one, and an environment of exactly the profile's variables (<see cref="Environment"/>).
/// Commands always run as <see cref="User"/>; only a private container and a room machine are themselves made as root
/// (<see cref="MadeAsRoot"/>), and only a private container's killers run as root (<see cref="KillerUser"/>).
/// <para>
/// A shared or private container also binds its own key's network socket folder (<see cref="ContainerEgressPlacement.HostFolder"/>)
/// at <see cref="EgressPath"/>, read-only, and runs the forwarder as its command. Read-only is the floor: in rootless
/// Podman container root is the sandbox user on the host and owns that folder, so through a writable bind it could swap
/// the socket for a link while the service makes it, and the service would then make any file of the sandbox user's
/// 0666. The seal compares the bind exactly: that source, that destination, read-only.
/// </para>
/// <para>
/// What follows from the key alone and holds for every backend (its kind, the workspace path, the variables, who ends a command, the
/// network socket, the agent-dirs grant) is <see cref="MachineProfile"/>'s; the members here that name it are the container half of it.
/// </para>
/// </summary>
sealed class SealFlags(SandboxSettings settings, bool cpuLimit, ProfileFile profile, ContainerEgressPlacement egress)
{
    /// <summary>The user every command runs as, in every profile. A private container's own user is <see cref="PrivateContainerUser"/>.</summary>
    public const string User = "10001:10001";
    /// <summary>
    /// A private container's own user: its init process is container root (on the host, the unprivileged sandbox user),
    /// and so is a process gained through <c>sudo</c>. Nothing of the agent's runs as it unless it asks for <c>sudo</c>.
    /// </summary>
    public const string PrivateContainerUser = "0:0";
    /// <summary>A private container's host name: the fixed <c>hosts</c> file names it, so <c>sudo</c> does not warn that it can't resolve it.</summary>
    public const string PrivateHostname = "localhost";
    public const string WorkspacePath = MachineProfile.WorkspacePath;
    public const string HostsPath = "/etc/hosts";
    public const string HostnamePath = "/etc/hostname";
    public const string ContainerenvPath = "/run/.containerenv";
    /// <summary>Where a shared or private container sees its own key's network socket folder (the forwarder's <c>/run/meshstead/egress.sock</c>).</summary>
    public const string EgressPath = "/run/meshstead";
    /// <summary>The forwarder's address inside a container, which the proxy variables name.</summary>
    public const string Proxy = MachineProfile.Proxy;
    public const string NoProxy = MachineProfile.NoProxy;
    public const string OwnerLabel = "meshstead.sandbox.owner";
    public const string RoleLabel = "meshstead.role";
    public const string WorkspaceLabel = "meshstead.workspace";
    public const string WorkspaceRole = "workspace";
    /// <summary>
    /// The container's flag for containers inside its machine, as <see cref="MachineHeader.Format"/> writes it (<c>n=0</c> or
    /// <c>n=1</c>): what the container was made with, compared with what the core says now. Every workspace container has it.
    /// </summary>
    public const string MachineLabel = "meshstead.machine";

    /// <summary>
    /// The runtime image's label that says every system path in it belongs to root (<see cref="SystemPathsRoot"/>): no folder outside
    /// the workspace's own places is the agent's. Only then may a room's root be writable (<see cref="ReadOnlyRoot"/>), and only then is
    /// a person's own workspace given its two pip folders at start (<see cref="AgentDirsCommand"/>): an older image already gave them to
    /// the agent, in every workspace.
    /// </summary>
    public const string SystemPathsLabel = "meshstead.system-paths";
    public const string SystemPathsRoot = "root";

    /// <summary>
    /// The image's root-owned script that gives the agent the two folders <c>pip install</c> writes as typed (<c>/usr/local/bin</c>
    /// and Python's purelib folder; the folders, not what is in them). Run by its absolute path, as container root, in a person's
    /// own workspace only, each time it starts (<see cref="WorkspaceContainers"/>).
    /// </summary>
    public const string AgentDirsCommand = MachineProfile.AgentDirsCommand;

    /// <summary>Whether the image's labels say its system paths are all root's (<see cref="SystemPathsLabel"/>).</summary>
    public static bool SystemPathsAreRoots(IDictionary<string, string>? labels) =>
        labels is not null && labels.TryGetValue(SystemPathsLabel, out var value) && value == SystemPathsRoot;

    /// <summary>A sealed container's command. Not <c>sleep</c>, so a test that looks for a leftover <c>sleep</c> cannot find the container's own.</summary>
    public static readonly IReadOnlyList<string> Command = ["tail", "-f", "/dev/null"];

    /// <summary>
    /// A shared or private container's command: the image's forwarder, from <c>127.0.0.1:3128</c> to <see cref="EgressPath"/>'s
    /// socket. <c>-I</c> leaves out the environment, the user site and the working folder; <c>-S</c> leaves out <c>site</c>
    /// too, so no <c>.pth</c> file of the system site-packages (which a person's own agent is given in its workspace, where
    /// the forwarder runs as container root) runs in it. It needs only <c>selectors</c>, <c>socket</c> and <c>sys</c>. When it
    /// ends, so does the container (<c>--init</c> exits with it), and the next command gets a new one.
    /// </summary>
    public static readonly IReadOnlyList<string> ForwarderCommand =
        ["/usr/local/libexec/meshstead/meshstead-egress", "-I", "-S", "/usr/local/libexec/meshstead/egress.py"];

    /// <summary>
    /// Podman's default capability set. Its inspect reports a container's capabilities against it: <c>CapAdd</c> holds what
    /// is outside it and <c>CapDrop</c> what of it is gone (a drop of <c>ALL</c> is each of these, by name, without
    /// <c>CAP_</c> in the Docker-compatible API).
    /// </summary>
    public static readonly IReadOnlySet<string> PodmanDefaultCapabilities = new HashSet<string>(StringComparer.Ordinal)
    {
        "CHOWN", "DAC_OVERRIDE", "FOWNER", "FSETID", "KILL", "NET_BIND_SERVICE", "SETFCAP", "SETGID", "SETPCAP", "SETUID", "SYS_CHROOT",
    };

    /// <summary>
    /// A private container's bounding set: what <c>sudo</c> needs (the first six; not <c>AUDIT_WRITE</c>) and <c>KILL</c>, so
    /// the killers, run as root, can end the agent's processes too. A command as 10001 holds none of them.
    /// </summary>
    public static readonly IReadOnlyList<string> PrivateCapabilities = ["CHOWN", "DAC_OVERRIDE", "FOWNER", "FSETID", "SETUID", "SETGID", "KILL"];

    /// <summary>A machine's bounding set: the private seven and <c>SYS_CHROOT</c>, which unpacking an image and a build's <c>COPY</c> need.</summary>
    public static readonly IReadOnlyList<string> MachineCapabilities = [.. PrivateCapabilities, "SYS_CHROOT"];

    /// <summary>
    /// A room machine's bounding set: what the file-capability <c>newuidmap</c>/<c>newgidmap</c> need (<c>SETUID</c>, <c>SETGID</c>) and
    /// <c>SYS_CHROOT</c> (a build's <c>COPY</c>). No <c>CHOWN</c>, <c>DAC_OVERRIDE</c> or <c>FOWNER</c>. That does not make a root process
    /// harmless: uid 0 owns every system file and may chmod and write it, so no agent code may ever run as root here (RoomMachineTests
    /// row 2; the image has no setuid program but sudo, and sudo is not even executable in a room machine: <see cref="SudoPath"/>).
    /// </summary>
    public static readonly IReadOnlyList<string> RoomMachineCapabilities = ["SETUID", "SETGID", "SYS_CHROOT"];

    /// <summary>Where a room machine binds the fixed empty sudoers file (<see cref="ProfileFile.SudoersHostPath"/>).</summary>
    public const string SudoersPath = "/etc/sudoers.d/agent";

    /// <summary>
    /// Where a room machine binds the same empty file over sudo itself, so it cannot even be run (exec of a 0644 file is EACCES): the one
    /// setuid-root program left in the image, and the one whose bugs a room machine (no no-new-privileges, SYS_CHROOT) would arm.
    /// </summary>
    public const string SudoPath = "/usr/bin/sudo";

    /// <summary>
    /// A machine's one security option besides its seccomp profile: <c>/proc</c> unmasked, so a nested container can mount its own.
    /// Podman 5.7 reports it in no field of inspect (the agent-machine plan, Task 1), so <see cref="Difference"/> accepts it on a machine
    /// and refuses it elsewhere, and does not require it; a row that reads <c>/proc/kcore</c> inside pins that it applies.
    /// </summary>
    public const string Unmask = "unmask=/proc/*";

    /// <summary>
    /// A private container may listen below port 1024 (a dev server on 80): its own network namespace's setting, nothing
    /// of the host's. Podman 5.7 reports no sysctl in either inspect, so the seal cannot compare it; a container without it
    /// only refuses those ports.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> PrivateSysctls = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["net.ipv4.ip_unprivileged_port_start"] = "0",
    };

    private const long MiB = 1024 * 1024;

    public bool CpuLimit => cpuLimit;
    /// <summary>The seccomp profile every container is created under, and the one way to create one.</summary>
    public ProfileFile Profile => profile;
    public long MemoryBytes => settings.MemoryMb * MiB;
    private long TmpfsBytes => settings.TmpfsMb * MiB;
    public long NanoCpus => cpuLimit ? (long)Math.Round(settings.Cpus * 1_000_000_000) : 0;

    /// <summary>
    /// The key's kind of profile: <c>p-</c> private, <c>r-</c> shared, <c>s-</c> (and anything that is not a key) sealed. A machine is a
    /// kind of private one (<see cref="ProfileOf(string, bool)"/> says which), so what follows from the key alone (a kept machine, a
    /// network socket, who ends a command) is the same for both.
    /// </summary>
    public static SealProfile ProfileOf(string key) => MachineProfile.KindOf(key) switch
    {
        MachineKind.Scratch => SealProfile.Sealed,
        MachineKind.Person => SealProfile.Private,
        _ => SealProfile.Shared,
    };

    /// <summary>The key's kind (<see cref="MachineProfile.KindOf"/>) a profile is made for.</summary>
    private static MachineKind KindOf(SealProfile p) => p switch
    {
        SealProfile.Sealed => MachineKind.Scratch,
        SealProfile.Private or SealProfile.Machine => MachineKind.Person,
        _ => MachineKind.Room,
    };

    /// <summary>
    /// The flags the key's container is made with and held to: <see cref="SealProfile.Machine"/> for a person's own key whose agent has
    /// containers, <see cref="SealProfile.RoomMachine"/> for a room's key whose room has (<paramref name="containers"/>, the flag as
    /// <see cref="WorkspaceContainers"/> decided it), else the key's own (<see cref="ProfileOf(string)"/>). The flag changes nothing for a
    /// scratch key.
    /// </summary>
    public static SealProfile ProfileOf(string key, bool containers) => (ProfileOf(key), containers) switch
    {
        (SealProfile.Private, true) => SealProfile.Machine,
        (SealProfile.Shared, true) => SealProfile.RoomMachine,
        var (kind, _) => kind,
    };

    /// <summary>A machine with containers inside, a person's or a room's: the machine seccomp profile and the unmask.</summary>
    public static bool IsMachine(SealProfile p) => p is SealProfile.Machine or SealProfile.RoomMachine;

    /// <summary>A container made as root (<see cref="PrivateContainerUser"/>), its commands still as 10001: a person's own, and a room machine.</summary>
    public static bool MadeAsRoot(SealProfile p) => IsPrivate(p) || p == SealProfile.RoomMachine;

    /// <summary>Whether the profile has <c>no-new-privileges</c>: a scratch workspace's and a room's without containers.</summary>
    public static bool NoNewPrivileges(SealProfile p) => p is SealProfile.Sealed or SealProfile.Shared;

    /// <summary>A person's own workspace, with or without containers: made as root, with a writable root, the fixed files and sudo.</summary>
    public static bool IsPrivate(SealProfile p) => p is SealProfile.Private or SealProfile.Machine;

    /// <summary>
    /// Whether the profile's root is read-only: a scratch workspace's always; a room's unless the image's system paths are all root's
    /// (<paramref name="systemPathsRoot"/>, <see cref="SystemPathsLabel"/>), so that its agent, which is no root, can write only the room's own
    /// places; a person's own never (sudo, apt).
    /// </summary>
    public static bool ReadOnlyRoot(SealProfile p, bool systemPathsRoot) =>
        p == SealProfile.Sealed || (p is SealProfile.Shared or SealProfile.RoomMachine && !systemPathsRoot);

    /// <summary>Whether the key's container has a network socket: every profile but <see cref="SealProfile.Sealed"/>.</summary>
    public static bool HasNetworkSocket(string key) => MachineProfile.HasNetworkSocket(key);

    /// <summary>The container's command: <see cref="ForwarderCommand"/> where it has a network socket, else <see cref="Command"/>.</summary>
    public static IReadOnlyList<string> CommandOf(SealProfile p) => p == SealProfile.Sealed ? Command : ForwarderCommand;

    /// <summary>The container's own user: <see cref="PrivateContainerUser"/> for a private key and a room machine (<see cref="MadeAsRoot"/>), else <see cref="User"/>.</summary>
    public static string ContainerUser(SealProfile p) => MadeAsRoot(p) ? PrivateContainerUser : User;

    /// <summary>
    /// Who ends a command's process group. In a private container, root with <c>KILL</c>: a command's group may hold root
    /// processes (through <c>sudo</c>) and the agent's own, and only root holding <c>KILL</c> can signal both. Elsewhere a command's
    /// processes are 10001's, so 10001 is the one that can (its killer holds no capability). In a room machine init and the forwarder
    /// are root with three capabilities, but they are never in a command's group. A nested container's process (a sub-uid) that is in
    /// the group cannot be signalled by 10001; the backstop, which stops a kept machine when its command is alone
    /// (<see cref="WorkspaceContainers.RemoveIfAloneAsync"/>), ends it. That is liveness, not a wall.
    /// </summary>
    public static string KillerUser(string key) => MachineProfile.KillerOf(key) == ExecUser.Root ? PrivateContainerUser : User;

    /// <summary>The capabilities a container of the profile holds: the seven for a private one, those and <c>SYS_CHROOT</c> for a machine, SETUID, SETGID and SYS_CHROOT for a room machine, none otherwise.</summary>
    public static IReadOnlyList<string> Capabilities(SealProfile p) => p switch
    {
        SealProfile.Machine => MachineCapabilities,
        SealProfile.Private => PrivateCapabilities,
        SealProfile.RoomMachine => RoomMachineCapabilities,
        _ => [],
    };

    /// <summary>
    /// Exactly these: the seccomp profile, with <c>no-new-privileges</c> before it except in a private container (where <c>sudo</c> needs
    /// it off) and a room machine (where <c>newuidmap</c>'s file capabilities need it off); a machine's, a person's or a room's, are the
    /// machine profile and <see cref="Unmask"/>.
    /// </summary>
    public IList<string> SecurityOptions(SealProfile p) => p switch
    {
        SealProfile.Machine or SealProfile.RoomMachine => [profile.MachineSecurityOption, Unmask],
        SealProfile.Private => [profile.SecurityOption],
        _ => ["no-new-privileges", profile.SecurityOption],
    };

    /// <summary>
    /// Exactly these, nothing from the service: eight for a sealed container, fifteen for a shared one, fourteen for a private
    /// one (the seven, the proxy variables where there is a socket, and <c>PIP_REQUIRE_VIRTUALENV=1</c> where the system
    /// folders cannot be written: scratch and rooms). <paramref name="imagePath"/> is the image's own <c>PATH=</c> entry.
    /// <c>PYTHONNOUSERSITE</c> keeps one planted file, a <c>usercustomize</c> under <c>$HOME</c> (<c>/workspace</c>, shared
    /// between the people of a room), from running in the next person's Python; it is not an integrity guarantee, since
    /// other settings under <c>$HOME</c> (git, npm, pip, curl) still carry over between the people of a room. Telemetry is off here, not in the image: an
    /// image <c>ENV</c> would be part of every container's environment too, and is not allowed.
    /// <c>PIP_REQUIRE_VIRTUALENV</c> is for a workspace whose system folders the agent cannot write (a read-only root, or root's
    /// folders in a room's writable one): there, with <c>PYTHONNOUSERSITE</c> set, <c>pip install --user</c> reports success for a
    /// package Python never finds, so pip stops, a plain install too, until it runs in a venv under <c>/workspace</c> (a venv's
    /// own pip works). A private container is given pip's two folders at start and its <c>pip.conf</c> lets plain pip install as
    /// typed, so it does not have it.
    /// </summary>
    public static IList<string> Environment(SealProfile p, string imagePath) => MachineProfile.Variables(KindOf(p), imagePath);

    /// <summary>The variables the engine itself puts in every container (Podman: <c>container</c> and <c>HOSTNAME</c>).</summary>
    public static bool IsEngineVariable(string entry) =>
        entry.StartsWith("container=", StringComparison.Ordinal) || entry.StartsWith("HOSTNAME=", StringComparison.Ordinal);

    /// <summary>
    /// <paramref name="containers"/>: the agent's flag for containers inside its machine, kept in the container's <see cref="MachineLabel"/>,
    /// which makes a person's own container a <see cref="SealProfile.Machine"/>. <paramref name="systemPathsRoot"/>: whether the image it is
    /// made from says its system paths are all root's (<see cref="SystemPathsLabel"/>), which decides a room's read-only root.
    /// </summary>
    public CreateContainerParameters For(string key, string imagePath, bool containers, bool systemPathsRoot)
    {
        var p = ProfileOf(key, containers);
        var isPrivate = IsPrivate(p);
        var parameters = new CreateContainerParameters
        {
            Name = SandboxNames.Container(settings.Prefix, key),
            Image = settings.Image,
            User = ContainerUser(p),
            Cmd = [.. CommandOf(p)],
            WorkingDir = WorkspacePath,
            Env = Environment(p, imagePath),
            Labels = new Dictionary<string, string>
            {
                [OwnerLabel] = settings.Prefix,
                [RoleLabel] = WorkspaceRole,
                [WorkspaceLabel] = key,
                // What it really got: n=1 only for a profile with containers inside (a scratch key never has them).
                [MachineLabel] = MachineHeader.Format(IsMachine(p)),
            },
            HostConfig = new HostConfig
            {
                NetworkMode = "none",
                Privileged = false,
                ReadonlyRootfs = ReadOnlyRoot(p, systemPathsRoot),
                CapDrop = ["ALL"],
                SecurityOpt = SecurityOptions(p),
                Init = true,
                Mounts = [.. MountsOf(p, key).Select(m => new Mount { Type = m.Type, Source = m.Source, Target = m.Target, ReadOnly = m.ReadOnly })],
                Tmpfs = new Dictionary<string, string> { ["/tmp"] = "size=" + TmpfsBytes.ToString(CultureInfo.InvariantCulture) },
                Memory = MemoryBytes,
                MemorySwap = MemoryBytes,
                PidsLimit = settings.PidsLimit,
                NanoCPUs = NanoCpus,
            },
        };
        if (MadeAsRoot(p))
        {
            parameters.Hostname = PrivateHostname;
            parameters.HostConfig.CapAdd = [.. Capabilities(p)];
        }
        if (isPrivate) parameters.HostConfig.Sysctls = new Dictionary<string, string>(PrivateSysctls);
        return parameters;
    }

    /// <summary>One mount a profile's container has: its own volume, or a read-only bind of a folder or a file the service writes.</summary>
    private sealed record Expected(string Type, string Source, string Target, bool ReadOnly);

    /// <summary>
    /// Sealed: the workspace's own volume, read-write at /workspace, alone. Shared: that volume and the key's own network
    /// socket folder, read-only at <see cref="EgressPath"/>. Private: those two and three fixed files, read-only, in place
    /// of the engine's writable ones (<c>/etc/hosts</c>, <c>/etc/hostname</c>, <c>/run/.containerenv</c>: binds from the
    /// sandbox account's runtime tmpfs, which root could fill for everyone). A room machine: those five, and the empty file over
    /// <see cref="SudoersPath"/> and over <see cref="SudoPath"/>.
    /// </summary>
    private IReadOnlyList<Expected> MountsOf(SealProfile p, string key)
    {
        var volume = new Expected("volume", SandboxNames.WorkspaceVolume(settings.Prefix, key), WorkspacePath, ReadOnly: false);
        if (p == SealProfile.Sealed) return [volume];
        var socket = new Expected("bind", egress.HostFolder(key), EgressPath, ReadOnly: true);
        if (!MadeAsRoot(p)) return [volume, socket];
        List<Expected> mounts = [volume, socket, new("bind", profile.HostsHostPath, HostsPath, ReadOnly: true), new("bind", profile.HostnameHostPath, HostnamePath, ReadOnly: true),
            new("bind", profile.ContainerenvHostPath, ContainerenvPath, ReadOnly: true)];
        if (p == SealProfile.RoomMachine)
        {
            mounts.Add(new("bind", profile.SudoersHostPath, SudoersPath, ReadOnly: true));
            mounts.Add(new("bind", profile.SudoersHostPath, SudoPath, ReadOnly: true));
        }
        return mounts;
    }

    /// <summary>
    /// The flag for containers the container was made with (its <see cref="MachineLabel"/>). A container with no label was made
    /// before it, as a <see cref="SealProfile.Private"/> or other container with no containers inside, which is what <c>n=0</c> means:
    /// it reads as <c>false</c>, so the label's arrival replaces no machine. A label that is there and is not exactly <c>n=0</c> or
    /// <c>n=1</c> is null: nothing the sandbox wrote, so it matches no flag.
    /// </summary>
    public static bool? ContainersOf(ContainerInspectResponse inspect) =>
        inspect.Config?.Labels is not { } labels || !labels.TryGetValue(MachineLabel, out var value) ? false
        : MachineHeader.TryParse(value, out var containers) ? containers
        : null;

    /// <summary>
    /// The first flag the container differs in, by name (never a value), or null when it matches. <paramref name="containers"/> is
    /// the flag it is held to: a container whose <see cref="MachineLabel"/> says another, or says something unreadable, differs; one with
    /// no label reads as <c>n=0</c>. The flag also picks the set (<see cref="ProfileOf(string, bool)"/>): a machine must hold the machine
    /// seccomp profile and <c>SYS_CHROOT</c>, and a private container neither of them. Inspect does not report <see cref="Unmask"/>
    /// (Podman 5.7), so it cannot be checked either way: on a machine a reported one is allowed, not required; elsewhere a reported one
    /// differs, and an unreported one would not be seen (only the sandbox creates these containers). <paramref name="systemPathsRoot"/> is
    /// what the image the key's container is made from now says (<see cref="SystemPathsLabel"/>): a room's container whose root does not
    /// follow it differs (<c>read-only root</c>), so a room made before the image was rebuilt is replaced once.
    /// </summary>
    public string? Difference(ContainerInspectResponse inspect, string key, bool containers, bool systemPathsRoot)
    {
        var config = inspect.Config;
        var host = inspect.HostConfig;
        if (config is null || host is null) return "configuration";
        var p = ProfileOf(key, containers);
        var isMachine = IsMachine(p);

        if (inspect.Name?.TrimStart('/') != SandboxNames.Container(settings.Prefix, key)) return "name";
        if (config.Image != settings.Image) return "image";
        if (!Label(config, OwnerLabel, settings.Prefix) || !Label(config, RoleLabel, WorkspaceRole) || !Label(config, WorkspaceLabel, key))
            return "labels";
        if (ContainersOf(inspect) != containers) return "container flag";

        if (host.NetworkMode != "none") return "network";
        if (host.Privileged) return "privileged";
        if (host.ReadonlyRootfs != ReadOnlyRoot(p, systemPathsRoot)) return "read-only root";
        if (!EffectiveCapabilities(host).SetEquals(Capabilities(p))) return "capabilities";
        var securityOpt = host.SecurityOpt ?? [];
        // Present on a scratch key and a room's without containers; absent on a private key (sudo needs it off) and a room machine
        // (the file capabilities of newuidmap need it off).
        if (securityOpt.Any(IsNoNewPrivileges) != NoNewPrivileges(p)) return "no-new-privileges";
        if (!profile.IsTheOnlyProfileIn(securityOpt, isMachine)) return "seccomp profile";
        var seccomp = isMachine ? profile.MachineSecurityOption : profile.SecurityOption;
        if (securityOpt.Any(o => !IsNoNewPrivileges(o) && o != seccomp && !(isMachine && o == Unmask))) return "security options";
        if (config.User != ContainerUser(p)) return "user";
        if (MadeAsRoot(p) && config.Hostname != PrivateHostname) return "hostname";
        if (host.Init != true) return "init";
        if (!(config.Cmd ?? []).SequenceEqual(CommandOf(p))) return "command";
        if (config.Entrypoint is { Count: > 0 } entrypoint && !(entrypoint.Count == 1 && entrypoint[0].Length == 0)) return "entrypoint";
        if (config.WorkingDir != WorkspacePath) return "working directory";
        if (IsHost(host.PidMode) || IsHost(host.IpcMode) || IsHost(host.UsernsMode) || IsHost(host.UTSMode) || IsHost(host.CgroupnsMode))
            return "namespaces";

        // Exactly the profile's mounts, each once, as the engine reports them (a volume by name, a bind by its host path).
        var expected = MountsOf(p, key);
        if (inspect.Mounts is not { } mounts || mounts.Count != expected.Count) return "mounts";
        foreach (var e in expected)
        {
            if (mounts.Count(m => m.Destination == e.Target) != 1) return "mounts";
            var m = mounts.Single(m => m.Destination == e.Target);
            if (m.Type != e.Type || (e.Type == "volume" ? m.Name : m.Source) != e.Source || m.RW == e.ReadOnly) return "mounts";
        }
        if ((host.Binds ?? []).Any(b => !expected.Any(e => IsBindOf(b, e)))) return "binds";
        if ((host.Mounts ?? []).Any(m => !expected.Any(e => m.Type == e.Type && m.Source == e.Source && m.Target == e.Target && (m.ReadOnly == true) == e.ReadOnly)))
            return "mounts";
        if (host.VolumesFrom is { Count: > 0 }) return "volumes from";
        if (host.Devices is { Count: > 0 }) return "devices";

        if (host.Tmpfs is not { Count: 1 } tmpfs || !tmpfs.TryGetValue("/tmp", out var tmp)
            || !tmp.Split(',').Contains("size=" + TmpfsBytes.ToString(CultureInfo.InvariantCulture)))
            return "tmpfs";
        if (host.Memory != MemoryBytes) return "memory";
        if (host.MemorySwap != MemoryBytes) return "swap";
        if (host.PidsLimit != settings.PidsLimit) return "pids";
        if (host.NanoCPUs != NanoCpus) return "cpus";

        // Exactly the profile's variables: each fixed one, one PATH (the image's), and nothing else.
        var env = (config.Env ?? []).Where(e => !IsEngineVariable(e)).ToList();
        var fixedVariables = Environment(p, "PATH=").Where(e => !e.StartsWith("PATH=", StringComparison.Ordinal)).ToList();
        if (env.Count != fixedVariables.Count + 1 || !fixedVariables.All(env.Contains)
            || env.Count(e => e.StartsWith("PATH=", StringComparison.Ordinal)) != 1)
            return "environment";
        return null;
    }

    /// <summary>
    /// <c>image id</c> when the container was made from another image than <paramref name="currentImageId"/>, the one the configured
    /// image name names now; null when it is the same. <see cref="Difference"/> compares the name only, which a rebuild or a retag
    /// keeps: a container that is replaced when idle needs no more, a kept machine (started again, not made again) does. Ids are
    /// compared without their <c>sha256:</c> prefix.
    /// </summary>
    public static string? ImageIdDifference(ContainerInspectResponse inspect, string currentImageId) =>
        string.Equals(BareId(inspect.Image), BareId(currentImageId), StringComparison.Ordinal) && BareId(currentImageId).Length > 0 ? null : "image id";

    private static string BareId(string? id) => id is null ? "" : id.StartsWith("sha256:", StringComparison.Ordinal) ? id[7..] : id;

    /// <summary>
    /// What the container holds, from what Podman reports (Step 0 of the one-workspace plan, Podman 5.7): its default set
    /// less <c>CapDrop</c>, plus <c>CapAdd</c>, either spelling (<c>CAP_</c> or not). A container made with
    /// <c>CapDrop ALL</c> and the seven is reported as <c>CapAdd []</c> and <c>CapDrop</c> = the default set less the seven.
    /// </summary>
    private static HashSet<string> EffectiveCapabilities(HostConfig host)
    {
        static string Bare(string c) => c.StartsWith("CAP_", StringComparison.Ordinal) ? c[4..] : c;
        var dropped = (host.CapDrop ?? []).Select(Bare).ToHashSet(StringComparer.Ordinal);
        var held = dropped.Contains("ALL") ? [] : PodmanDefaultCapabilities.Where(c => !dropped.Contains(c)).ToHashSet(StringComparer.Ordinal);
        held.UnionWith((host.CapAdd ?? []).Select(Bare));
        return held;
    }

    /// <summary>A <c>Binds</c> entry for the expected mount: <c>source:target</c>, or with options, which must hold <c>ro</c> for a read-only one.</summary>
    private static bool IsBindOf(string bind, Expected e)
    {
        var head = $"{e.Source}:{e.Target}";
        if (bind == head) return !e.ReadOnly;
        return bind.StartsWith(head + ":", StringComparison.Ordinal) && (!e.ReadOnly || bind[(head.Length + 1)..].Split(',').Contains("ro"));
    }

    private static bool IsNoNewPrivileges(string option) => option is "no-new-privileges" or "no-new-privileges:true" or "no-new-privileges=true";

    private static bool Label(ContainerConfig config, string name, string value) =>
        config.Labels is not null && config.Labels.TryGetValue(name, out var actual) && actual == value;

    private static bool IsHost(string? mode) => string.Equals(mode, "host", StringComparison.Ordinal);
}
