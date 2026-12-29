using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Meshstead.Sandbox.Protocol;

public static partial class CheckpointId
{
    public static string ForTurn(Guid turn) => turn.ToString("N");
    public static string BeforeUndoOf(string checkpoint) => "undo-" + checkpoint;

    [GeneratedRegex(@"^(undo-)?[0-9a-f]{32}\z")]
    private static partial Regex Valid();

    /// <summary>^(undo-)?[0-9a-f]{32}\z</summary>
    public static bool IsValid(string? id) => id is not null && Valid().IsMatch(id);
}

/// <summary>
/// The restore route's one optional query parameter: <c>replaceCopy=true</c> asks a restore of a turn's checkpoint to save
/// the files as they are now as its "before undo" copy even when one is there already. Left out (a client from before
/// it), a copy already there is kept. A sandbox from before it ignores the parameter, and always replaced the copy.
/// </summary>
public static class RestoreQuery
{
    public const string ReplaceCopy = "replaceCopy";
}

/// <summary>The engine names made from a workspace key. Checkpoint volumes have their own namespace: a key starts "p-" or "r-", never "ckpt-".</summary>
public static class SandboxNames
{
    public static string Container(string prefix, string key) => $"{prefix}-{key}";
    public static string WorkspaceVolume(string prefix, string key) => $"{prefix}-{key}";
    public static string CheckpointVolume(string prefix, string key) => $"{prefix}-ckpt-{key}";
}

/// <summary>None: no checkpoint was asked for. Created: this call made it. CreatedWhileBusy: this call made it while another turn's command was still running, so it may hold that command's half-done work. Existing: an earlier call had. Failed: it could not be made; the call ran anyway.</summary>
public enum CheckpointState { None, Created, CreatedWhileBusy, Existing, Failed }

/// <summary>
/// A non-secret Git transport descriptor, protocol 6: which provider kind the run's Git transports are for, and that provider's
/// canonical host. Nothing else - no URL, no path, no credential - and at most eight of them on one run (<see cref="SandboxLimits"/>).
/// The sandbox derives the environment from the host alone; the kind is carried for validation and matching only.
/// Protocol 7 added <see cref="SignedHosts"/>, the hosts the core signs this run's API requests for (at most eight, each canonical as the
/// host is, none of them any descriptor's host), which the sandbox names to the command, and <see cref="CommitName"/> with
/// <see cref="CommitEmail"/> (both or neither, <see cref="CommitIdentity"/>), which become the command's Git identity. Each is left out of
/// the JSON when it is not set.
/// </summary>
public sealed record GitTransport(string Kind, string Host,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? SignedHosts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CommitName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CommitEmail = null)
{
    /// <summary>The kind and the host only: a person's commit name and email are in no printed form.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Kind = ").Append(Kind).Append(", Host = ").Append(Host);
        return true;
    }
}

/// <summary>
/// <c>TimeoutSeconds</c> is the request's whole budget: the wait for the workspace, its checkpoint and the command.
/// <c>CommandSeconds</c>, when given (1 to <c>TimeoutSeconds</c>), is the longest the command itself may run; without it
/// the command may use whatever is left of the budget. <see cref="GitTransports"/>, protocol 6, names the run's non-secret Git
/// transport descriptors; absent (a core from before it, or a run with no Git connection) there are none and the command's
/// environment is unchanged. <see cref="SecretEnvironment"/>, protocol 9, carries ephemeral secret environment variables for
/// this single command only and is omitted from serialization when null and excluded from <see cref="ToString"/>.
/// <see cref="CodeModeToken"/>, protocol 11, carries an ephemeral per-command Code Mode bearer token for <c>p-</c>/<c>r-</c>
/// workspaces only; it is omitted from serialization when null and redacted to <c>HasCodeModeToken = true</c> in <see cref="ToString"/>.
/// </summary>
public sealed record RunRequest(string Command, string? Stdin, int TimeoutSeconds, string? Checkpoint = null, int? CommandSeconds = null,
    IReadOnlyList<GitTransport>? GitTransports = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? SecretEnvironment = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CodeModeToken = null)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Command = ").Append(Command)
            .Append(", TimeoutSeconds = ").Append(TimeoutSeconds);
        if (Checkpoint is not null) builder.Append(", Checkpoint = ").Append(Checkpoint);
        if (CommandSeconds is not null) builder.Append(", CommandSeconds = ").Append(CommandSeconds);
        if (GitTransports is not null) builder.Append(", GitTransportsCount = ").Append(GitTransports.Count);
        if (SecretEnvironment is not null) builder.Append(", SecretCount = ").Append(SecretEnvironment.Count);
        if (CodeModeToken is not null) builder.Append(", HasCodeModeToken = true");
        return true;
    }
}
/// <summary>
/// Why a command ended. Exited: it ended by itself, and <see cref="RunResult.ExitCode"/> is its code. TimedOut: it was
/// stopped at its time limit (124 when TERM ended it, 137 when KILL was needed). OutOfMemory: it ended 137 while the
/// workspace's memory limit killed something, which the container's own count of memory kills showed. Lost: the
/// sandbox lost track of it (the workspace was shut down, or the engine stopped answering), so there is no exit code.
/// NotStarted: the request's time ran out before the command could start; nothing ran. Unanswered: the engine never
/// answered starting it, so it may not have run, or may still be running.
/// </summary>
public enum RunEnd { Exited, TimedOut, OutOfMemory, Lost, NotStarted, Unanswered }

/// <summary>
/// A command's exit code, its output, why it ended (<see cref="RunEnd"/>), and what became of the undo point.
/// </summary>
public sealed record RunResult(int ExitCode, string Stdout, string Stderr, RunEnd End, bool OutputCut, CheckpointState Checkpoint = CheckpointState.None)
{
    /// <summary>The run ran out of its time: the command was stopped at its limit, never started within it, or never got an answer starting.</summary>
    [JsonIgnore]
    public bool TimedOut => End is RunEnd.TimedOut or RunEnd.NotStarted or RunEnd.Unanswered;
}
public sealed record WriteFileRequest(string Text, string? Checkpoint = null);
/// <summary>What became of the undo point the write may have made (<see cref="RunResult.Checkpoint"/>).</summary>
public sealed record WriteFileResult(CheckpointState Checkpoint);
public sealed record FileContent(string Text, long Size, bool Cut, bool Binary);
public sealed record FileEntry(string Name, string Kind, long Size);   // Kind: "file" | "dir" | "link" | "other"
/// <summary>At most SandboxLimits.MaxEntries entries, by name. Cut: the folder holds more than these (the entry cap was hit, or the listing output was cut short).</summary>
public sealed record FileListing(IReadOnlyList<FileEntry> Entries, bool Cut);
/// <summary>
/// <see cref="Protocol"/> is the version of the sandbox's API (<see cref="SandboxProtocol.Current"/>). A sandbox from before
/// the field answers without it, which reads as 1: no usage, stop, delete-workspace or delete-checkpoints routes.
/// <see cref="Machine"/> is the sandbox's machine settings; null from a sandbox from before it. <see cref="Isolation"/> is what the
/// workspaces' machines are (<see cref="SandboxIsolation"/>) and <see cref="IsolationReason"/> says why, in one sentence (the
/// doctor's own when microVMs were wanted and could not be used); <see cref="Machines"/> says how many run now. All three are null
/// from a sandbox of protocol 3 or older, which a core of protocol 4 reads as "not said".
/// </summary>
public sealed record SandboxStatus(string Version, bool ImagePresent, IReadOnlyList<string> Warnings, int Protocol = 1, MachineInfo? Machine = null,
    string? Isolation = null, string? IsolationReason = null, RunningMachines? Machines = null, BackupSummary? Backups = null);

/// <summary>
/// The nightly workspace backups (microVMs only): the last finished night (null before any), when it finished, with the sandbox's own
/// offset, its counts, and the hour at whose half past they run (the sandbox's local time).
/// </summary>
public sealed record BackupSummary(DateOnly? Night, DateTimeOffset? FinishedAt, int Copied, int Unchanged, int Skipped, int Failed, int Hour);

/// <summary>The values of <see cref="SandboxStatus.Isolation"/>.</summary>
public static class SandboxIsolation
{
    /// <summary>Each workspace is a rootless container; every one shares the computer's kernel.</summary>
    public const string Containers = "containers";
    /// <summary>Each workspace is a cloud-hypervisor microVM with a kernel of its own.</summary>
    public const string MicroVm = "microvm";
}

/// <summary>The machines running now: how many, and the memory in MB the sandbox has reserved for them together.</summary>
public sealed record RunningMachines(int Count, int ReservedMemoryMb);

/// <summary>
/// A workspace machine's settings, as the sandbox has them: each machine's memory, the most all running machines may use
/// together (0: no such check), the layer size past which <c>/status</c> warns, and whether the runtime image can run
/// containers inside a machine (its label <c>meshstead.containers=1</c>), and whether a microVM guest runs compose stacks on its own
/// network (the guest image's label <c>meshstead.guest-compose=1</c>; false for the container backend and for an older guest).
/// </summary>
public sealed record MachineInfo(int MemoryMb, int TotalMemoryMb, long DiskWarnBytes, bool ImageHasContainers, bool GuestCompose = false);

/// <summary>
/// The sandbox API's protocol version. 2 added the usage, stop, delete-workspace and delete-checkpoints routes. 3 added the
/// <see cref="MachineHeader"/>, which a core of protocol 3 sends on every request for a person's workspace. 4 added
/// <see cref="SandboxStatus.Isolation"/>, <see cref="SandboxStatus.IsolationReason"/> and <see cref="SandboxStatus.Machines"/>, which a
/// core of protocol 3 ignores. 5 removed the workspace fingerprint - the route, and the fingerprint a run or a write answered
/// with - leaving the manifest as the one measurement of what a turn changed; a core from before 5 reads the missing route's
/// 404 as "no fingerprint" and leaves the turn unmeasured, and a core of 5 reads a protocol-4 sandbox's missing manifest
/// route the same way, so the core and the sandbox deploy together (one compose unit) until both are on 5. 6 added the run
/// request's optional non-secret Git transport descriptors (<see cref="RunRequest.GitTransports"/>): a core of 6 asks a sandbox's
/// protocol with /status before a run carrying them, and refuses a sandbox below 6 rather than let a private clone downgrade to
/// anonymous Git; an older sandbox reads the added JSON field as absent, so the core and sandbox deploy together here too. 7 added a descriptor's
/// signed hosts and commit identity (<see cref="GitTransport.SignedHosts"/>), and the framing of a path with its one Host on the egress
/// socket: a core of 7 refuses a sandbox below 7 a run carrying descriptors, as above, so they deploy together again.
/// 9 added <see cref="RunRequest.SecretEnvironment"/> for per-command ephemeral secret injection.
/// 10 added targeted file edit (<c>/files/edit</c>), workspace search (<c>/search</c>), and persistent background processes (<c>/processes</c>).
/// 11 added <see cref="RunRequest.CodeModeToken"/> for per-command ephemeral Code Mode RPC (<c>MESHSTEAD_CODE_MODE_URL</c> / <c>MESHSTEAD_CODE_MODE_TOKEN</c>) on <c>p-</c>/<c>r-</c> workspaces.
/// 12 added <c>GET /v1/workspaces</c> (<see cref="WorkspaceList"/>) enumerating stored workspace keys for orphan reconciliation; a 404 from an older sandbox is treated as unsupported/no-op.
/// </summary>
public static class SandboxProtocol
{
    public const int Current = 12;
}

/// <summary>Stored workspace keys reported by <c>GET /v1/workspaces</c> (protocol 12).</summary>
public sealed record WorkspaceList(IReadOnlyList<string> Workspaces);

/// <summary>The listening loopback TCP ports in a running workspace machine (excluding the egress forwarder on 3128).</summary>
public sealed record ListeningPorts(IReadOnlyList<int> Ports, bool Running);

/// <summary>Validates workspace TCP ports exposed through live preview.</summary>
public static class PreviewPort
{
    public const int ForwarderPort = 3128;

    public static bool IsAllowed(int port) => port is >= 1 and <= 65535 && port != ForwarderPort;
}

/// <summary>
/// What the usage route answers: the regular files under a workspace's <c>/workspace</c> and their sizes added up. Links are
/// never followed or counted. <see cref="Cut"/>: the workspace holds more than <see cref="SandboxLimits.MaxUsageEntries"/>
/// entries, so the numbers are of the first ones seen and are a floor, not the whole.
/// </summary>
public sealed record WorkspaceUsage(long Files, long Bytes, bool Cut);

/// <summary>The values of <see cref="ManifestEntry.Type"/>.</summary>
public static class ManifestKinds
{
    public const string File = "file";
    public const string Dir = "dir";
    public const string Link = "link";
    public const string Other = "other";
    /// <summary>A folder the manifest does not track (one of the fixed ignored names): listed once, never descended.</summary>
    public const string Untracked = "untracked";
}

/// <summary>
/// One entry of a workspace's <see cref="WorkspaceManifest"/>, as the fixed script in the workspace's machine listed it (never a
/// read by the service itself). <see cref="Size"/> is set for files (and other non-folder kinds that carry one); folders and
/// links carry none. Times are nanoseconds since the epoch, as <c>stat</c> gives them; <see cref="Mode"/> is the permission
/// bits. <see cref="LinkTarget"/> is a link's own target, never followed.
/// </summary>
public sealed record ManifestEntry(string Type, long? Size, long MtimeNs, long CtimeNs, uint Mode, string Path, string? LinkTarget);

/// <summary>
/// What the manifest route answers: every entry under a workspace's <c>/workspace</c> (files, folders, links, anything else,
/// and one untracked entry per pruned folder), sorted by path (ordinal). <see cref="TooMany"/>: the workspace holds more than
/// <see cref="SandboxLimits.MaxManifestEntries"/> entries or the listing ran past the output cap, so the answer is no usable
/// manifest: the core leaves the turn unmeasured rather than diff a partial tree.
/// </summary>
public sealed record WorkspaceManifest(IReadOnlyList<ManifestEntry> Entries, bool TooMany);

/// <summary>The ids (<see cref="CheckpointId.IsValid"/>) of the checkpoints to delete, at most <see cref="SandboxLimits.MaxCheckpointIds"/>.</summary>
public sealed record DeleteCheckpointsRequest(IReadOnlyList<string> Ids);

public static class SandboxLimits
{
    public const int MaxCommandBytes = 32_000;
    public const int MaxStdinBytes = 1_000_000;
    public const int MaxTimeoutSeconds = 630;
    public const int DefaultTimeoutSeconds = 180;
    public const int FileOperationSeconds = 20;
    public const int MaxOutputBytes = 1_000_000;
    public const int MaxFileBytes = 1_000_000;
    public const int MaxEntries = 1_000;
    /// <summary>A usage count looks at no more than this many entries: past it the count stops and reads <see cref="WorkspaceUsage.Cut"/>.</summary>
    public const int MaxUsageEntries = 200_000;
    /// <summary>A workspace with more entries than this has no usable manifest (<see cref="WorkspaceManifest"/>): the turn is left unmeasured.</summary>
    public const int MaxManifestEntries = 10_000;
    /// <summary>The longest a manifest may take, in milliseconds; past it there is none.</summary>
    public const int ManifestMilliseconds = 10_000;
    /// <summary>The largest file an export copies out of a workspace's outputs folder (100 MiB).</summary>
    public const int MaxExportBytes = 104_857_600;
    /// <summary>An export's whole budget: the wait for the workspace and the copy.</summary>
    public const int ExportSeconds = 45;
    /// <summary>The largest workspace a zip is made of, in bytes (2 GiB).</summary>
    public const long MaxZipBytes = 2_147_483_648L;
    /// <summary>A zip's whole budget, in seconds.</summary>
    public const int ZipSeconds = 600;
    /// <summary>The most checkpoints one delete-checkpoints call names.</summary>
    public const int MaxCheckpointIds = 500;
    /// <summary>The most non-secret Git transport descriptors one run names (<see cref="RunRequest.GitTransports"/>).</summary>
    public const int MaxGitTransports = 8;
    /// <summary>The most ephemeral secret environment variables one run may inject (<see cref="RunRequest.SecretEnvironment"/>).</summary>
    public const int MaxSecretEnvVars = 32;
    /// <summary>The maximum UTF-8 byte length of a single injected secret value.</summary>
    public const int MaxSecretValueBytes = 8_192;
    /// <summary>Minimum length of a per-command Code Mode bearer token (<see cref="RunRequest.CodeModeToken"/>).</summary>
    public const int CodeModeMinTokenLength = 32;
    /// <summary>Maximum length of a per-command Code Mode bearer token (<see cref="RunRequest.CodeModeToken"/>).</summary>
    public const int CodeModeMaxTokenLength = 256;
}

/// <summary>The titles of the lifecycle routes' refusals, as the sandbox's problems carry them.</summary>
public static class LifecycleProblems
{
    public const string TooManyIds = "At most 500 checkpoints can be deleted at once.";
    public const string ZipTooLarge = "The workspace is larger than the most that can be downloaded.";
}

/// <summary>
/// The export route's query parameters: <c>path</c> is the file's path inside the workspace (<c>outputs/plot.png</c>),
/// <c>max</c> the most bytes the caller takes (1 to <see cref="SandboxLimits.MaxExportBytes"/>).
/// </summary>
public static class ExportQuery
{
    public const string Path = "path";
    public const string Max = "max";
}

/// <summary>
/// The titles of an export's refusals, as the sandbox's problems carry them. The core compares the 404's title to
/// <see cref="NothingThere"/> to tell "no such file" from a sandbox that has no export route.
/// </summary>
public static class ExportProblems
{
    public const string NothingThere = "There is nothing at that path.";
    public const string NotAFile = "That is not a file.";
    public const string NotAFolder = "That is not a folder.";
    public const string CantBeRead = "That file can't be read.";
    public const string IsALink = "That is a link. Links aren't followed: share the file itself.";
    public const string TooLarge = "The file is larger than the most that can be shared.";
    public const string Changed = "The file changed while it was being shared. Try again.";
    public static readonly string BadMax = $"The most to share must be between 1 and {SandboxLimits.MaxExportBytes} bytes.";
}

/// <summary>Outcome of a targeted <see cref="EditFileRequest"/> patch.</summary>
public enum EditFileOutcome { Applied, NotFound, MultipleMatches, Identical, Binary, TooLarge }

public sealed record EditFileRequest(string OldText, string NewText, bool ReplaceAll = false, string? Checkpoint = null);

public sealed record EditFileResult(
    EditFileOutcome Outcome,
    int Replacements,
    CheckpointState Checkpoint = CheckpointState.None,
    string? Error = null,
    int? FirstLine = null,
    int? LineDelta = null);

public sealed record SearchFilesRequest(
    string Path = ".",
    string? Pattern = null,
    string? Glob = null,
    bool CaseSensitive = true,
    bool Literal = false,
    int MaxResults = 100);

public sealed record SearchFilesMatch(string Path, int? Line, string? Text);

public sealed record SearchFilesResult(IReadOnlyList<SearchFilesMatch> Matches, bool Truncated, string Engine);

public static class BackgroundProcessStatuses
{
    public const string Running = "running";
    public const string Exited = "exited";
    public const string Killed = "killed";
    public const string Lost = "lost";
}

public sealed record BackgroundProcessInfo(
    string Id,
    string? Name,
    string Command,
    int? Pid,
    string Status,
    int? ExitCode,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);

public sealed record StartProcessRequest(
    string Command,
    string? Name = null,
    string? Checkpoint = null,
    IReadOnlyList<GitTransport>? GitTransports = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? SecretEnvironment = null)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Command = ").Append(Command);
        if (Name is not null) builder.Append(", Name = ").Append(Name);
        if (Checkpoint is not null) builder.Append(", Checkpoint = ").Append(Checkpoint);
        if (GitTransports is not null) builder.Append(", GitTransportsCount = ").Append(GitTransports.Count);
        if (SecretEnvironment is not null) builder.Append(", SecretCount = ").Append(SecretEnvironment.Count);
        return true;
    }
}

public sealed record StartProcessResult(BackgroundProcessInfo Process, CheckpointState Checkpoint = CheckpointState.None);

public sealed record ProcessLogsResult(BackgroundProcessInfo Process, string Stdout, string Stderr, bool Truncated);

public sealed record ProcessInputRequest(string Input);

public sealed record ProcessListResult(IReadOnlyList<BackgroundProcessInfo> Processes);
