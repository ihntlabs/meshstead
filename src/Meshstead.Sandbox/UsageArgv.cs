using System.Globalization;
using System.Text.RegularExpressions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The argv that measures a workspace: a fixed Python script, then the most entries to look at. Run in the workspace's
/// container as the sandbox user, like every file operation: the sandbox service never opens a workspace file itself, and
/// nothing a request carries reaches the script.
/// <para>
/// The script walks from <c>/workspace</c> with <c>os.scandir</c> on directory descriptors, each opened relative to its
/// parent with <c>O_RDONLY | O_DIRECTORY | O_NOFOLLOW</c>. That open is the only thing that decides whether to descend: an
/// entry that is not a regular file by <c>lstat</c> (<c>is_file(follow_symlinks=False)</c>, which is what is counted) is
/// opened that way, and a link (<c>ENOTDIR</c> or <c>ELOOP</c>: the kernel answers <c>ENOTDIR</c> for <c>O_DIRECTORY | O_NOFOLLOW</c> on a
/// link), a FIFO, a socket or a device (<c>ENOTDIR</c>) is refused by the open itself,
/// before anything is read or waited for. So a link is never followed, whether it was a link when scandir listed it or was
/// swapped in after, and it can neither lead the walk out of the workspace nor be counted twice. A folder it cannot open
/// or read is skipped. It stops at the entry after the cap and says so. <c>-I -S</c> as <see cref="ExportArgv"/> has it:
/// nothing the agent planted in the workspace runs.
/// </para>
/// </summary>
static partial class UsageArgv
{
    /// <summary>
    /// <c>sys.argv[1]</c> is the most entries (files, folders, links, anything) to look at. Prints <c>files bytes cut</c> on one
    /// line, <c>cut</c> being 1 when there were more entries than that. The byte total never passes 10**18 - 1, so the line
    /// always fits <see cref="Read"/> (sparse files can be far larger than the disk). The stack of open folders is one
    /// descriptor and one iterator per level, so no depth hits the recursion limit; a tree too deep for the descriptors is
    /// cut, not fatal.
    /// </summary>
    public const string Script = """
        import os, sys
        cap = int(sys.argv[1])
        flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
        files = size = seen = 0
        cut = 0
        try:
            root = os.open("/workspace", flags)
            stack = [(root, os.scandir(root))]
        except OSError:
            stack = []
        while stack and not cut:
            fd, it = stack[-1]
            try:
                entry = next(it)
            except StopIteration:
                it.close()
                os.close(fd)
                stack.pop()
                continue
            except OSError:
                it.close()
                os.close(fd)
                stack.pop()
                continue
            seen += 1
            if seen > cap:
                cut = 1
                break
            try:
                if entry.is_file(follow_symlinks=False):
                    size = min(size + entry.stat(follow_symlinks=False).st_size, 10**18 - 1)
                    files += 1
                else:
                    child = os.open(entry.name, flags, dir_fd=fd)
                    try:
                        stack.append((child, os.scandir(child)))
                    except OSError:
                        os.close(child)
                        raise
            except OSError as e:
                if e.errno in (24, 23):
                    cut = 1
        print(files, size, cut)
        """;

    /// <param name="maxEntries">The most entries to look at; at most <see cref="SandboxLimits.MaxFingerprintEntries"/> in the service.</param>
    public static IReadOnlyList<string> For(int maxEntries = SandboxLimits.MaxFingerprintEntries)
    {
        if (maxEntries < 1) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        return ["/usr/bin/python3", "-I", "-S", "-c", Script, maxEntries.ToString(CultureInfo.InvariantCulture)];
    }

    [GeneratedRegex(@"\A(\d{1,18}) (\d{1,18}) ([01])\n\z")]
    private static partial Regex Line();

    /// <summary>The usage a finished run printed, or null for anything else (stopped, cut, a non-zero exit, another shape).</summary>
    public static WorkspaceUsage? Read(RunResult result) =>
        result is { End: RunEnd.Exited, ExitCode: 0, OutputCut: false } && Line().Match(result.Stdout) is { Success: true } m
            ? new WorkspaceUsage(long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), m.Groups[3].Value == "1")
            : null;
}
