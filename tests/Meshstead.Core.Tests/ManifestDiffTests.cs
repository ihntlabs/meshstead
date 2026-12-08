using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>
/// <see cref="ManifestDiff.Between"/>: what a turn did to its workspace, as the manifest before its first change against the one
/// after its last. A rename is a delete plus an add; a directory is reported only when added or deleted, never for its own times;
/// pruned (untracked) folders never diff; the result is ordinal-path-sorted, capped at 200 per kind with true totals.
/// </summary>
public class ManifestDiffTests
{
    private static ManifestEntry File(string path, long size = 10, long mtime = 1_000, long ctime = 2_000, uint mode = 420) =>
        new(ManifestKinds.File, size, mtime, ctime, mode, path, null);

    private static ManifestEntry Dir(string path, long mtime = 1_000, long ctime = 2_000, uint mode = 493) =>
        new(ManifestKinds.Dir, null, mtime, ctime, mode, path, null);

    private static ManifestEntry Link(string path, string target, long mtime = 1_000, long ctime = 2_000, uint mode = 511) =>
        new(ManifestKinds.Link, null, mtime, ctime, mode, path, target);

    private static ManifestEntry Other(string path, long size = 0, long mtime = 1_000, long ctime = 2_000, uint mode = 420) =>
        new(ManifestKinds.Other, size, mtime, ctime, mode, path, null);

    private static ManifestEntry Untracked(string path) =>
        new(ManifestKinds.Untracked, null, 0, 0, 0, path, null);

    private static WorkspaceManifest Of(params ManifestEntry[] entries) => new(entries, TooMany: false);

    [Fact]
    public void an_added_file_is_an_add_with_its_size()
    {
        var changes = ManifestDiff.Between(Of(), Of(File("a.txt", size: 42)));
        changes.Added.ShouldBe([new TurnChange("a.txt", 42, ManifestChangeKind.Added)]);
        changes.Modified.ShouldBeEmpty();
        changes.Deleted.ShouldBeEmpty();
        changes.AddedTotal.ShouldBe(1);
        changes.Total.ShouldBe(1);
    }

    [Fact]
    public void a_deleted_file_is_a_delete_with_the_size_it_had()
    {
        var changes = ManifestDiff.Between(Of(File("a.txt", size: 42)), Of());
        changes.Deleted.ShouldBe([new TurnChange("a.txt", 42, ManifestChangeKind.Deleted)]);
        changes.Added.ShouldBeEmpty();
        changes.Modified.ShouldBeEmpty();
        changes.DeletedTotal.ShouldBe(1);
        changes.Total.ShouldBe(1);
    }

    [Theory]
    [InlineData(43, 1_000, 2_000, 420)]   // size
    [InlineData(10, 9_999, 2_000, 420)]  // mtime
    [InlineData(10, 1_000, 3_000, 420)]  // ctime: no command can set it back
    [InlineData(10, 1_000, 2_000, 384)]  // mode
    public void a_file_is_modified_when_any_of_its_metadata_moves(long size, long mtime, long ctime, uint mode)
    {
        var before = Of(File("a.txt"));
        var after = Of(File("a.txt", size, mtime, ctime, mode));
        ManifestDiff.Between(before, after).Modified.ShouldBe([new TurnChange("a.txt", size, ManifestChangeKind.Modified)]);
    }

    [Fact]
    public void an_unchanged_file_is_not_listed()
    {
        var manifest = Of(File("a.txt"), Dir("sub"), Link("ln", "a.txt"));
        ManifestDiff.Between(manifest, manifest).Total.ShouldBe(0);
    }

    [Fact]
    public void a_rename_is_a_delete_plus_an_add()
    {
        var changes = ManifestDiff.Between(Of(File("old.txt", size: 7)), Of(File("new.txt", size: 7)));
        changes.Deleted.ShouldBe([new TurnChange("old.txt", 7, ManifestChangeKind.Deleted)]);
        changes.Added.ShouldBe([new TurnChange("new.txt", 7, ManifestChangeKind.Added)]);
        changes.Modified.ShouldBeEmpty();
    }

    [Fact]
    public void a_link_is_modified_when_its_target_or_mode_moves()
    {
        ManifestDiff.Between(Of(Link("ln", "a")), Of(Link("ln", "b")))
            .Modified.ShouldBe([new TurnChange("ln", null, ManifestChangeKind.Modified)]);
        ManifestDiff.Between(Of(Link("ln", "a", mode: 511)), Of(Link("ln", "a", mode: 448)))
            .Modified.ShouldBe([new TurnChange("ln", null, ManifestChangeKind.Modified)]);
    }

    [Fact]
    public void a_directory_is_only_added_or_deleted_never_modified_for_its_own_times()
    {
        ManifestDiff.Between(Of(), Of(Dir("sub", mtime: 5, ctime: 6)))
            .Added.ShouldBe([new TurnChange("sub", null, ManifestChangeKind.Added)]);
        ManifestDiff.Between(Of(Dir("sub")), Of())
            .Deleted.ShouldBe([new TurnChange("sub", null, ManifestChangeKind.Deleted)]);
        // Its mtime, ctime and mode moving is not a change: files inside it are listed on their own.
        ManifestDiff.Between(Of(Dir("sub", mtime: 1, ctime: 1, mode: 448)), Of(Dir("sub", mtime: 9, ctime: 9, mode: 493)))
            .Total.ShouldBe(0);
    }

    [Fact]
    public void pruned_untracked_folders_never_diff_not_even_their_add_or_remove()
    {
        var before = Of(File("a.txt"), Untracked("node_modules"));
        var after = Of(File("a.txt"), Untracked(".git"), Dir("src"));
        var changes = ManifestDiff.Between(before, after);
        changes.Added.ShouldBe([new TurnChange("src", null, ManifestChangeKind.Added)]);
        changes.Deleted.ShouldBeEmpty();
        changes.Modified.ShouldBeEmpty();
        // And a folder pruned on both sides is no change at all: its contents are never listed, so they cannot diff.
        ManifestDiff.Between(Of(Untracked("node_modules")), Of(Untracked("node_modules"))).Total.ShouldBe(0);
    }

    [Fact]
    public void the_lists_are_ordinal_path_sorted()
    {
        var before = Of(File("keep.txt"), File("gone-b.txt"), File("gone-a.txt"));
        var after = Of(File("keep.txt"), File("B.txt"), File("a.txt"), File("a/b.txt"));
        var changes = ManifestDiff.Between(before, after);
        changes.Added.Select(c => c.Path).ShouldBe(["B.txt", "a.txt", "a/b.txt"]);
        changes.Deleted.Select(c => c.Path).ShouldBe(["gone-a.txt", "gone-b.txt"]);
    }

    [Fact]
    public void each_kind_is_capped_at_200_with_true_totals()
    {
        var before = Of([.. Enumerable.Range(0, 250).Select(i => File($"gone{i:D4}.txt"))]);
        var after = Of([.. Enumerable.Range(0, 250).Select(i => File($"new{i:D4}.txt"))]);
        var changes = ManifestDiff.Between(before, after);
        changes.Added.Count.ShouldBe(200);
        changes.Added.Select(c => c.Path).First().ShouldBe("new0000.txt");
        changes.Added.Select(c => c.Path).Last().ShouldBe("new0199.txt");
        changes.Deleted.Count.ShouldBe(200);
        changes.AddedTotal.ShouldBe(250);
        changes.DeletedTotal.ShouldBe(250);
        changes.Total.ShouldBe(500);
    }

    [Fact]
    public void a_modified_entry_reports_the_size_it_has_afterwards()
    {
        var changes = ManifestDiff.Between(Of(File("a.txt", size: 10)), Of(File("a.txt", size: 20, mtime: 9)));
        changes.Modified.ShouldBe([new TurnChange("a.txt", 20, ManifestChangeKind.Modified)]);
    }

    [Fact]
    public void too_many_is_never_diffed()
    {
        var over = new WorkspaceManifest([], TooMany: true);
        Should.Throw<ArgumentException>(() => ManifestDiff.Between(over, Of(File("a.txt"))));
        Should.Throw<ArgumentException>(() => ManifestDiff.Between(Of(File("a.txt")), over));
    }

    [Fact]
    public void other_entries_diff_on_their_metadata()
    {
        var changes = ManifestDiff.Between(Of(Other("fifo", size: 0)), Of(Other("fifo", size: 3)));
        changes.Modified.ShouldBe([new TurnChange("fifo", 3, ManifestChangeKind.Modified)]);
    }

    [Theory]
    [InlineData("dir", "file")]   // an empty folder swapped for a file of the same path
    [InlineData("file", "dir")]
    [InlineData("link", "file")]
    [InlineData("file", "link")]
    public void an_entry_replaced_by_another_kind_is_a_delete_plus_an_add(string before, string after)
    {
        var beforeEntry = before switch
        {
            "dir" => Dir("src"),
            "file" => File("src", size: 5),
            _ => Link("src", "target"),
        };
        var afterEntry = after switch
        {
            "dir" => Dir("src"),
            "file" => File("src", size: 5),
            _ => Link("src", "target"),
        };
        var changes = ManifestDiff.Between(Of(beforeEntry), Of(afterEntry));
        changes.Modified.ShouldBeEmpty();
        changes.Deleted.ShouldBe([new TurnChange("src", beforeEntry.Size, ManifestChangeKind.Deleted)]);
        changes.Added.ShouldBe([new TurnChange("src", afterEntry.Size, ManifestChangeKind.Added)]);
        changes.Total.ShouldBe(2);
    }

    [Fact]
    public void an_empty_directory_swapped_for_a_file_is_not_unchanged()
    {
        // The review's case: an empty folder has no contents to list, so only its own entry speaks.
        var changes = ManifestDiff.Between(Of(Dir("src")), Of(File("src", size: 10)));
        changes.Deleted.ShouldBe([new TurnChange("src", null, ManifestChangeKind.Deleted)]);
        changes.Added.ShouldBe([new TurnChange("src", 10, ManifestChangeKind.Added)]);
        changes.Total.ShouldBe(2);
        // And the reverse.
        ManifestDiff.Between(Of(File("src", size: 10)), Of(Dir("src"))).Total.ShouldBe(2);
    }

    [Fact]
    public void dotfile_and_dot_directory_paths_are_excluded_from_diffs_and_filtered_views()
    {
        var before = Of(File("notes.md", size: 5), File(".config/chromium-headless/lock", size: 1));
        var after = Of(
            File("notes.md", size: 5),
            File("src/app.ts", size: 42),
            File(".config/chromium-headless/lock", size: 2),
            File(".playwright-mcp/console-1.log", size: 100),
            File("sub/.DS_Store", size: 64));

        var changes = ManifestDiff.Between(before, after);
        changes.Added.ShouldBe([new TurnChange("src/app.ts", 42, ManifestChangeKind.Added)]);
        changes.Modified.ShouldBeEmpty();
        changes.Deleted.ShouldBeEmpty();
        changes.Total.ShouldBe(1);

        // Dotfile-only changes yield an empty diff.
        var dotOnly = ManifestDiff.Between(
            Of(),
            Of(File(".config/chromium-headless/cache", size: 10), File(".playwright-mcp/console.log", size: 20)));
        dotOnly.Total.ShouldBe(0);

        // FilterDotPaths strips dot paths from pre-existing persisted TurnChanges and adjusts totals.
        var raw = new TurnChanges(
            [new TurnChange(".playwright-mcp/console.log", 20, ManifestChangeKind.Added), new TurnChange("readme.md", 10, ManifestChangeKind.Added)],
            [new TurnChange(".config/state.json", 5, ManifestChangeKind.Modified)],
            [new TurnChange("sub/.env", 3, ManifestChangeKind.Deleted)],
            2, 1, 1);
        var filtered = ManifestDiff.FilterDotPaths(raw);
        filtered.Added.ShouldBe([new TurnChange("readme.md", 10, ManifestChangeKind.Added)]);
        filtered.Modified.ShouldBeEmpty();
        filtered.Deleted.ShouldBeEmpty();
        filtered.Total.ShouldBe(1);
    }
}
