using System.Globalization;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The argv that lists a workspace: a fixed Python script and the most entries to look at. Run in the workspace's machine as
/// the sandbox user, like the usage walk (<see cref="UsageArgv"/>): the service never opens a workspace file itself, and
/// nothing a request carries reaches the script.
/// <para>
/// The walk is <see cref="UsageArgv"/>'s isolated dirfd walk (<c>os.scandir</c> on descriptors opened relative to their parent
/// with <c>O_RDONLY | O_DIRECTORY | O_NOFOLLOW</c>, <c>-I -S</c>: nothing the agent planted runs, and a link is never followed,
/// however it points). Unlike the usage walk, every error fails the whole manifest: a folder that cannot be opened or read, an
/// entry that vanishes mid-listing, an unreadable link target - any of them exits non-zero, because a partial listing presented
/// as whole would diff against the wrong "before". A folder with one of the eight fixed ignored names
/// (<see cref="IgnoredNames"/>) is listed once as <c>untracked</c> and not descended.
/// </para>
/// <para>
/// Each entry is seven NUL-separated fields - type, size, mtime in ns, ctime in ns, mode in octal, path, link target - so no
/// field's content can be mistaken for another's. It stops at the entry after the cap, says so with <see cref="CutMarker"/>,
/// and still exits 0: over the cap is a complete "too many" answer, not a failure.
/// </para>
/// </summary>
static partial class ManifestArgv
{
    /// <summary>The eight folder names pruned from every manifest, fixed text: a dependency cache or internal worktree dir says nothing about the turn.</summary>
    public static readonly IReadOnlyList<string> IgnoredNames = ["node_modules", ".git", ".venv", "__pycache__", ".cache", ".npm", ".nuget", ".meshstead"];

    /// <summary>
    /// <c>sys.argv[1]</c> is the most entries to list. Emits one record per entry, then, past the cap, <see cref="CutMarker"/>.
    /// Any <c>OSError</c> - the root, an entry's <c>lstat</c>, a folder's open, a <c>scandir</c>, a <c>readlink</c> - exits 3:
    /// the manifest is not presented partially. The stack is one descriptor and one iterator per level, so depth is bounded by
    /// the descriptor table, not Python's recursion limit. Sizes and times are <c>stat</c>'s own (ns since the epoch; the size
    /// of anything but a regular file is the kernel's and is not used); the mode is the permission bits in octal.
    /// </summary>
    public const string Script = """
        import os, stat, sys
        cap = int(sys.argv[1])
        prune = frozenset(["node_modules", ".git", ".venv", "__pycache__", ".cache", ".npm", ".nuget", ".meshstead"])
        flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
        out = sys.stdout.buffer
        seen = 0
        cut = 0

        def emit(t, st, path, target=""):
            out.write((t + "\0" + str(st.st_size) + "\0" + str(st.st_mtime_ns) + "\0" + str(st.st_ctime_ns) + "\0"
                + format(stat.S_IMODE(st.st_mode), "o") + "\0" + path + "\0" + target + "\0").encode())

        try:
            root = os.open(".", flags)
            stack = [(root, "", os.scandir(root))]
            while stack and not cut:
                fd, prefix, it = stack[-1]
                try:
                    entry = next(it)
                except StopIteration:
                    it.close()
                    os.close(fd)
                    stack.pop()
                    continue
                seen += 1
                if seen > cap:
                    cut = 1
                    break
                path = prefix + entry.name
                st = entry.stat(follow_symlinks=False)
                if stat.S_ISLNK(st.st_mode):
                    emit("l", st, path, os.readlink(path, dir_fd=fd))
                elif stat.S_ISDIR(st.st_mode):
                    if entry.name in prune:
                        emit("u", st, path)
                        continue
                    emit("d", st, path)
                    child = os.open(entry.name, flags, dir_fd=fd)
                    stack.append((child, path + "/", os.scandir(child)))
                elif stat.S_ISREG(st.st_mode):
                    emit("f", st, path)
                else:
                    emit("o", st, path)
        except OSError:
            sys.exit(3)
        if cut:
            out.write(b"\n.meshstead-manifest-cut.\n")
        out.flush()
        """;

    /// <summary>What the script writes after the records when the workspace holds more than the cap.</summary>
    public const string CutMarker = "\n.meshstead-manifest-cut.\n";

    /// <param name="maxEntries">The most entries to list; at most <see cref="SandboxLimits.MaxManifestEntries"/> in the service.</param>
    public static IReadOnlyList<string> For(int maxEntries = SandboxLimits.MaxManifestEntries)
    {
        if (maxEntries < 1) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        return ["/usr/bin/python3", "-I", "-S", "-c", Script, maxEntries.ToString(CultureInfo.InvariantCulture)];
    }

    /// <summary>
    /// The manifest a finished run printed, or null for anything else (stopped, a non-zero exit, a malformed record). A cut
    /// output - the workspace's listing ran past the byte cap - is a complete "too many" answer, not a partial tree. Entries
    /// are sorted by path (ordinal).
    /// </summary>
    public static WorkspaceManifest? Read(RunResult result)
    {
        if (result is not { End: RunEnd.Exited, ExitCode: 0 }) return null;
        if (result.OutputCut) return new WorkspaceManifest([], TooMany: true);
        var stdout = result.Stdout;
        var cut = stdout.EndsWith(CutMarker, StringComparison.Ordinal);
        if (cut) stdout = stdout[..^CutMarker.Length];
        var fields = stdout.Split('\0');
        if (fields.Length < 1 || fields[^1] != "" || (fields.Length - 1) % 7 != 0) return null;
        var entries = new List<ManifestEntry>((fields.Length - 1) / 7);
        for (var i = 0; i + 6 < fields.Length - 1; i += 7)
        {
            var type = fields[i] switch
            {
                "f" => ManifestKinds.File,
                "d" => ManifestKinds.Dir,
                "l" => ManifestKinds.Link,
                "o" => ManifestKinds.Other,
                "u" => ManifestKinds.Untracked,
                _ => (string?)null,
            };
            if (type is null || !long.TryParse(fields[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                // Times may be negative: a file's mtime can precede the epoch (touch -d @-1). Sizes may not.
                || !long.TryParse(fields[i + 2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var mtime)
                || !long.TryParse(fields[i + 3], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ctime)
                || !TryMode(fields[i + 4], out var mode)
                || fields[i + 5].Length == 0 || fields[i + 5][0] == '/')
                return null;
            var target = fields[i + 6];
            entries.Add(new ManifestEntry(type, type is ManifestKinds.File or ManifestKinds.Other ? size : null,
                mtime, ctime, mode, fields[i + 5], type == ManifestKinds.Link ? target : null));
        }
        entries.Sort((x, y) => string.CompareOrdinal(x.Path, y.Path));
        // Over the cap the answer is "too many": the partial listing is never presented as the tree.
        return new WorkspaceManifest(cut ? [] : entries, cut);
    }

    private static bool TryMode(string text, out uint mode)
    {
        mode = 0;
        if (text.Length is < 1 or > 4) return false;
        foreach (var c in text)
        {
            if (c is < '0' or > '7') return false;
            mode = mode * 8 + (uint)(c - '0');
        }
        return true;
    }
}
