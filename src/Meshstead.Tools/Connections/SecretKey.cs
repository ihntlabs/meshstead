using Microsoft.Extensions.Logging;

namespace Meshstead.Connections;

/// <summary>
/// The secrets key: 32 random bytes in the file <c>kek</c> of a folder outside the data folder and outside the backups
/// (<c>Meshstead:Secrets:KeyDir</c>, <c>/run/meshstead-keys</c> in the container, mounted read-only from the host's
/// <c>/etc/meshstead/keys</c>; <c>deploy/keys.sh init</c> makes it). It wraps the data key of every connection's secret.
/// Loaded once at start. A file that is missing, unreadable, not exactly 32 bytes, readable by anyone but its owner, or
/// under the data folder is not used: <see cref="Present"/> is false, connections are off, and one warning names the
/// problem, never the path or a byte of the key.
/// </summary>
public sealed class SecretKey
{
    /// <summary>The key file's name in its folder.</summary>
    public const string FileName = "kek";

    /// <summary>The key's length in bytes (AES-256).</summary>
    public const int Length = 32;

    // Group and other permission bits: a key anyone but its owner can read, write or run is refused.
    private const UnixFileMode NotOwner =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private readonly byte[] _bytes;

    private SecretKey(byte[] bytes, string? problem)
    {
        _bytes = bytes;
        Problem = problem;
    }

    /// <summary>True when the key was read and passed every check, so connections can be stored and opened.</summary>
    public bool Present => Problem is null;

    /// <summary>Why the key is not used: <c>missing</c>, <c>unreadable</c>, <c>the wrong size</c>, <c>readable by others</c> or
    /// <c>under the data folder</c>. Null when it is present.</summary>
    public string? Problem { get; }

    /// <summary>The key's bytes; empty when it is not present.</summary>
    internal ReadOnlySpan<byte> Bytes => _bytes;

    /// <summary>
    /// Reads <c>kek</c> from <paramref name="dir"/>. Never throws: a problem is logged once, as a warning that names its kind
    /// only, and the key is not present.
    /// </summary>
    /// <param name="dir">The key folder (<c>Meshstead:Secrets:KeyDir</c>).</param>
    /// <param name="dataDir">The data folder (<c>Meshstead:DataDir</c>), which is backed up: the key may not be in it.</param>
    public static SecretKey Load(string dir, string dataDir, ILogger log)
    {
        var (bytes, problem) = Read(dir, dataDir);
        if (problem is null) return new SecretKey(bytes, null);

        log.LogWarning("Connections are off: the secrets key is {Problem}", problem);
        return new SecretKey([], problem);
    }

    private static (byte[] Bytes, string? Problem) Read(string dir, string dataDir)
    {
        try
        {
            var path = Path.Combine(dir, FileName);
            if (!File.Exists(path)) return ([], "missing");
            if (IsUnder(RealPath(path), RealPath(dataDir))) return ([], "under the data folder");
            // Windows has no Unix modes (the app is built for Linux; the rest of the app skips modes there too).
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & NotOwner) != 0) return ([], "readable by others");

            // One byte more than a key: a longer file is refused, not cut.
            var buffer = new byte[Length + 1];
            int read;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1))
                read = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (read != Length)
            {
                Array.Clear(buffer);
                return ([], "the wrong size");
            }

            var key = buffer[..Length];
            Array.Clear(buffer);
            return (key, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ([], "unreadable");
        }
    }

    private static bool IsUnder(string path, string dir) =>
        path == dir || path.StartsWith(Path.EndsInDirectorySeparator(dir) ? dir : dir + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    // The absolute path with every symbolic link along it resolved, so a key folder that is a link into the data folder
    // counts as under it. Parts that do not exist are kept as written.
    private static string RealPath(string path, int depth = 0)
    {
        if (depth > 40) throw new IOException("too many levels of symbolic links");
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "/";
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, part);
            var target = new FileInfo(next).LinkTarget;
            current = target is null
                ? next
                : RealPath(Path.IsPathRooted(target) ? target : Path.Combine(current, target), depth + 1);
        }
        return Path.TrimEndingDirectorySeparator(current);
    }
}
