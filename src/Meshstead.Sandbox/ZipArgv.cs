using System.Globalization;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The argv that zips a whole workspace to stdout: a fixed Python script, then the most bytes of file content to read.
/// Run in the workspace's container as the sandbox user, like every file operation: the sandbox service never opens a
/// workspace file itself, and nothing a request carries reaches the script.
/// <para>
/// The script walks from <c>/workspace</c>, one directory descriptor per level. Every entry is first opened relative to
/// its directory (<c>dir_fd</c>) with <c>O_RDONLY | O_DIRECTORY | O_NOFOLLOW</c>: a real directory opens and is walked. An
/// entry that is not one (<c>ENOTDIR</c>, or <c>ELOOP</c>, for a link) is then opened <c>O_RDONLY | O_NOFOLLOW |
/// O_NONBLOCK</c> the same way and checked with <c>fstat</c> on that descriptor: only a regular file is written. So the
/// open itself refuses a link, at any depth, whatever it points to and whenever it was swapped in; a FIFO opens without
/// waiting for a writer and is left out by <c>fstat</c>; a socket is refused by the open (<c>ENXIO</c>). Nothing looks at
/// a path string or a directory listing's type, so there is no check to race. So links, everything that is not a regular
/// file, and files and folders the sandbox user cannot read (<c>EACCES</c>) are left out; the usage count, which only
/// stats, counts an unreadable file that the zip leaves out.
/// </para>
/// <para>
/// Entry names are the directory entries' names joined with <c>/</c>, walked in sorted order (each directory's names
/// sorted, depth first). A name that is not valid UTF-8 is kept, not dropped (the usage count counts it, and a download
/// comes before a delete): a zip entry name has to be text, so each byte that is not UTF-8 reads as U+FFFD, and the file is
/// opened by its real name all the same. In a name, every
/// <c>\</c> and <c>:</c> becomes <c>_</c>, so no extractor that reads <c>\</c> as a separator or <c>c:</c> as a drive
/// can put a file outside the folder it unzips into; a name that then matches another in the same folder gets
/// <c>~2</c>, <c>~3</c>… before its extension (names that needed no change keep theirs). Only regular files become
/// entries. <c>-I -S</c> as <see cref="ExportArgv"/> has it: nothing the agent planted in the workspace runs.
/// </para>
/// <para>
/// "Only regular files become entries" and "no extractor can put a file outside the folder" are true of the script's own
/// output, and not against a hostile process in the same container. It runs as the same user, so it can open the script's
/// <c>/proc/&lt;pid&gt;/fd/1</c>, or stop and continue the script (SIGSTOP, SIGCONT), and so write bytes of its own into the zip
/// stream: entries the script never made, under any name. The threat is accepted and recorded (README, "Known limits");
/// closing it would run the zip in a fresh helper container with the workspace mounted read-only.
/// </para>
/// </summary>
static class ZipArgv
{
    /// <summary>The files hold more than the most asked for: the script stopped at once, mid-archive.</summary>
    public const int TooLarge = 48;

    /// <summary>
    /// <c>sys.argv[1]</c> is the most bytes of file content to read. Stdout is a zip (deflated, every entry zip64, data
    /// descriptors since stdout cannot seek), written as it is made. It adds each file's bytes as read to a running total;
    /// past the most, it exits 48 with <c>os._exit</c>, so the archive is never closed and nothing a finalizer might write
    /// follows. Running out of descriptors, a read that fails, or anything unexpected exits 1 the same way: a zip with a
    /// file silently missing or cut short is never finished. Only a walk that reached its end closes the archive and
    /// exits 0. Modification times outside what a zip can hold (1980 to 2107) are clamped to the nearest it can.
    /// </summary>
    public const string Script = """
        import errno, os, stat, sys, time, zipfile
        most = int(sys.argv[1])
        DIR = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
        FILE = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
        OUT_OF_DESCRIPTORS = (errno.EMFILE, errno.ENFILE)
        total = 0
        out = sys.stdout.buffer
        def safe(name):
            return name.replace("\\", "_").replace(":", "_")
        def text(name):
            return os.fsencode(name).decode("utf-8", "replace")
        def names(fd):
            with os.scandir(fd) as it:
                found = sorted(e.name for e in it)
            taken = {name for name in found if text(name) == name and safe(name) == name}
            pairs = []
            for name in found:
                out = safe(text(name))
                if out != name:
                    if out in taken:
                        stem, dot, ext = out.rpartition(".")
                        if not stem:
                            stem, dot, ext = out, "", ""
                        n = 2
                        while "%s~%d%s%s" % (stem, n, dot, ext) in taken:
                            n += 1
                        out = "%s~%d%s%s" % (stem, n, dot, ext)
                    taken.add(out)
                pairs.append((name, out))
            return iter(pairs)
        def add(zf, fd, name, st):
            global total
            when = time.gmtime(min(max(st.st_mtime, 315532800), 4354819198))[:6]
            info = zipfile.ZipInfo(name, when)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = (stat.S_IFREG | (st.st_mode & 0o777)) << 16
            with zf.open(info, "w", force_zip64=True) as w:
                while True:
                    chunk = os.read(fd, 1048576)
                    if not chunk:
                        return
                    total += len(chunk)
                    if total > most:
                        os._exit(48)
                    w.write(chunk)
        def walk(zf):
            root = os.open("/workspace", DIR)
            stack = [(root, "", names(root))]
            while stack:
                fd, prefix, it = stack[-1]
                pair = next(it, None)
                if pair is None:
                    os.close(fd)
                    stack.pop()
                    continue
                name, out = pair
                try:
                    child = os.open(name, DIR, dir_fd=fd)
                except OSError as e:
                    if e.errno in OUT_OF_DESCRIPTORS:
                        os._exit(1)
                    if e.errno not in (errno.ENOTDIR, errno.ELOOP):
                        continue
                else:
                    try:
                        stack.append((child, prefix + out + "/", names(child)))
                    except OSError as e:
                        os.close(child)
                        if e.errno in OUT_OF_DESCRIPTORS:
                            os._exit(1)
                    continue
                try:
                    f = os.open(name, FILE, dir_fd=fd)
                except OSError as e:
                    if e.errno in OUT_OF_DESCRIPTORS:
                        os._exit(1)
                    continue
                try:
                    st = os.fstat(f)
                    if stat.S_ISREG(st.st_mode):
                        add(zf, f, prefix + out, st)
                finally:
                    os.close(f)
        try:
            zf = zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED)
            walk(zf)
            zf.close()
            out.flush()
        except BaseException:
            os._exit(1)
        """;

    /// <param name="maxBytes">The most bytes of file content to read, 1 to <see cref="SandboxLimits.MaxZipBytes"/>.</param>
    public static IReadOnlyList<string> For(long maxBytes)
    {
        if (maxBytes is < 1 or > SandboxLimits.MaxZipBytes) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        return ["/usr/bin/python3", "-I", "-S", "-c", Script, maxBytes.ToString(CultureInfo.InvariantCulture)];
    }
}
