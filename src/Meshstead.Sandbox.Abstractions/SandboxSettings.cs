namespace Meshstead.Sandbox.Abstractions;

/// <summary>Bound from the <c>Sandbox</c> section. The host refuses to start without a token of at least 32 characters.</summary>
public sealed class SandboxSettings
{
    public const string Section = "Sandbox";
    public const int MinTokenLength = 32;

    /// <summary>The bearer token the core sends. A secret: never logged, never returned.</summary>
    public string Token { get; set; } = "";
    /// <summary>
    /// The folder the service makes each workspace's network socket in (<c>&lt;folder&gt;/&lt;key&gt;/egress.sock</c>), as the service sees
    /// it: a full path, on persistent storage, the sandbox user's own and mode 0700 (README). Made, 0700, when it is missing.
    /// <para>
    /// One folder per install. Unlike containers and volumes it is not scoped by <see cref="Prefix"/>: a second service given the same
    /// folder would delete this one's sockets at its start, and for a key both hold, replace this one's socket with its own.
    /// </para>
    /// </summary>
    public string EgressDirectory { get; set; } = "";
    /// <summary>The same folder as the host sees it (Compose sets it from <c>MESHSTEAD_SANDBOX_DIR</c>): where a container backend binds it from, and the path a warning names. A full path. Empty: <see cref="EgressDirectory"/>.</summary>
    public string EgressDirectoryOnHost { get; set; } = "";
    /// <summary>The core's egress listener, as <c>host:port</c> (<c>core:8091</c> in Compose).</summary>
    public string EgressCore { get; set; } = "";
    /// <summary>
    /// The token the service writes in every preamble to the core (<c>MESHSTEAD_EGRESS_TOKEN</c>): at least
    /// <see cref="Protocol.EgressWire.MinTokenLength"/> and at most <see cref="Protocol.EgressWire.MaxTokenLength"/> printable characters with no spaces. A secret: never logged, never sent to a workspace.
    /// </summary>
    public string EgressToken { get; set; } = "";
    public string Image { get; set; } = "localhost/meshstead-sandbox-runtime:local";
    /// <summary>
    /// What makes the workspaces' machines: <c>microvm</c> (a cloud-hypervisor microVM per machine, each with its own kernel),
    /// <c>container</c> (workspace folders inside the sandbox container), <c>none</c> (workspace tools off), or <c>auto</c>:
    /// microVMs when the doctor finds every check passing, or container mode when <c>/dev/kvm</c> is absent. One value
    /// for the whole installation. <c>microvm</c> never falls back: the service does not start while a check fails. Compose sets it
    /// from <c>MESHSTEAD_SANDBOX_BACKEND</c>.
    /// </summary>
    public string Backend { get; set; } = BackendAuto;
    public const string BackendAuto = "auto";
    public const string BackendMicroVm = "microvm";
    public const string BackendContainer = "container";
    public const string BackendContainersAlias = "containers";
    public const string BackendNone = "none";

    /// <summary>Whether <see cref="Backend"/> is <c>auto</c> (case aside).</summary>
    public bool IsAuto => string.Equals(Backend, BackendAuto, StringComparison.OrdinalIgnoreCase);
    /// <summary>Whether <see cref="Backend"/> names the microVM backend (case aside).</summary>
    public bool IsMicroVm => string.Equals(Backend, BackendMicroVm, StringComparison.OrdinalIgnoreCase);
    /// <summary>Whether <see cref="Backend"/> names the in-sandbox container backend (case aside).</summary>
    public bool IsContainer => string.Equals(Backend, BackendContainer, StringComparison.OrdinalIgnoreCase)
        || string.Equals(Backend, BackendContainersAlias, StringComparison.OrdinalIgnoreCase);
    /// <summary>Whether <see cref="Backend"/> disables workspaces explicitly (case aside).</summary>
    public bool IsNone => string.Equals(Backend, BackendNone, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The container mode's workspace storage folder, as the service sees it. Empty: <c>&lt;EgressDirectory&gt;/workspaces</c>.
    /// </summary>
    public string WorkspacesDirectory { get; set; } = "";
    /// <summary>The <see cref="WorkspacesDirectory"/> in use: the setting, or <c>&lt;EgressDirectory&gt;/workspaces</c> when it is empty.</summary>
    public string WorkspacesFolder => string.IsNullOrEmpty(WorkspacesDirectory) ? Path.Join(EgressDirectory, "workspaces") : WorkspacesDirectory;

    /// <summary>
    /// The microVMs' folder, as the service (and every VMM, its child) sees it: <c>shared/</c> (the root image, the kernel, the VMM;
    /// read-only in the service's container) and one folder per machine under <c>k/</c>. A full path inside
    /// <see cref="EgressDirectory"/>. Empty: <c>&lt;EgressDirectory&gt;/vm</c>.
    /// </summary>
    public string VmDirectory { get; set; } = "";
    /// <summary>The <see cref="VmDirectory"/> in use: the setting, or <c>&lt;EgressDirectory&gt;/vm</c> when it is empty.</summary>
    public string VmFolder => string.IsNullOrEmpty(VmDirectory) ? Path.Join(EgressDirectory, "vm") : VmDirectory;
    /// <summary>A microVM's workspace disk, in GB: a sparse image, so it takes only what is written to it.</summary>
    public int WorkspaceDiskGb { get; set; } = 64;
    /// <summary>A kept microVM's writable layer (what is installed in it), in GB: a sparse image, like the workspace's.</summary>
    public int LayerDiskGb { get; set; } = 32;
    /// <summary>
    /// The group that owns <c>/dev/kvm</c> on the host, which the service is given in its container (Compose sets it from
    /// <c>MESHSTEAD_KVM_GID</c>, in the microVM override only). 0: not given, and the microVM backend does not start.
    /// </summary>
    public int KvmGid { get; set; }
    /// <summary>
    /// The KVM device as the service sees it. Under <c>auto</c>, a device that is not there means no KVM here: the service runs no
    /// backend (workspace tools are off) instead of refusing to start. A setting only so a test can point it elsewhere.
    /// </summary>
    public string KvmDevice { get; set; } = "/dev/kvm";
    public string Prefix { get; set; } = "meshstead-ws";
    public int IdleSeconds { get; set; } = 300;
    /// <summary>
    /// A person's own workspace machine (<c>p-</c>) is stopped when idle and started again at its next use, with its writable
    /// layer, instead of being removed. False: every workspace container is removed when idle, as before.
    /// </summary>
    public bool KeepStopped { get; set; } = true;
    /// <summary>
    /// A shared room's microVM gives its commands root (passwordless sudo), as a person's own does. False: it gives none. Read at the
    /// service's start, and every room's machine made under the other value is replaced (<c>/workspace</c> stays). A room's container never
    /// gives root. Compose sets it from <c>MESHSTEAD_SANDBOX_ROOM_ROOT</c>.
    /// </summary>
    public bool RoomRoot { get; set; } = true;
    /// <summary>
    /// The longest a kept machine with processes of its own still running stays up after its last use, in hours (default 2).
    /// One with only its own init and forwarder sleeps after <see cref="IdleSeconds"/>.
    /// </summary>
    public int AwakeHours { get; set; } = 2;
    /// <summary>
    /// The most memory all running workspace containers may hold together, in MB: a start that would take the sum past it is
    /// refused (409) until another sleeps. 0: no such check. Set it to the sandbox account's systemd memory cap, less 1 GB.
    /// </summary>
    public int TotalMemoryMb { get; set; }
    /// <summary>A kept machine whose writable layer is larger than this, in MB, is named in <c>/status</c>'s warnings. Nothing is refused for disk.</summary>
    public int DiskWarnMb { get; set; } = 10240;
    /// <summary>Each workspace container's memory, without swap: a ceiling, not a reservation (checkpoint helpers have their own).</summary>
    public int MemoryMb { get; set; } = 2048;
    public double Cpus { get; set; } = 2.0;
    public int PidsLimit { get; set; } = 1024;
    public int TmpfsMb { get; set; } = 512;
    public int KeepCheckpoints { get; set; } = 10;
    public int CheckpointDays { get; set; } = 7;
    public int CheckpointSeconds { get; set; } = 30;
    /// <summary>The hour (0-23, the sandbox's local time) at whose half past the nightly workspace backups run (microVMs only).</summary>
    public int BackupHour { get; set; } = 3;
    /// <summary>How long one workspace's backup copy may take, its guest frozen meanwhile if it is running (1-3600).</summary>
    public int BackupSeconds { get; set; } = 600;
    /// <summary>How many nights of workspace backups are kept (1-365); a workspace's newest archive is kept whatever its age.</summary>
    public int BackupDays { get; set; } = 14;
    public int CheckpointWaitSeconds { get; set; } = 15;
    /// <summary>
    /// A usage count looks at no more than this many entries: past it the count stops and reads
    /// <see cref="Protocol.WorkspaceUsage.Cut"/>. Null when the installation sets nothing, so <see cref="UsageEntryLimit"/> falls
    /// back to the legacy key.
    /// </summary>
    public int? UsageEntries { get; set; }
    /// <summary>
    /// The setting's name before protocol 5 (then the fingerprint's cap too), still bound: an existing installation's
    /// <c>Sandbox:FingerprintEntries</c> keeps working. Used only when <see cref="UsageEntries"/> is not set, so the new key wins.
    /// </summary>
    public int FingerprintEntries { get; set; } = Protocol.SandboxLimits.MaxUsageEntries;
    /// <summary>
    /// The usage walk's entry cap in force: <see cref="UsageEntries"/> when the installation set it, else the legacy
    /// <see cref="FingerprintEntries"/>. The default is <see cref="Protocol.SandboxLimits.MaxUsageEntries"/> either way.
    /// </summary>
    public int UsageEntryLimit => UsageEntries ?? FingerprintEntries;
    /// <summary>A workspace with more entries than this has no usable manifest (<see cref="Protocol.WorkspaceManifest"/>).</summary>
    public int ManifestEntries { get; set; } = Protocol.SandboxLimits.MaxManifestEntries;
    /// <summary>The longest a manifest may take, waiting for the machine included.</summary>
    public int ManifestMilliseconds { get; set; } = Protocol.SandboxLimits.ManifestMilliseconds;
    /// <summary>The entry cap in force: the setting, never above the protocol's hard cap (<see cref="Protocol.SandboxLimits.MaxManifestEntries"/>).</summary>
    public int ManifestEntryLimit => Math.Min(ManifestEntries, Protocol.SandboxLimits.MaxManifestEntries);
    /// <summary>The time bound in force: the setting, never above the protocol's hard cap (<see cref="Protocol.SandboxLimits.ManifestMilliseconds"/>).</summary>
    public int ManifestTimeLimitMs => Math.Min(ManifestMilliseconds, Protocol.SandboxLimits.ManifestMilliseconds);
    /// <summary>
    /// The most bytes of file content a workspace's zip may hold, at most <see cref="Protocol.SandboxLimits.MaxZipBytes"/>
    /// (a larger value counts as that). Under 1 stops startup. Both the count before the zip and the zip itself are held to it.
    /// </summary>
    public long ZipBytes { get; set; } = Protocol.SandboxLimits.MaxZipBytes;

    /// <summary><see cref="ZipBytes"/>, no more than <see cref="Protocol.SandboxLimits.MaxZipBytes"/>.</summary>
    public long ZipLimit => Math.Min(ZipBytes, Protocol.SandboxLimits.MaxZipBytes);
}
