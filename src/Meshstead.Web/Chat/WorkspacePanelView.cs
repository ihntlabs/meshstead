using Meshstead.Tools;

namespace Meshstead.Web.Chat;

/// <summary>One workspace a chat's turns touched, as the panel's list shows it: an opaque reference (the turn's id, no workspace key), a label, the agent, when last used.</summary>
/// <param name="Group">The workspace's stable group (<see cref="WorkspaceGroup"/>), the same the checkpoints list carries; <paramref name="Ref"/> stays the per-turn reference file reads use.</param>
public sealed record ThreadWorkspaceView(string Ref, string Label, string Agent, DateTimeOffset LastUsedAt, string Group = "");

/// <summary>One entry of a folder listing: its name, its kind ("file", "dir", "link", anything else as the sandbox named it), its size, and whether the thread's latest measured turn changed it.</summary>
public sealed record WorkspaceFileEntry(string Name, string Kind, long Size, bool Changed);

/// <summary>One folder of a workspace, as the panel shows it: the sandbox's entries with the changed marks merged on, whether the sandbox cut the listing, and whether the latest turn's diff was itself over the per-kind cap.</summary>
/// <param name="ChangesTruncated">
/// True when the latest measured turn's diff kept fewer paths than it changed (<see cref="ManifestDiff.MaxPerKind"/> per
/// kind, the totals true past it): the marks are then incomplete - an unmarked entry is not "unchanged", only not among the
/// retained paths - and the panel says so, for an uncertainty warning, rather than presenting the folder as definitively
/// read. False when the diff is complete, and <see cref="WorkspaceFileEntry.Changed"/> there means exactly what it says.
/// </param>
public sealed record WorkspaceFolderView(IReadOnlyList<WorkspaceFileEntry> Entries, bool Cut, bool ChangesTruncated)
{
    /// <summary>
    /// The folder as the sandbox listed it, each entry marked from <paramref name="latest"/>, the diff of the workspace's
    /// latest measured turn in this thread (workspace-relative). A folder is marked when it or anything under it changed; an
    /// entry of any other kind only when its own path is in the diff. Nothing is marked for a workspace no turn measured.
    /// </summary>
    public static WorkspaceFolderView For(WorkspacePanelAccess.PanelFolder folder, TurnChanges? latest)
    {
        var changed = latest is { } diff
            ? diff.Added.Concat(diff.Modified).Concat(diff.Deleted).Select(c => c.Path).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var truncated = latest is { } over && (over.Added.Count < over.AddedTotal || over.Modified.Count < over.ModifiedTotal
            || over.Deleted.Count < over.DeletedTotal);
        var prefix = folder.Path == "." ? "" : folder.Path + "/";
        var entries = folder.Listing.Entries.Select(e =>
        {
            var full = prefix + e.Name;
            var isChanged = changed.Contains(full)
                || (e.Kind == "dir" && changed.Any(c => c.StartsWith(full + "/", StringComparison.Ordinal)));
            return new WorkspaceFileEntry(e.Name, e.Kind, e.Size, isChanged);
        }).ToList();
        return new WorkspaceFolderView(entries, folder.Listing.Cut, truncated);
    }
}
