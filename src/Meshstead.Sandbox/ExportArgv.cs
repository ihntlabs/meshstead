using System.Globalization;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The argv that copies one file out of a workspace's <c>outputs/</c> folder: a fixed Python script, then the most bytes
/// to copy, then <c>outputs</c> and each segment of the path as its own argument. Nothing the caller sends is ever part of
/// a shell string or of the script.
/// <para>
/// The script walks the path one segment at a time, opening each folder relative to the one before it
/// (<c>dir_fd</c>), every open with <c>O_NOFOLLOW</c>: a link at any segment, <c>outputs</c> itself included, is refused,
/// never followed, and no segment is looked up by a whole path a link swapped in later could redirect. The file itself is
/// opened <c>O_NONBLOCK</c>, so a FIFO cannot hang it, and is checked with <c>fstat</c> on the descriptor it reads.
/// </para>
/// <para>
/// <c>-I -S</c>: Python reads no <c>PYTHON*</c> variable, adds neither the working folder nor the user site-packages
/// (in <c>$HOME</c>, which is the agent-writable workspace) to its path, and imports no <c>site</c> module, so nothing the
/// agent planted runs.
/// </para>
/// </summary>
static class ExportArgv
{
    /// <summary>Nothing at the path: a segment is missing, or a folder in it is not a folder.</summary>
    public const int Missing = 44;
    /// <summary>Not a regular file: a folder, a FIFO, a socket or a device.</summary>
    public const int NotAFile = 45;
    /// <summary>A file or folder that is not readable.</summary>
    public const int Unreadable = 46;
    /// <summary>A link at some segment of the path.</summary>
    public const int Link = 47;
    /// <summary>The file is larger than the most asked for.</summary>
    public const int TooLarge = 48;
    /// <summary>A name in the path is longer than the filesystem allows (<c>ENAMETOOLONG</c>): a bad path, not a failure.</summary>
    public const int NameTooLong = 49;

    /// <summary>
    /// Stdout is the file's size and a newline, then up to that size plus one bytes read from the descriptor the size came
    /// from: a file that grew while it was copied shows one byte too many, a file that shrank too few.
    /// An <c>ENOTDIR</c> on a folder segment is a link when that name is a link (<c>lstat</c>), and otherwise nothing there.
    /// <c>ENXIO</c> (a socket, or a FIFO's other end) and <c>ENODEV</c> (a device with no driver) are refused by the open
    /// itself, before <c>fstat</c> can say so: they too are not a file.
    /// </summary>
    public const string Script = """
        import errno, os, stat, sys
        def stop(e, name, at):
            if e.errno == errno.ELOOP: sys.exit(47)
            if e.errno == errno.ENOTDIR:
                try:
                    if stat.S_ISLNK(os.stat(name, dir_fd=at, follow_symlinks=False).st_mode): sys.exit(47)
                except OSError:
                    pass
                sys.exit(44)
            if e.errno == errno.ENOENT: sys.exit(44)
            if e.errno == errno.EACCES: sys.exit(46)
            if e.errno in (errno.ENXIO, errno.ENODEV): sys.exit(45)
            if e.errno == errno.ENAMETOOLONG: sys.exit(49)
            sys.exit(1)
        most = int(sys.argv[1])
        names = sys.argv[2:]
        at = None
        for name in names[:-1]:
            try:
                fd = os.open(name, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=at)
            except OSError as e:
                stop(e, name, at)
            if at is not None: os.close(at)
            at = fd
        name = names[-1]
        try:
            fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=at)
        except OSError as e:
            stop(e, name, at)
        st = os.fstat(fd)
        if not stat.S_ISREG(st.st_mode): sys.exit(45)
        if st.st_size > most: sys.exit(48)
        out = sys.stdout.buffer
        out.write(b"%d\n" % st.st_size)
        left = st.st_size + 1
        while left > 0:
            try:
                chunk = os.read(fd, min(left, 1048576))
            except OSError as e:
                if e.errno == errno.EACCES: sys.exit(46)
                raise
            if not chunk: break
            out.write(chunk)
            left -= len(chunk)
        out.flush()
        """;

    /// <param name="segments">The normalized path inside <c>outputs/</c>, split on '/'.</param>
    /// <param name="max">The most bytes to copy, 1 to <see cref="SandboxLimits.MaxExportBytes"/>.</param>
    public static IReadOnlyList<string> For(IReadOnlyList<string> segments, long max)
    {
        // Callers pass a normalized path; refusing anything else here keeps a missed check from becoming an escape.
        if (segments.Count == 0 || segments.Any(s => s.Length == 0 || s is "." or ".." || s.Contains('/') || s.Contains('\0')))
            throw new ArgumentException("The path was not normalized.", nameof(segments));
        if (max is < 1 or > SandboxLimits.MaxExportBytes)
            throw new ArgumentOutOfRangeException(nameof(max));
        return ["/usr/bin/python3", "-I", "-S", "-c", Script, max.ToString(CultureInfo.InvariantCulture), "outputs", .. segments];
    }
}
