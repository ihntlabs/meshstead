using System.Diagnostics;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// <see cref="ManifestArgv"/> without an engine: its output is read strictly, and its script, run here by the host's python3
/// against a folder of the test's own, lists every entry with its metadata, prunes the seven fixed names as one untracked entry
/// each, never follows a link, fails closed on a folder it cannot read (unlike <see cref="UsageArgv"/>'s skip-on-error), and
/// stops at the entry after the cap saying so.
/// </summary>
public sealed class ManifestArgvTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("manifest-argv-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static RunResult Ran(string stdout, int exit = 0, RunEnd end = RunEnd.Exited, bool cut = false) => new(exit, stdout, "", end, cut);

    private static string Entry(string type, long size, long mtime, long ctime, string mode, string path, string target = "") =>
        $"{type}\0{size}\0{mtime}\0{ctime}\0{mode}\0{path}\0{target}\0";

    [Fact]
    public void the_argv_is_the_fixed_script_and_the_cap()
    {
        ManifestArgv.For().ShouldBe(["/usr/bin/python3", "-I", "-S", "-c", ManifestArgv.Script, "10000"]);
        ManifestArgv.For(31).Last().ShouldBe("31");
        Should.Throw<ArgumentOutOfRangeException>(() => ManifestArgv.For(0));
    }

    [Fact]
    public void an_output_is_read_into_sorted_entries()
    {
        var stdout = Entry("d", 6, 300, 400, "755", "sub") + Entry("f", 10, 100, 200, "644", "b.txt") + Entry("f", 4, 100, 200, "644", "a.txt")
            + Entry("l", 5, 100, 200, "777", "link", "a.txt") + Entry("o", 0, 100, 200, "644", "fifo") + Entry("u", 6, 0, 0, "755", "node_modules");
        var manifest = ManifestArgv.Read(Ran(stdout)).ShouldNotBeNull();
        manifest.TooMany.ShouldBeFalse();
        manifest.Entries.ShouldBe([
            new ManifestEntry("file", 4, 100, 200, 420, "a.txt", null),
            new ManifestEntry("file", 10, 100, 200, 420, "b.txt", null),
            new ManifestEntry("other", 0, 100, 200, 420, "fifo", null),
            new ManifestEntry("link", null, 100, 200, 511, "link", "a.txt"),
            new ManifestEntry("untracked", null, 0, 0, 493, "node_modules", null),
            new ManifestEntry("dir", null, 300, 400, 493, "sub", null),
        ]);
    }

    [Theory]
    // A record missing, cut short, or with no trailing NUL.
    [InlineData("f\0100\01000\02000\0644\0a.txt\0")]
    [InlineData("f\0100\01000\02000\0644\0a.txt\0\0x")]
    [InlineData("f\0100\01000\02000\0644\0a.txt")]
    // A type that is not one of the five.
    [InlineData("x\0100\01000\02000\0644\0a.txt\0\0")]
    // Sizes and times that are not numbers.
    [InlineData("f\0big\01000\02000\0644\0a.txt\0\0")]
    [InlineData("f\0100\0soon\02000\0644\0a.txt\0\0")]
    [InlineData("f\0100\01000\02000\06a44\0a.txt\0\0")]
    // A mode that is not octal, and a path that is empty or absolute.
    [InlineData("f\0100\01000\02000\0888\0a.txt\0\0")]
    [InlineData("f\0100\01000\02000\0644\0\0")]
    [InlineData("f\0100\01000\02000\0644\0/etc/passwd\0\0")]
    // A negative size is never a file's; negative times are fine (below).
    [InlineData("f\0-1\01000\02000\0644\0a.txt\0\0")]
    public void anything_else_is_not_a_manifest(string stdout) => ManifestArgv.Read(Ran(stdout)).ShouldBeNull();

    [Fact]
    public void a_time_before_the_epoch_is_read()
    {
        // touch -d @-1 sets a file's mtime before 1970: the ns-since-epoch is negative, and it is a real time.
        var manifest = ManifestArgv.Read(Ran(Entry("f", 3, -1, -2, "644", "a.txt"))).ShouldNotBeNull();
        manifest.Entries.ShouldBe([new ManifestEntry("file", 3, -1, -2, 420, "a.txt", null)]);
    }

    [Fact]
    public void a_run_that_did_not_end_cleanly_or_was_cut_has_no_manifest()
    {
        var good = Entry("f", 10, 100, 200, "644", "a.txt");
        ManifestArgv.Read(Ran(good, exit: 3)).ShouldBeNull();
        ManifestArgv.Read(Ran(good, exit: 1)).ShouldBeNull();
        ManifestArgv.Read(Ran(good, end: RunEnd.TimedOut)).ShouldBeNull();
        // A cut output is a workspace over the byte cap: "too many", never a partial tree.
        ManifestArgv.Read(Ran(good, cut: true)).ShouldBe(new WorkspaceManifest([], TooMany: true));
        ManifestArgv.Read(Ran(good)).ShouldNotBeNull();   // control
    }

    [Fact]
    public void the_cut_marker_reads_as_too_many()
    {
        var stdout = Entry("f", 10, 100, 200, "644", "a.txt") + ManifestArgv.CutMarker;
        var manifest = ManifestArgv.Read(Ran(stdout)).ShouldNotBeNull();
        manifest.TooMany.ShouldBeTrue();
        manifest.Entries.ShouldBeEmpty();
        // An entry whose target merely looks like the marker is not one: it sits inside the records, before the final NUL.
        var named = ManifestArgv.Read(Ran(Entry("l", 1, 1, 1, "777", "odd", ".meshstead-manifest-cut.")));
        named.ShouldNotBeNull();
        named.Entries.ShouldHaveSingleItem().LinkTarget.ShouldBe(".meshstead-manifest-cut.");
    }

    [Fact]
    public async Task the_script_lists_every_entry_with_its_metadata()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "one");
        await File.WriteAllTextAsync(Path.Combine(_root, "sub", "b.txt"), "two!");
        Directory.CreateSymbolicLink(Path.Combine(_root, "link"), "a.txt");

        // The mtime put back to an old time: both times are present, and the ctime is not the mtime.
        File.SetLastWriteTimeUtc(Path.Combine(_root, "a.txt"), DateTimeOffset.UnixEpoch.AddDays(100).UtcDateTime);

        var manifest = ManifestArgv.Read(Ran(await RunScriptAsync(ManifestArgv.Script, 1000))).ShouldNotBeNull();
        manifest.TooMany.ShouldBeFalse();
        var byPath = manifest.Entries.ToDictionary(e => e.Path);
        byPath.Keys.ShouldBe(["a.txt", "link", "sub", "sub/b.txt"], ignoreOrder: false);
        byPath["a.txt"].ShouldBe(new ManifestEntry("file", 3, byPath["a.txt"].MtimeNs, byPath["a.txt"].CtimeNs, byPath["a.txt"].Mode, "a.txt", null));
        byPath["a.txt"].MtimeNs.ShouldBeLessThan(byPath["a.txt"].CtimeNs);
        byPath["sub"].Type.ShouldBe("dir");
        byPath["sub"].Size.ShouldBeNull();
        byPath["sub/b.txt"].Size.ShouldBe(4);
        byPath["link"].ShouldBe(new ManifestEntry("link", null, byPath["link"].MtimeNs, byPath["link"].CtimeNs, 511, "link", "a.txt"));
        byPath.Values.ShouldAllBe(e => e.Mode > 0 && e.CtimeNs > 0);
    }

    [Fact]
    public async Task the_script_prunes_the_seven_ignored_names_as_one_untracked_entry_each()
    {
        string[] ignored = ["node_modules", ".git", ".venv", "__pycache__", ".cache", ".npm", ".nuget"];
        foreach (var name in ignored)
        {
            Directory.CreateDirectory(Path.Combine(_root, name, "deep"));
            await File.WriteAllTextAsync(Path.Combine(_root, name, "deep", "x.txt"), "x");
        }
        Directory.CreateDirectory(Path.Combine(_root, "keep"));
        await File.WriteAllTextAsync(Path.Combine(_root, "keep", "y.txt"), "y");
        await File.WriteAllTextAsync(Path.Combine(_root, "package.json"), "{}");
        // A file with an ignored name is not pruned; only a folder is.
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        await File.WriteAllTextAsync(Path.Combine(_root, "src", "node_modules"), "a file, not a folder");

        var manifest = ManifestArgv.Read(Ran(await RunScriptAsync(ManifestArgv.Script, 1000))).ShouldNotBeNull();

        manifest.Entries.Where(e => e.Type == "untracked").Select(e => e.Path).ShouldBe(
            [".cache", ".git", ".npm", ".nuget", ".venv", "__pycache__", "node_modules"]);
        // Nothing under a pruned folder is listed.
        manifest.Entries.ShouldAllBe(e => !e.Path.Contains('/') || e.Path.StartsWith("keep/", StringComparison.Ordinal) || e.Path.StartsWith("src/", StringComparison.Ordinal));
        manifest.Entries.ShouldContain(e => e.Type == "file" && e.Path == "keep/y.txt");
        manifest.Entries.ShouldContain(e => e.Type == "file" && e.Path == "src/node_modules");
        manifest.Entries.ShouldContain(e => e.Type == "file" && e.Path == "package.json");
    }

    [Fact]
    public async Task the_script_never_follows_a_link()
    {
        Directory.CreateDirectory(Path.Combine(_root, "real"));
        await File.WriteAllTextAsync(Path.Combine(_root, "real", "inner.txt"), "in");
        Directory.CreateSymbolicLink(Path.Combine(_root, "linkdir"), "real");
        Directory.CreateSymbolicLink(Path.Combine(_root, "dangling"), "gone");
        Directory.CreateSymbolicLink(Path.Combine(_root, "loop"), ".");

        var manifest = ManifestArgv.Read(Ran(await RunScriptAsync(ManifestArgv.Script, 1000))).ShouldNotBeNull();

        var byPath = manifest.Entries.ToDictionary(e => e.Path);
        byPath["linkdir"].ShouldBe(new ManifestEntry("link", null, byPath["linkdir"].MtimeNs, byPath["linkdir"].CtimeNs, 511, "linkdir", "real"));
        byPath["dangling"].LinkTarget.ShouldBe("gone");
        byPath["loop"].LinkTarget.ShouldBe(".");
        // Nothing is listed through a link, however it points.
        manifest.Entries.ShouldAllBe(e => !e.Path.StartsWith("linkdir/", StringComparison.Ordinal) && !e.Path.StartsWith("loop/", StringComparison.Ordinal));
        byPath.ShouldContainKey("real/inner.txt");
    }

    [Fact]
    public async Task the_script_reports_times_before_the_epoch()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "old.txt"), "x");
        // touch -d @-1 a.txt: a second before the epoch.
        File.SetLastWriteTimeUtc(Path.Combine(_root, "old.txt"), DateTimeOffset.UnixEpoch.AddSeconds(-1).UtcDateTime);

        var manifest = ManifestArgv.Read(Ran(await RunScriptAsync(ManifestArgv.Script, 1000))).ShouldNotBeNull();

        var entry = manifest.Entries.ShouldHaveSingleItem();
        entry.MtimeNs.ShouldBeLessThan(0);
    }

    [Fact]
    public async Task a_folder_it_cannot_read_invalidates_the_manifest()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix modes and symlinks: this script's rows run on the Linux test host.");
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(_root, "locked"));
        await File.WriteAllTextAsync(Path.Combine(_root, "locked", "f.txt"), "f");
        await File.WriteAllTextAsync(Path.Combine(_root, "open.txt"), "o");
        File.SetUnixFileMode(Path.Combine(_root, "locked"), UnixFileMode.None);
        try
        {
            Assert.SkipWhen(Environment.IsPrivilegedProcess, "A privileged process can open any folder.");
            var (stdout, exit) = await RunScriptAsync(ManifestArgv.Script, 1000, expectExit: null);
            exit.ShouldNotBe(0);
            // Fail closed, not skip-on-error: the sibling it could read is not presented as the whole tree.
            ManifestArgv.Read(Ran(stdout, exit: exit)).ShouldBeNull();
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(_root, "locked"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Control: readable again, the folder's file is listed.
        var manifest = ManifestArgv.Read(Ran(await RunScriptAsync(ManifestArgv.Script, 1000))).ShouldNotBeNull();
        manifest.Entries.ShouldContain(e => e.Type == "file" && e.Path == "locked/f.txt");
    }

    [Fact]
    public async Task the_entry_after_the_cap_is_cut()
    {
        for (var i = 0; i < 12; i++) await File.WriteAllTextAsync(Path.Combine(_root, $"f{i:D2}.txt"), "x");

        // cap 10: the 11th entry is where it stops, and the answer is "too many" - never a partial tree.
        var (cutStdout, cutExit) = await RunScriptAsync(ManifestArgv.Script, 10, expectExit: 0);
        cutExit.ShouldBe(0);
        var cut = ManifestArgv.Read(Ran(cutStdout)).ShouldNotBeNull();
        cut.TooMany.ShouldBeTrue();
        cut.Entries.ShouldBeEmpty();
        // The script did stop at the cap: ten records, then the marker.
        var fields = cutStdout[..^ManifestArgv.CutMarker.Length].Split('\0');
        (fields.Length - 1).ShouldBe(10 * 7);

        // At the cap it is complete.
        var (wholeStdout, wholeExit) = await RunScriptAsync(ManifestArgv.Script, 12, expectExit: 0);
        wholeExit.ShouldBe(0);
        var whole = ManifestArgv.Read(Ran(wholeStdout)).ShouldNotBeNull();
        whole.TooMany.ShouldBeFalse();
        whole.Entries.Count.ShouldBe(12);
    }

    [Fact]
    public async Task the_10001st_entry_is_cut_at_the_default_cap()
    {
        for (var i = 0; i < 10_001; i++) File.WriteAllText(Path.Combine(_root, $"f{i:D8}.txt"), "");

        var (stdout, exit) = await RunScriptAsync(ManifestArgv.Script, SandboxLimits.MaxManifestEntries, expectExit: 0);
        exit.ShouldBe(0);
        var manifest = ManifestArgv.Read(Ran(stdout)).ShouldNotBeNull();
        manifest.TooMany.ShouldBeTrue();
        manifest.Entries.ShouldBeEmpty();
        // It stopped at the cap: 10,000 records, then the marker.
        var fields = stdout[..^ManifestArgv.CutMarker.Length].Split('\0');
        (fields.Length - 1).ShouldBe(SandboxLimits.MaxManifestEntries * 7);
    }

    private async Task<string> RunScriptAsync(string script, int cap) =>
        (await RunScriptAsync(script, cap, expectExit: 0)).Stdout;

    /// <summary>Runs the script against the test's own folder, returning its stdout and exit code. <paramref name="expectExit"/>: assert this code, or null to return whatever it was.</summary>
    private async Task<(string Stdout, int Exit)> RunScriptAsync(string script, int cap, int? expectExit)
    {
        // The script's root is /workspace; here it is the test's own folder.
        const string root = "\"/workspace\"";
        script.ShouldContain(root);
        using var python = Process.Start(new ProcessStartInfo("python3")
        {
            ArgumentList = { "-I", "-S", "-c", script.Replace(root, $"\"{_root}\""), cap.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stdout = await python.StandardOutput.ReadToEndAsync();
        var stderr = await python.StandardError.ReadToEndAsync();
        await python.WaitForExitAsync();
        if (expectExit is { } code) python.ExitCode.ShouldBe(code, stderr);
        return (stdout, python.ExitCode);
    }
}
