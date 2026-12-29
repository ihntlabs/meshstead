using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Web.Tests;

/// <summary>
/// An in-memory <see cref="ISandboxClient"/> for the web tests: workspaces are dictionaries of
/// path to text, checkpoints are copies of a workspace's files, and <see cref="Down"/> makes
/// every call throw <see cref="SandboxUnavailableException"/>. After <see cref="Use"/>, until <see cref="Reset"/>, every call
/// goes to a real sandbox instead and none of the fake's state is read or written.
/// </summary>
public sealed class FakeSandbox : ISandboxClient
{
    public const string Unavailable = "The sandbox can't be reached.";

    /// <summary>Workspace → path → text.</summary>
    public Dictionary<string, Dictionary<string, string>> Files { get; } = new();

    /// <summary>Workspace → path → bytes, for <see cref="ExportAsync"/>; the paths are from the workspace's root.</summary>
    public Dictionary<string, Dictionary<string, byte[]>> Bytes { get; } = new();

    /// <summary>(Workspace, path from the workspace's root) of each link: an export refuses them, as the real route does.</summary>
    public HashSet<(string Workspace, string Path)> Links { get; } = new();

    /// <summary>Every <see cref="ExportAsync"/> call that reached the fake, in order: workspace, the path as given, and the most it was asked for.</summary>
    public List<(string Workspace, string Path, long MaxBytes)> ExportCalls { get; } = new();

    /// <summary>Wraps each export's stream, for one that fails or stalls partway. The size stays the file's.</summary>
    public Func<Stream, Stream>? WrapExport { get; set; }

    /// <summary>Workspace → checkpoint id → a copy of that workspace's files.</summary>
    public Dictionary<string, Dictionary<string, Dictionary<string, string>>> Checkpoints { get; } = new();

    /// <summary>Every <see cref="RunAsync"/> call, in order.</summary>
    public List<(string Workspace, RunRequest Request)> Runs { get; } = new();

    /// <summary>Every successful <see cref="RestoreAsync"/> call, in order.</summary>
    public List<(string Workspace, string Checkpoint)> Restores { get; } = new();

    /// <summary>What <see cref="RunAsync"/> answers before its checkpoint state is set.</summary>
    public Func<string, RunRequest, RunResult> OnRun { get; set; } = (workspace, request) => new RunResult(0, "", "", RunEnd.Exited, false);

    /// <summary>Awaited by <see cref="ReadFileAsync"/> and <see cref="ListAsync"/> before they answer.</summary>
    public Func<string, string, Task>? OnRead { get; set; }

    /// <summary>Awaited by <see cref="WriteFileAsync"/> (workspace, path) before it writes.</summary>
    public Func<string, string, Task>? OnWrite { get; set; }

    /// <summary>Every <see cref="StopAsync"/> call that reached the fake, in order.</summary>
    public List<string> Stopped { get; } = new();

    /// <summary>Every <see cref="DeleteWorkspaceAsync"/> call that reached the fake, in order: a repeat is listed again.</summary>
    public List<string> DeletedWorkspaces { get; } = new();

    /// <summary>Additional workspace keys reported by <see cref="ListWorkspacesAsync"/> even without files, bytes, or checkpoints.</summary>
    public HashSet<string> ExtraWorkspaces { get; } = new(StringComparer.Ordinal);

    /// <summary>Every checkpoint <see cref="DeleteCheckpointsAsync"/> was asked to delete, in order.</summary>
    public List<(string Workspace, string Id)> DeletedCheckpoints { get; } = new();

    /// <summary>What <see cref="UsageAsync"/> answers for a workspace; one not listed is counted from <see cref="Files"/> and <see cref="Bytes"/>.</summary>
    public Dictionary<string, WorkspaceUsage> Usage { get; } = new();

    /// <summary>What <see cref="ManifestAsync"/> answers for a workspace; one not listed is built from <see cref="Files"/>, <see cref="Bytes"/>, <see cref="Links"/> and the listed entries, fresh at each call.</summary>
    public Dictionary<string, WorkspaceManifest> Manifests { get; } = new();

    /// <summary>When set, <see cref="ManifestAsync"/> throws and changes nothing (the sandbox's walk failed or it can't be reached).</summary>
    public bool ManifestsFail { get; set; }

    /// <summary>When set, <see cref="ManifestAsync"/> answers null, as a sandbox from before the manifest route (its 404) does.</summary>
    public bool ManifestsNone { get; set; }

    /// <summary>Every workspace <see cref="ManifestAsync"/> was asked about, in order (a call that fails is still a call).</summary>
    public List<string> ManifestsTaken { get; } = new();

    /// <summary>Awaited by <see cref="ManifestAsync"/> (workspace) before it answers: a slow or racing manifest.</summary>
    public Func<string, Task>? BeforeManifest { get; set; }

    /// <summary>Awaited by <see cref="ManifestAsync"/> (workspace) after it took the manifest, before it answers.</summary>
    public Func<string, Task>? AfterManifest { get; set; }

    /// <summary>What <see cref="ZipAsync"/> answers for a workspace; one not listed is the empty zip.</summary>
    public Dictionary<string, byte[]> Zips { get; } = new();

    /// <summary>Every workspace <see cref="UsageAsync"/> was asked about, in order (a call that is refused or fails is still a call).</summary>
    public List<string> UsageAsked { get; } = new();

    /// <summary>Every workspace <see cref="ZipAsync"/> was asked for, in order (a call that is refused or fails is still a call).</summary>
    public List<string> ZipsAsked { get; } = new();

    /// <summary>
    /// When set, each zip's stream gives this many bytes (or the whole zip, if shorter) and then throws <see cref="IOException"/>:
    /// the sandbox's way of saying a zip failed after its first byte, the connection broken. The call itself succeeds.
    /// </summary>
    public int? ZipBreaksAfter { get; set; }

    /// <summary>When set, each zip's stream (after <see cref="ZipBreaksAfter"/>) is what this makes of the workspace's key and the stream: a hung or slow body.</summary>
    public Func<string, Stream, Stream>? WrapZip { get; set; }

    /// <summary>
    /// The protocol <see cref="StatusAsync"/> reports. 1 is a sandbox from before the lifecycle routes: the five lifecycle calls
    /// (usage, zip, stop, delete workspace, delete checkpoints) throw <see cref="SandboxClient.LifecycleUnsupported"/> and change nothing.
    /// </summary>
    public int Protocol { get; set; } = SandboxProtocol.Current;

    /// <summary>The warnings <see cref="StatusAsync"/> reports, as the sandbox service's own /status does.</summary>
    public IReadOnlyList<string> Warnings { get; set; } = [];

    /// <summary>The machine settings <see cref="StatusAsync"/> reports: a current sandbox's, whose image can run containers (<see cref="CurrentMachine"/>); null as an older one.</summary>
    public MachineInfo? Machine { get; set; } = CurrentMachine;

    /// <summary>What the sandbox says its machines are, why, and how many run now (<see cref="SandboxStatus.Isolation"/> and its siblings); null as one from before protocol 4.</summary>
    public string? Isolation { get; set; }
    public string? IsolationReason { get; set; }
    public RunningMachines? Machines { get; set; }

    /// <summary>What a current sandbox with the defaults and a runtime image built for containers reports.</summary>
    public static readonly MachineInfo CurrentMachine = new(2048, 0, 10240L * 1024 * 1024, ImageHasContainers: true);

    /// <summary>The zip of a workspace with no files: only the end-of-central-directory record, as the sandbox answers it.</summary>
    public static readonly byte[] EmptyZip = [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>What <see cref="ListPortsAsync"/> answers for a workspace; one not listed answers <c>new ListeningPorts([], Running: false)</c>.</summary>
    public Dictionary<string, ListeningPorts> ListeningPorts { get; } = new();

    /// <summary>Opens a stream to a workspace's loopback TCP port; when unset, throws <see cref="PreviewPortClosedException"/>.</summary>
    public Func<string, int, CancellationToken, Task<Stream>>? OnOpenTcp { get; set; }

    public bool Down { get; set; }

    /// <summary>The real sandbox every call goes to, from <see cref="Use"/> until <see cref="Reset"/>.</summary>
    private volatile ISandboxClient? _real;

    /// <summary>Sends every call to <paramref name="real"/> until <see cref="Reset"/>.</summary>
    public void Use(ISandboxClient real) => _real = real;

    /// <summary>When set, <see cref="RestoreAsync"/> throws this and changes nothing (the sandbox's "nothing was restored").</summary>
    public SandboxUnavailableException? RestoreFailure { get; set; }

    /// <summary>
    /// <see cref="RestoreAsync"/> stops partway, as the sandbox's unpacking can: the "before undo" copy is kept (an undo's
    /// own, or the redo's), the files are left half put back, and it throws <see cref="RestoreIncompleteException"/>.
    /// </summary>
    public bool HalfRestore { get; set; }

    /// <summary><see cref="RestoreAsync"/> does the whole restore, then throws <see cref="RestoreTimedOutException"/>: the core gave up first.</summary>
    public bool RestoreTimesOut { get; set; }

    /// <summary>What a half-done restore leaves in the workspace besides the checkpoint's files.</summary>
    public const string HalfFile = "half-unpacked.tmp";
    public bool CheckpointsFail { get; set; }
    public bool CheckpointsBusy { get; set; }
    /// <summary>Awaited by <see cref="RunAsync"/> after its checkpoint and before its command: a command under way.</summary>
    public Func<string, RunRequest, Task>? BeforeCommand { get; set; }

    /// <summary>Paths whose read is reported as unreadable, as a file the sandbox can't read is.</summary>
    private readonly Dictionary<string, HashSet<string>> _unreadable = new();

    /// <summary>Reads of this path fail as the sandbox's own "can't be read" 400 (<see cref="ExportProblems.CantBeRead"/>).</summary>
    public void MarkUnreadable(string workspace, string path)
    {
        lock (Gate) GetOrAdd(_unreadable, workspace).Add(path);
    }

    /// <summary>Paths whose content <see cref="ReadFileAsync"/> reports as binary.</summary>
    private readonly Dictionary<string, HashSet<string>> _binary = new();

    /// <summary>Paths whose read is reported as cut: the size the sandbox says the file has, while the text is only what is stored.</summary>
    private readonly Dictionary<string, Dictionary<string, long>> _cut = new();

    /// <summary>Non-file entries (kind "dir" or "link") a listing reports, by name.</summary>
    private readonly Dictionary<string, Dictionary<string, string>> _entries = new();

    /// <summary>Whether <see cref="ListAsync"/> reports its listing as cut.</summary>
    public bool ListCut { get; set; }

    /// <summary>Serializes the state: the host runs tool calls from several threads at once. Never held across an await.</summary>
    private readonly object Gate = new();

    private readonly Dictionary<string, (BackgroundProcessInfo Info, string Stdout, string Stderr)> _processes = new();

    public void SetProcessOutput(string processId, string stdout = "", string stderr = "")
    {
        lock (Gate)
        {
            if (_processes.TryGetValue(processId, out var existing))
                _processes[processId] = (existing.Info, stdout, stderr);
        }
    }

    public void MarkBinary(string workspace, string path)
    {
        lock (Gate) GetOrAdd(_binary, workspace).Add(path);
    }

    /// <summary>Reads of this path report <paramref name="size"/> as the file's size and the text as cut short of it.</summary>
    public void MarkCut(string workspace, string path, long size)
    {
        lock (Gate) GetOrAdd(_cut, workspace)[path] = size;
    }

    public void AddEntry(string workspace, string name, string kind)
    {
        lock (Gate) GetOrAdd(_entries, workspace)[name] = kind;
    }

    public void Reset()
    {
        lock (Gate)
        {
            Files.Clear();
            Bytes.Clear();
            Links.Clear();
            ExportCalls.Clear();
            Stopped.Clear();
            DeletedWorkspaces.Clear();
            ExtraWorkspaces.Clear();
            DeletedCheckpoints.Clear();
            Usage.Clear();
            Zips.Clear();
            ListeningPorts.Clear();
            UsageAsked.Clear();
            ZipsAsked.Clear();
            Manifests.Clear();
            ManifestsTaken.Clear();
            ZipBreaksAfter = null;
            Checkpoints.Clear();
            Runs.Clear();
            Restores.Clear();
            ReplaceCopyAsked.Clear();
            _binary.Clear();
            _cut.Clear();
            _entries.Clear();
            _unreadable.Clear();
            _processes.Clear();
        }
        _real = null;
        Protocol = SandboxProtocol.Current;
        Warnings = [];
        Machine = CurrentMachine;
        (Isolation, IsolationReason, Machines) = (null, null, null);
        OnRun = (workspace, request) => new RunResult(0, "", "", RunEnd.Exited, false);
        OnRead = null;
        OnWrite = null;
        OnOpenTcp = null;
        WrapExport = null;
        WrapZip = null;
        BeforeCommand = null;
        BeforeManifest = null;
        AfterManifest = null;
        Down = false;
        RestoreFailure = null;
        HalfRestore = false;
        RestoreTimesOut = false;
        CheckpointsFail = false;
        CheckpointsBusy = false;
        ManifestsFail = false;
        ManifestsNone = false;
        ListCut = false;
    }

    /// <summary>
    /// <see cref="Guard"/>, then, for a sandbox at <see cref="Protocol"/> 1, what the client makes of its 404 on a lifecycle route:
    /// the sandbox is older than the core.
    /// </summary>
    private async Task GuardLifecycle()
    {
        await Guard();
        if (Protocol < SandboxClient.LifecycleProtocol) throw new SandboxUnavailableException(SandboxClient.LifecycleUnsupported);
    }

    private Task Guard() => Down
        ? Task.FromException(new SandboxUnavailableException(Unavailable))
        : Task.CompletedTask;

    private static Dictionary<string, string> CopyOf(Dictionary<string, string>? files) =>
        files is null ? new() : new(files);

    private static TValue GetOrAdd<TKey, TValue>(Dictionary<TKey, TValue> dict, TKey key)
        where TKey : notnull
        where TValue : new() =>
        dict.TryGetValue(key, out var value) ? value : dict[key] = new();

    /// <summary>The checkpoint rule, shared by RunAsync and WriteFileAsync: copies the workspace's files as they are now, which for a write is before its change.</summary>
    private CheckpointState Checkpoint(string workspace, string? id)
    {
        if (id is null) return CheckpointState.None;
        if (CheckpointsFail) return CheckpointState.Failed;
        var checkpoints = GetOrAdd(Checkpoints, workspace);
        if (checkpoints.ContainsKey(id)) return CheckpointState.Existing;
        checkpoints[id] = CopyOf(Files.GetValueOrDefault(workspace));
        return CheckpointsBusy ? CheckpointState.CreatedWhileBusy : CheckpointState.Created;
    }

    public async Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct)
    {
        if (_real is { } real)
        {
            // Record the real run request too: the seal rows scan what left for the sandbox, not only what the core logged.
            lock (Gate) Runs.Add((workspace, request));
            return await real.RunAsync(workspace, request, ct);
        }
        await Guard();
        CheckpointState checkpoint;
        lock (Gate)
        {
            Runs.Add((workspace, request));
            checkpoint = Checkpoint(workspace, request.Checkpoint);
        }
        if (BeforeCommand is { } before) await before(workspace, request);
        lock (Gate) return OnRun(workspace, request) with { Checkpoint = checkpoint };
    }

    public async Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct)
    {
        if (_real is { } real) return await real.ReadFileAsync(workspace, path, ct);
        await Guard();
        if (OnRead is not null) await OnRead(workspace, path);
        lock (Gate)
        {
            if (Files.GetValueOrDefault(workspace)?.TryGetValue(path, out var text) is true)
            {
                if (_unreadable.GetValueOrDefault(workspace)?.Contains(path) is true)
                    throw BadRequest(ExportProblems.CantBeRead);
                var binary = _binary.GetValueOrDefault(workspace)?.Contains(path) is true;
                if (_cut.GetValueOrDefault(workspace)?.TryGetValue(path, out var size) is true)
                    return new FileContent(text, size, true, binary);
                return new FileContent(text, text.Length, false, binary);
            }
            // As the route: a folder read as a file is the sandbox's own wrong-kind 400; only nothing-there is null.
            if (path != "." && Files.GetValueOrDefault(workspace)?.Keys.Any(k => k.StartsWith(path + "/", StringComparison.Ordinal)) is true)
                throw BadRequest(ExportProblems.NotAFile);
            return null;
        }
    }

    public async Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct)
    {
        if (_real is { } real) return await real.WriteFileAsync(workspace, path, request, ct);
        await Guard();
        if (OnWrite is not null) await OnWrite(workspace, path);
        lock (Gate)
        {
            var checkpoint = Checkpoint(workspace, request.Checkpoint);
            GetOrAdd(Files, workspace)[path] = request.Text;
            return new WriteFileResult(checkpoint);
        }
    }

    public async Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct)
    {
        if (_real is { } real) return await real.ListAsync(workspace, path, ct);
        await Guard();
        if (OnRead is not null) await OnRead(workspace, path);
        lock (Gate)
        {
            // As the route: the folder's own direct children. A folder nothing lives under is not there; the top folder of a
            // workspace the fake has no files for is not there either (what the route's missing-workspace 404 becomes).
            if (path == "." && !Files.ContainsKey(workspace)) return null;
            var prefix = path == "." ? "" : path + "/";
            var entries = new List<FileEntry>();
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in Files.GetValueOrDefault(workspace)?.Keys ?? Enumerable.Empty<string>())
            {
                if (!p.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var rest = p[prefix.Length..];
                if (rest.Length == 0) continue;
                var slash = rest.IndexOf('/');
                if (slash < 0) entries.Add(new FileEntry(rest, "file", Files[workspace][p].Length));
                else dirs.Add(rest[..slash]);
            }
            if (path == ".")
                entries.AddRange(_entries.GetValueOrDefault(workspace)?.Select(e => new FileEntry(e.Key, e.Value, 0))
                    ?? Enumerable.Empty<FileEntry>());
            entries.AddRange(dirs.Select(d => new FileEntry(d, "dir", 0)));
            if (path != "." && entries.Count == 0)
            {
                // As the route: a file listed as a folder is the sandbox's own wrong-kind 400; only nothing-there is null.
                if (Files.GetValueOrDefault(workspace)?.ContainsKey(path) is true) throw BadRequest(ExportProblems.NotAFolder);
                return null;
            }
            entries.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name));
            return new FileListing(entries, ListCut);
        }
    }

    public Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct) => RestoreAsync(workspace, checkpoint, false, ct);

    /// <summary>Whether each restore, in order, asked for an existing "before undo" copy to be replaced.</summary>
    public List<bool> ReplaceCopyAsked { get; } = new();

    public async Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct)
    {
        if (_real is { } real) return await real.RestoreAsync(workspace, checkpoint, replaceCopy, ct);
        lock (Gate) ReplaceCopyAsked.Add(replaceCopy);
        await Guard();
        if (RestoreFailure is { } failure) throw failure;
        lock (Gate)
        {
            if (Checkpoints.GetValueOrDefault(workspace)?.TryGetValue(checkpoint, out var files) is not true)
                return false;
            var redo = checkpoint.StartsWith("undo-", StringComparison.Ordinal);
            // As the sandbox does: a "before undo" copy already there is kept unless the caller asks for it to be replaced
            // (it may be the way back from an undo that did not finish), and a redo's copy is dropped once it has worked.
            if (!redo && replaceCopy) Checkpoints[workspace][CheckpointId.BeforeUndoOf(checkpoint)] = CopyOf(Files.GetValueOrDefault(workspace));
            else if (!redo) Checkpoints[workspace].TryAdd(CheckpointId.BeforeUndoOf(checkpoint), CopyOf(Files.GetValueOrDefault(workspace)));
            if (HalfRestore)
            {
                var half = CopyOf(files);
                half[HalfFile] = "?";
                Files[workspace] = half;
                throw new RestoreIncompleteException("The checkpoint was only partly put back: the workspace is half restored.");
            }
            Files[workspace] = CopyOf(files);
            if (redo) Checkpoints[workspace].Remove(checkpoint);
            Restores.Add((workspace, checkpoint));
        }
        if (RestoreTimesOut) throw new RestoreTimedOutException();
        return true;
    }

    /// <summary>
    /// The workspace's entries as a manifest, fresh at each call (what a turn changed shows in it), unless the workspace is in
    /// <see cref="Manifests"/>. A file's times are a hash of its content: any write, even to the same size, moves them, as a
    /// real write moves the ctime no command can set back. Links are listed with no target (the fake keeps none) and folders
    /// carry none; the seven pruned names are not special here - nothing is descended, so there is nothing under them.
    /// </summary>
    public async Task<WorkspaceManifest?> ManifestAsync(string workspace, CancellationToken ct)
    {
        if (_real is { } real) return await real.ManifestAsync(workspace, ct);
        lock (Gate) ManifestsTaken.Add(workspace);
        await Guard();
        if (ManifestsFail) throw new SandboxUnavailableException(Unavailable);
        if (ManifestsNone) return null;
        if (BeforeManifest is { } before) await before(workspace);
        WorkspaceManifest manifest;
        lock (Gate)
        {
            manifest = Manifests.TryGetValue(workspace, out var set) ? set : new WorkspaceManifest(EntriesOf(workspace), TooMany: false);
        }
        if (AfterManifest is { } after) await after(workspace);
        return manifest;
    }

    private List<ManifestEntry> EntriesOf(string workspace)
    {
        var entries = new List<ManifestEntry>();
        foreach (var (path, text) in Files.GetValueOrDefault(workspace) ?? []) entries.Add(EntryOf(path, System.Text.Encoding.UTF8.GetByteCount(text), text));
        foreach (var (path, bytes) in Bytes.GetValueOrDefault(workspace) ?? []) entries.Add(EntryOf(path, bytes.Length, bytes));
        foreach (var (path, kind) in _entries.GetValueOrDefault(workspace) ?? [])
            entries.Add(kind == "dir"
                ? new ManifestEntry(ManifestKinds.Dir, null, 1_000, 1_000, 493, path, null)
                : new ManifestEntry(ManifestKinds.Link, null, 1_000, 1_000, 511, path, null));
        foreach (var (where, path) in Links.Where(l => l.Workspace == workspace))
            entries.Add(new ManifestEntry(ManifestKinds.Link, null, 1_000, 1_000, 511, path, null));
        entries.Sort((x, y) => string.CompareOrdinal(x.Path, y.Path));
        return entries;
    }

    /// <summary>A file entry whose times are its content's hash: what the turn wrote decides what the diff sees.</summary>
    private static ManifestEntry EntryOf(string path, long size, string content) =>
        HashedEntry(path, size, System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));

    /// <summary>As the text overload, for binary content: the bytes are hashed, so any write moves the times.</summary>
    private static ManifestEntry EntryOf(string path, long size, byte[] content) =>
        HashedEntry(path, size, System.Security.Cryptography.SHA256.HashData(content));

    private static ManifestEntry HashedEntry(string path, long size, byte[] hash)
    {
        var time = BitConverter.ToInt64(hash, 0) & 0x7FFF_FFFF_FFFF_FFFF;
        return new ManifestEntry(ManifestKinds.File, size, time, time, 420, path, null);
    }

    public async Task<SandboxStatus> StatusAsync(CancellationToken ct)
    {
        if (_real is { } real) return await real.StatusAsync(ct);
        await Guard();
        return new SandboxStatus("test", true, Warnings, Protocol, Machine, Isolation, IsolationReason, Machines);
    }

    /// <summary>As the route: the regular files' count and bytes; a workspace that is not there is zeros, and nothing is created.</summary>
    public async Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct)
    {
        if (_real is { } real) return await real.UsageAsync(workspace, ct);
        lock (Gate) UsageAsked.Add(workspace);
        await GuardLifecycle();
        lock (Gate) return UsageOf(workspace);
    }

    private WorkspaceUsage UsageOf(string workspace)
    {
        if (Usage.TryGetValue(workspace, out var set)) return set;
        var texts = (Files.GetValueOrDefault(workspace) ?? []).Values.Select(t => (long)System.Text.Encoding.UTF8.GetByteCount(t));
        var bytes = (Bytes.GetValueOrDefault(workspace) ?? []).Values.Select(b => (long)b.Length);
        var all = texts.Concat(bytes).ToList();
        return new WorkspaceUsage(all.Count, all.Sum(), false);
    }

    /// <summary>As the route: a workspace over <see cref="SandboxLimits.MaxZipBytes"/> (by <see cref="Usage"/>) is refused before any byte.</summary>
    public async Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct)
    {
        if (_real is { } real) return await real.ZipAsync(workspace, ct);
        lock (Gate) ZipsAsked.Add(workspace);
        await GuardLifecycle();
        byte[] zip;
        lock (Gate)
        {
            if (UsageOf(workspace).Bytes > SandboxLimits.MaxZipBytes)
                throw new WorkspaceTooLargeException($"{SandboxClient.Refused} {LifecycleProblems.ZipTooLarge}");
            zip = Zips.GetValueOrDefault(workspace) ?? EmptyZip;
        }
        Stream stream = new MemoryStream(zip, writable: false);
        if (ZipBreaksAfter is { } after) stream = new BreaksAfter(stream, after);
        if (WrapZip is { } wrap) stream = wrap(workspace, stream);
        return new SandboxZip(stream, new NoOwner());
    }

    public async Task StopAsync(string workspace, CancellationToken ct)
    {
        if (_real is { } real) { await real.StopAsync(workspace, ct); return; }
        await GuardLifecycle();
        lock (Gate) Stopped.Add(workspace);
    }

    /// <summary>As the route: the files and the checkpoints go, and a workspace that is not there is deleted all the same.</summary>
    public async Task DeleteWorkspaceAsync(string workspace, CancellationToken ct)
    {
        if (_real is { } real) { await real.DeleteWorkspaceAsync(workspace, ct); return; }
        await GuardLifecycle();
        lock (Gate)
        {
            DeletedWorkspaces.Add(workspace);
            Files.Remove(workspace);
            Bytes.Remove(workspace);
            Checkpoints.Remove(workspace);
            ExtraWorkspaces.Remove(workspace);
            Links.RemoveWhere(l => l.Workspace == workspace);
            _binary.Remove(workspace);
            _cut.Remove(workspace);
            _entries.Remove(workspace);
        }
    }

    /// <summary>Ids that are not there are fine. The client's split into requests of at most 500 is not mirrored: the fake takes the whole list.</summary>
    public async Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (_real is { } real) { await real.DeleteCheckpointsAsync(workspace, ids, ct); return; }
        await GuardLifecycle();
        lock (Gate)
            foreach (var id in ids)
            {
                DeletedCheckpoints.Add((workspace, id));
                Checkpoints.GetValueOrDefault(workspace)?.Remove(id);
            }
    }

    public async Task<IReadOnlyList<string>?> ListWorkspacesAsync(CancellationToken ct)
    {
        if (_real is { } real) return await real.ListWorkspacesAsync(ct);
        await Guard();
        if (Protocol < SandboxClient.ListWorkspacesProtocol) return null;
        lock (Gate)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            keys.UnionWith(Files.Keys);
            keys.UnionWith(Bytes.Keys);
            keys.UnionWith(Checkpoints.Keys);
            keys.UnionWith(ExtraWorkspaces);
            return [.. keys.Order(StringComparer.Ordinal)];
        }
    }

    public async Task<ListeningPorts> ListPortsAsync(string workspace, CancellationToken ct)
    {
        if (_real is { } real) return await real.ListPortsAsync(workspace, ct);
        await Guard();
        lock (Gate)
            return ListeningPorts.GetValueOrDefault(workspace) ?? new ListeningPorts([], Running: false);
    }

    public async Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct)
    {
        if (_real is { } real) return await real.OpenTcpAsync(workspace, port, ct);
        await Guard();
        if (OnOpenTcp is { } open) return await open(workspace, port, ct);
        throw new PreviewPortClosedException($"Nothing is listening on port {port}.");
    }

    /// <summary>
    /// As the real route, checked in its order: the path is inside the workspace, from its root, and normalised
    /// by <see cref="SandboxPath.TryNormalize"/> (a bad path is refused with its error); an empty path or a folder is "not a
    /// file"; <paramref name="maxBytes"/> outside 1 to <see cref="SandboxLimits.MaxExportBytes"/> is refused; a link, or a
    /// path through one, is refused; a file larger than <paramref name="maxBytes"/> is refused; nothing there is null.
    /// <see cref="Bytes"/> are exported as they are and text in <see cref="Files"/> as UTF-8.
    /// Not mirrored: the file changing under the copy, an unreadable file, and the sandbox's own time limit.
    /// </summary>
    public async Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct)
    {
        if (_real is { } real) return await real.ExportAsync(workspace, path, maxBytes, ct);
        lock (Gate) ExportCalls.Add((workspace, path, maxBytes));
        await Guard();
        if (!SandboxPath.TryNormalize(path, out var normalized, out var error)) throw Refusal(error);
        if (normalized == ".") throw Refusal(ExportProblems.NotAFile);
        if (maxBytes is < 1 or > SandboxLimits.MaxExportBytes) throw Refusal(ExportProblems.BadMax);
        path = normalized;
        byte[] bytes;
        lock (Gate)
        {
            // A link anywhere on the way, the first segment and the file itself included.
            var parts = path.Split('/');
            for (var i = 1; i <= parts.Length; i++)
                if (Links.Contains((workspace, string.Join('/', parts[..i])))) throw Refusal(ExportProblems.IsALink);
            if (Bytes.GetValueOrDefault(workspace)?.TryGetValue(path, out var stored) is true) bytes = stored;
            else if (Files.GetValueOrDefault(workspace)?.TryGetValue(path, out var text) is true) bytes = System.Text.Encoding.UTF8.GetBytes(text);
            else
            {
                var folder = path + "/";
                var isFolder = (Bytes.GetValueOrDefault(workspace)?.Keys ?? Enumerable.Empty<string>())
                    .Concat(Files.GetValueOrDefault(workspace)?.Keys ?? Enumerable.Empty<string>())
                    .Concat(Links.Where(l => l.Workspace == workspace).Select(l => l.Path))
                    .Any(k => k.StartsWith(folder, StringComparison.Ordinal));
                if (isFolder) throw Refusal(ExportProblems.NotAFile);
                return null;
            }
        }
        if (bytes.Length > maxBytes) throw Refusal(ExportProblems.TooLarge);
        Stream content = new MemoryStream(bytes, writable: false);
        if (WrapExport is { } wrap) content = wrap(content);
        return new SandboxExport(content, bytes.Length, new NoOwner());
    }

    private static SandboxUnavailableException Refusal(string title) => new($"{SandboxClient.Refused} {title}");

    /// <summary>The sandbox route's own wrong-kind answer, as the client's structured 400 (<see cref="SandboxBadRequestException"/>).</summary>
    private static SandboxBadRequestException BadRequest(string title) => new(title);

    /// <summary>A stream that gives <paramref name="limit"/> bytes of <paramref name="inner"/> and then a broken connection.</summary>
    private sealed class BreaksAfter(Stream inner, int limit) : Stream
    {
        private int _given;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var room = Math.Min(buffer.Length, limit - _given);
            var read = room > 0 ? await inner.ReadAsync(buffer[..room], ct) : 0;
            if (read == 0) throw new IOException("The response ended prematurely.");
            _given += read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    public Task<StartProcessResult> StartProcessAsync(string workspace, StartProcessRequest request, CancellationToken ct)
    {
        var id = $"p-{Guid.NewGuid().ToString("N")[..12]}";
        var info = new BackgroundProcessInfo(id, request.Name, request.Command, Pid: 1000, BackgroundProcessStatuses.Running, ExitCode: null, StartedAt: DateTimeOffset.UtcNow, FinishedAt: null);
        lock (Gate) _processes[id] = (info, "", "");
        return Task.FromResult(new StartProcessResult(info, CheckpointState.None));
    }

    public Task<ProcessListResult> ListProcessesAsync(string workspace, CancellationToken ct)
    {
        lock (Gate)
            return Task.FromResult(new ProcessListResult([.. _processes.Values.Select(v => v.Info)]));
    }

    public Task<ProcessLogsResult?> GetProcessAsync(string workspace, string id, int tailLines, CancellationToken ct)
    {
        lock (Gate)
        {
            if (!_processes.TryGetValue(id, out var entry)) return Task.FromResult<ProcessLogsResult?>(null);
            return Task.FromResult<ProcessLogsResult?>(new ProcessLogsResult(entry.Info, entry.Stdout, entry.Stderr, Truncated: false));
        }
    }

    public Task<BackgroundProcessInfo?> KillProcessAsync(string workspace, string id, CancellationToken ct)
    {
        lock (Gate)
        {
            if (!_processes.TryGetValue(id, out var entry)) return Task.FromResult<BackgroundProcessInfo?>(null);
            var killed = entry.Info with { Status = BackgroundProcessStatuses.Exited, ExitCode = 137 };
            _processes[id] = (killed, entry.Stdout, entry.Stderr);
            return Task.FromResult<BackgroundProcessInfo?>(killed);
        }
    }

    private sealed class NoOwner : IDisposable
    {
        public void Dispose() { }
    }
}
