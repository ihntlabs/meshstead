using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.Sandbox.Abstractions;
using Microsoft.Extensions.Logging;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>A finished night of workspace backups: when, and how many of each outcome.</summary>
public sealed record BackupNight(DateOnly Night, DateTimeOffset FinishedAt, int Copied, int Unchanged, int Skipped, int Failed);

/// <summary>
/// The nightly copies of every person's and room's workspace disk (T13), kept on this machine in <c>&lt;vm&gt;/backups</c>:
/// <list type="bullet">
/// <item>One folder per night, <c>YYYY-MM-DD/</c>, with <c>&lt;id16&gt;.img.zst</c> per workspace and <c>manifest.json</c>, written last
/// (to <c>.partial</c>, synced, renamed, the folder synced). A folder without a manifest is unfinished: removed at start.</item>
/// <item>Each copy is undo's frozen copy (<see cref="VmWorkspaceStore.BackupCopyAsync"/>), renamed under the key's locks into
/// <c>staging/</c>, then compressed with the locks released, so nothing waits on compression. <c>staging/</c> is emptied at start.</item>
/// <item>An asleep machine whose image has the previous copy's size and time gets a hard link to that archive (no copy).</item>
/// <item>Disk: a copy needs 2.2 x the image's allocated bytes plus the store's floor; the compression needs 1.1 x the staged copy's plus
/// the floor; otherwise the workspace is skipped.</item>
/// <item>Nights older than <see cref="SandboxSettings.BackupDays"/> go, except each workspace's newest archive.</item>
/// </list>
/// Only keys, never a chat's title or a person's name, are written.
/// </summary>
internal sealed class WorkspaceBackups
{
    public const string ManifestName = "manifest.json";
    public const string StagingName = "staging";
    public const string ArchiveSuffix = ".img.zst";
    private const string Partial = ".partial";
    private const string SinceName = ".since";
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>The program that hard-links an unchanged archive into a new night: absolute, as the store's own.</summary>
    public const string Ln = "/usr/bin/ln";

    /// <summary>The program that compresses a copy: absolute, as the store's own.</summary>
    public const string Zstd = "/usr/bin/zstd";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly SandboxSettings _settings;
    private readonly VmWorkspaceStore _store;
    private readonly TimeProvider _time;
    private readonly Func<string, long> _freeBytes;
    private readonly Func<string, string, CancellationToken, Task<bool>> _compress;
    private readonly ILogger _log;

    /// <param name="compress">Compresses its first path into its second (written whole or not at all); false when it failed.</param>
    public WorkspaceBackups(SandboxSettings settings, VmWorkspaceStore store, string vmDirectory, TimeProvider time, Func<string, long> freeBytes,
        Func<string, string, CancellationToken, Task<bool>> compress, ILogger log)
    {
        _settings = settings;
        _store = store;
        _time = time;
        _freeBytes = freeBytes;
        _compress = compress;
        _log = log;
        Directory = Path.Combine(vmDirectory, "backups");
    }

    /// <summary>Where the nights are: <c>&lt;vm&gt;/backups</c>.</summary>
    public string Directory { get; }

    private string Staging => Path.Combine(Directory, StagingName);

    /// <summary>The newest finished night (its manifest valid), or null before any.</summary>
    public BackupNight? Last { get; private set; }

    /// <summary>When backups were first set up here (persistent across restarts): the "none has finished" warning counts from it.</summary>
    public DateTimeOffset WatchedSince { get; private set; }

    /// <summary>How long without a finished night before the status warns.</summary>
    public static readonly TimeSpan Overdue = TimeSpan.FromHours(36);

    /// <summary>The last night for the status (no night before any), and the hour the nights run at.</summary>
    public Protocol.BackupSummary Summary() => Last is { } n
        ? new(n.Night, n.FinishedAt.ToLocalTime(), n.Copied, n.Unchanged, n.Skipped, n.Failed, _settings.BackupHour)
        : new(null, null, 0, 0, 0, 0, _settings.BackupHour);

    /// <summary>The status's sentences: the last night's failures and skips, and no finished night for <see cref="Overdue"/>.</summary>
    public IEnumerable<string> Warnings(DateTimeOffset now)
    {
        if (Last is { Failed: > 0 } failed) yield return $"Workspace backups: last night ({failed.Night:yyyy-MM-dd}) {failed.Failed} failed.";
        if (Last is { Skipped: > 0 } skipped) yield return $"Workspace backups: last night ({skipped.Night:yyyy-MM-dd}) {skipped.Skipped} skipped for want of disk space.";
        var since = Last?.FinishedAt ?? WatchedSince;
        if (since != default && now - since > Overdue)
            yield return $"Workspace backups: none has finished since {since.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}.";
    }

    /// <summary>The service's start: the folders made, <c>staging/</c> emptied, unfinished nights removed, <see cref="Last"/> read.</summary>
    public void Start()
    {
        MakeFolder(Directory);
        MakeFolder(Staging);
        foreach (var file in System.IO.Directory.EnumerateFiles(Staging)) DeleteQuietly(file);
        foreach (var folder in NightFolders())
            if (!File.Exists(Path.Combine(folder, ManifestName)))
                DeleteFolderQuietly(folder);
        var since = Path.Combine(Directory, SinceName);
        if (!File.Exists(since)) File.WriteAllText(since, _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        WatchedSince = DateTimeOffset.TryParse(File.ReadAllText(since).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at : _time.GetUtcNow();
        Last = ValidNights().Where(n => n.Manifest.Entries.Where(e => e.HasArchive).All(e => File.Exists(Path.Combine(n.Folder, e.Id16 + ArchiveSuffix))))
            .Select(n => n.Summary).FirstOrDefault();
    }

    /// <summary>One night: every person's and room's workspace, one at a time; then the manifest; then the old nights pruned.</summary>
    public async Task<BackupNight> RunNightAsync(DateOnly night, CancellationToken ct)
    {
        MakeFolder(Directory);
        MakeFolder(Staging);
        var folder = Path.Combine(Directory, night.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        // A night already finished (the hour moved later the same day, or a second trigger) is kept as it is: rewriting it could leave
        // its manifest naming archives a crash replaced.
        if (ValidNights().FirstOrDefault(n => n.Manifest.Night == night) is { } done)
        {
            _log.LogInformation("Workspace backups for {Night} are already done", night);
            return done.Summary;
        }
        if (System.IO.Directory.Exists(folder)) DeleteFolderQuietly(folder);
        MakeFolder(folder);
        var previous = ValidNights().FirstOrDefault(n => n.Manifest.Night < night);
        var entries = new List<ManifestEntry>();
        var floor = (long)VmWorkspaceStore.FreeFloorGb << 30;

        foreach (var key in (await _store.KeysAsync(ct)).Where(IsKept).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var id16 = MachineFolders.Id16Of(_settings.Prefix, key);
            var archive = Path.Combine(folder, id16 + ArchiveSuffix);
            var staged = Path.Combine(Staging, id16 + ".img");
            var before = previous?.Manifest.Entries.FirstOrDefault(e => e.Key == key && e.HasArchive);
            var beforeArchive = before is null || previous is null ? null : Path.Combine(previous.Folder, before.Id16 + ArchiveSuffix);
            bool Unchanged(long size, DateTime modified) =>
                beforeArchive is not null && File.Exists(beforeArchive) && before!.ImageBytes == size && before.Modified == modified;
            bool RoomFor(long used) => _freeBytes(Directory) >= (long)(used * 2.2) + floor;

            BackupCopyResult copy;
            try
            {
                copy = await _store.BackupCopyAsync(key, staged, Unchanged, RoomFor, TimeSpan.FromSeconds(_settings.BackupSeconds), ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning("The backup of {Workspace} failed: {ExceptionType}", key, e.GetType().Name);
                copy = new BackupCopyResult(BackupCopyOutcome.Failed, 0, default);
            }

            var entry = new ManifestEntry(key, KindOf(key), id16, Word(copy.Outcome), copy.ImageBytes, 0, 0, copy.Modified);
            if (copy.Outcome == BackupCopyOutcome.Unchanged)
                entry = await LinkAsync(beforeArchive!, archive, ct) ? entry with { CompressedBytes = new FileInfo(archive).Length } : entry with { Outcome = "failed" };
            else if (copy.Outcome == BackupCopyOutcome.Copied)
                entry = await CompressAsync(key, staged, archive, entry, floor, ct);
            entries.Add(entry);
        }

        var manifest = new Manifest(night, _time.GetUtcNow(), entries);
        WriteManifest(folder, manifest);
        Last = manifest.Summary;
        _log.LogInformation("Workspace backups for {Night}: {Copied} copied, {Unchanged} unchanged, {Skipped} skipped, {Failed} failed",
            night, Last.Copied, Last.Unchanged, Last.Skipped, Last.Failed);
        Prune(night);
        return Last;
    }

    private async Task<ManifestEntry> CompressAsync(string key, string staged, string archive, ManifestEntry entry, long floor, CancellationToken ct)
    {
        try
        {
            var used = await VmWorkspaceStore.AllocatedBytesAsync(staged, ct);
            entry = entry with { UsedBytes = used };
            if (_freeBytes(Directory) < (long)(used * 1.1) + floor) return entry with { Outcome = "skipped" };
            if (!await _compress(staged, archive, ct))
            {
                _log.LogWarning("The backup of {Workspace} could not be compressed", key);
                return entry with { Outcome = "failed" };
            }
            return entry with { CompressedBytes = new FileInfo(archive).Length };
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning("The backup of {Workspace} could not be compressed: {ExceptionType}", key, e.GetType().Name);
            DeleteQuietly(archive + Partial);
            return entry with { Outcome = "failed" };
        }
        finally
        {
            DeleteQuietly(staged);
        }
    }

    /// <summary>A hard link from the previous night's archive: an earlier night's file is never written to. False when it failed.</summary>
    private async Task<bool> LinkAsync(string from, string to, CancellationToken ct)
    {
        try
        {
            DeleteQuietly(to);
            var link = await HostCommand.RunAsync(Ln, ["--", from, to], TimeSpan.FromSeconds(30), ct);
            return link.ExitCode == 0 && File.Exists(to);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning("An unchanged backup could not be linked: {ExceptionType}", e.GetType().Name);
            return false;
        }
    }

    /// <summary>The production compressor: <c>zstd</c> to <c>&lt;archive&gt;.partial</c>, synced, renamed.</summary>
    public static async Task<bool> ZstdAsync(string source, string archive, CancellationToken ct)
    {
        var partial = archive + Partial;
        DeleteQuietly(partial);
        var run = await HostCommand.RunAsync(Zstd, ["-q", "-1", "-T2", "-f", "-o", partial, "--", source], Timeout.InfiniteTimeSpan, ct);
        if (run.ExitCode != 0)
        {
            DeleteQuietly(partial);
            return false;
        }
        MachineFolders.FsyncFile(partial);
        MachineFolders.RenameSameFileSystem(partial, archive);
        return true;
    }

    private void WriteManifest(string folder, Manifest manifest)
    {
        foreach (var archive in System.IO.Directory.EnumerateFiles(folder, "*" + ArchiveSuffix)) MachineFolders.FsyncFile(archive);
        var path = Path.Combine(folder, ManifestName);
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("MicroVMs run on Linux only.");
        File.WriteAllBytes(path + Partial, JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        File.SetUnixFileMode(path + Partial, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        MachineFolders.FsyncFile(path + Partial);
        MachineFolders.RenameSameFileSystem(path + Partial, path);
        MachineFolders.FsyncFolder(folder);
        MachineFolders.FsyncFolder(Directory);
    }

    /// <summary>
    /// Nights older than <see cref="SandboxSettings.BackupDays"/> (by their dates) lose their archives, except a workspace's newest; a
    /// night left with no archive goes whole. Failures are logged and retried by the next night.
    /// </summary>
    private void Prune(DateOnly tonight)
    {
        var oldest = tonight.AddDays(-(_settings.BackupDays - 1));
        var nights = ValidNights().ToList();
        var newest = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in nights)
            foreach (var e in n.Manifest.Entries.Where(e => e.HasArchive))
            {
                var file = Path.Combine(n.Folder, e.Id16 + ArchiveSuffix);
                if (File.Exists(file)) newest.TryAdd(e.Key, file);
            }
        var keep = newest.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var n in nights.Where(n => n.Manifest.Night < oldest))
        {
            try
            {
                foreach (var archive in System.IO.Directory.EnumerateFiles(n.Folder, "*" + ArchiveSuffix))
                    if (!keep.Contains(archive)) File.Delete(archive);
                if (!System.IO.Directory.EnumerateFiles(n.Folder, "*" + ArchiveSuffix).Any()) DeleteFolderQuietly(n.Folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("An old night of workspace backups could not be pruned: {ExceptionType}", e.GetType().Name);
            }
        }
    }

    /// <summary>The finished nights, newest first: a manifest that parses, names its own folder's date, and whose archives are all there.</summary>
    private IEnumerable<NightOnDisk> ValidNights()
    {
        foreach (var folder in NightFolders().OrderByDescending(f => f, StringComparer.Ordinal))
        {
            Manifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(Path.Combine(folder, ManifestName)), Json);
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                continue;
            }
            if (manifest?.Entries is null || manifest.Night.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != Path.GetFileName(folder)) continue;
            yield return new NightOnDisk(folder, manifest);
        }
    }

    private IEnumerable<string> NightFolders() =>
        System.IO.Directory.Exists(Directory)
            ? System.IO.Directory.EnumerateDirectories(Directory).Where(f => DateOnly.TryParseExact(Path.GetFileName(f), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            : [];

    private static bool IsKept(string key) => key.StartsWith("p-", StringComparison.Ordinal) || key.StartsWith("r-", StringComparison.Ordinal);

    private static string KindOf(string key) => key.StartsWith("r-", StringComparison.Ordinal) ? "room" : "person";

    private static string Word(BackupCopyOutcome outcome) => outcome switch
    {
        BackupCopyOutcome.Copied => "copied",
        BackupCopyOutcome.Unchanged => "unchanged",
        BackupCopyOutcome.Skipped => "skipped",
        _ => "failed",
    };

    private static void MakeFolder(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("MicroVMs run on Linux only.");
        System.IO.Directory.CreateDirectory(path, Mode0700);
    }

    private static void DeleteQuietly(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void DeleteFolderQuietly(string path)
    {
        try { System.IO.Directory.Delete(path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal sealed record ManifestEntry(string Key, string Kind, string Id16, string Outcome, long ImageBytes, long UsedBytes, long CompressedBytes,
        DateTime Modified)
    {
        [JsonIgnore] public bool HasArchive => Outcome is "copied" or "unchanged";
    }

    private sealed record NightOnDisk(string Folder, Manifest Manifest)
    {
        public BackupNight Summary => Manifest.Summary;
    }

    internal sealed record Manifest(DateOnly Night, DateTimeOffset FinishedAt, IReadOnlyList<ManifestEntry> Entries)
    {
        [JsonIgnore]
        public BackupNight Summary => new(Night, FinishedAt, Entries.Count(e => e.Outcome == "copied"), Entries.Count(e => e.Outcome == "unchanged"),
            Entries.Count(e => e.Outcome == "skipped"), Entries.Count(e => e.Outcome == "failed"));
    }
}
