using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools;

/// <summary>Which way one path moved between the manifest before a turn and the one after it.</summary>
public enum ManifestChangeKind { Added, Modified, Deleted }

/// <summary>One path a turn changed: its kind, its size afterwards (before, for a delete), and the path (from the workspace's top folder).</summary>
public sealed record TurnChange(string Path, long? Size, ManifestChangeKind Kind);

/// <summary>
/// What a turn did to its workspace's files, as a diff of the two manifests (<see cref="ManifestDiff.Between"/>). Each kind is
/// capped at <see cref="ManifestDiff.MaxPerKind"/> entries (ordinal-path-sorted); the totals are the true counts.
/// </summary>
public sealed record TurnChanges(IReadOnlyList<TurnChange> Added, IReadOnlyList<TurnChange> Modified, IReadOnlyList<TurnChange> Deleted,
    int AddedTotal, int ModifiedTotal, int DeletedTotal)
{
    /// <summary>Every change of every kind, as many as there really were.</summary>
    public int Total => AddedTotal + ModifiedTotal + DeletedTotal;
}

/// <summary>
/// The pure diff the turn's measurement is: the manifest taken before its first change against the one after its last
/// (<see cref="CheckpointStore"/>). Renames are a delete plus an add; a directory is reported only when added or deleted, never
/// for its own times; pruned (untracked) folders never diff, not even their add or remove; deleted sizes come from the before
/// manifest, added and modified sizes from the after one.
/// </summary>
public static class ManifestDiff
{
    /// <summary>The most entries kept per kind; the totals stay true past it.</summary>
    public const int MaxPerKind = 200;

    /// <summary>True when any path segment begins with '.' (e.g. ".config/chromium-headless", ".playwright-mcp/console.log", "sub/.DS_Store").</summary>
    public static bool IsDotPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var segment in path.Split('/'))
        {
            if (segment.Length > 0 && segment[0] == '.') return true;
        }
        return false;
    }

    /// <summary>Returns a copy of <paramref name="diff"/> with dotfile/dot-directory paths removed and totals adjusted.</summary>
    public static TurnChanges FilterDotPaths(TurnChanges diff)
    {
        var added = diff.Added.Where(c => !IsDotPath(c.Path)).ToList();
        var modified = diff.Modified.Where(c => !IsDotPath(c.Path)).ToList();
        var deleted = diff.Deleted.Where(c => !IsDotPath(c.Path)).ToList();
        var addedTotal = Math.Max(added.Count, diff.AddedTotal - (diff.Added.Count - added.Count));
        var modifiedTotal = Math.Max(modified.Count, diff.ModifiedTotal - (diff.Modified.Count - modified.Count));
        var deletedTotal = Math.Max(deleted.Count, diff.DeletedTotal - (diff.Deleted.Count - deleted.Count));
        return new TurnChanges(added, modified, deleted, addedTotal, modifiedTotal, deletedTotal);
    }

    /// <summary>Both manifests must be complete (<see cref="WorkspaceManifest.TooMany"/> is never diffed): the caller leaves the turn unmeasured instead.</summary>
    public static TurnChanges Between(WorkspaceManifest before, WorkspaceManifest after)
    {
        if (before.TooMany || after.TooMany) throw new ArgumentException("A partial manifest is never diffed.");

        var beforeByPath = before.Entries.Where(e => e.Type != ManifestKinds.Untracked && !IsDotPath(e.Path)).ToDictionary(e => e.Path, StringComparer.Ordinal);
        var afterByPath = after.Entries.Where(e => e.Type != ManifestKinds.Untracked && !IsDotPath(e.Path)).ToDictionary(e => e.Path, StringComparer.Ordinal);

        var added = afterByPath.Where(pair => !beforeByPath.ContainsKey(pair.Key))
            .Select(pair => new TurnChange(pair.Key, pair.Value.Size, ManifestChangeKind.Added)).ToList();
        var deleted = beforeByPath.Where(pair => !afterByPath.ContainsKey(pair.Key))
            .Select(pair => new TurnChange(pair.Key, pair.Value.Size, ManifestChangeKind.Deleted)).ToList();
        var common = beforeByPath.Join(afterByPath, pair => pair.Key, pair => pair.Key, (b, a) => (Before: b.Value, After: a.Value)).ToList();
        // One path becoming another kind (a folder swapped for a file, say) is the old entry gone and a new one there:
        // a delete plus an add, never a "modification" - an empty folder has no contents to speak for it.
        var replaced = common.Where(pair => pair.Before.Type != pair.After.Type).ToList();
        var modified = common.Where(pair => pair.Before.Type == pair.After.Type && Changed(pair.Before, pair.After))
            .Select(pair => new TurnChange(pair.After.Path, pair.After.Size, ManifestChangeKind.Modified)).ToList();
        added.AddRange(replaced.Select(pair => new TurnChange(pair.After.Path, pair.After.Size, ManifestChangeKind.Added)));
        deleted.AddRange(replaced.Select(pair => new TurnChange(pair.Before.Path, pair.Before.Size, ManifestChangeKind.Deleted)));

        added.Sort((x, y) => string.CompareOrdinal(x.Path, y.Path));
        deleted.Sort((x, y) => string.CompareOrdinal(x.Path, y.Path));
        modified.Sort((x, y) => string.CompareOrdinal(x.Path, y.Path));
        return new TurnChanges(added.Take(MaxPerKind).ToList(), modified.Take(MaxPerKind).ToList(), deleted.Take(MaxPerKind).ToList(),
            added.Count, modified.Count, deleted.Count);
    }

    /// <summary>What makes an entry a change: files on size, times and mode; links on target, times and mode; folders on neither (only their presence, handled by the caller).</summary>
    private static bool Changed(ManifestEntry before, ManifestEntry after) => before.Type switch
    {
        ManifestKinds.Dir or ManifestKinds.Untracked => false,
        ManifestKinds.Link => before.LinkTarget != after.LinkTarget || before.MtimeNs != after.MtimeNs
            || before.CtimeNs != after.CtimeNs || before.Mode != after.Mode,
        _ => before.Size != after.Size || before.MtimeNs != after.MtimeNs || before.CtimeNs != after.CtimeNs || before.Mode != after.Mode,
    };
}
