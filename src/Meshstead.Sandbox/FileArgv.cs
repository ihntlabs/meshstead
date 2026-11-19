using System.Globalization;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The only place a workspace path becomes argv. Each script is fixed text; the path is passed as its own argument
/// (<c>$1</c>), always as <c>./&lt;path&gt;</c> (<c>.</c> stays <c>.</c>), so it is never part of a shell string and can
/// never be read as an option by <c>find</c>, <c>head</c>, <c>stat</c>, <c>dirname</c> or <c>cat</c>. The shell is named by its
/// absolute path, so the head of what the service runs never depends on <c>PATH</c>. The path given
/// here must already be normalized by <see cref="SandboxPath.TryNormalize"/>; its rule against a leading dash is the
/// second layer, not the first.
/// </summary>
static class FileArgv
{
    /// <summary>Nothing at the path.</summary>
    public const int Missing = 44;
    /// <summary>Not a regular file (read) or not a folder (list).</summary>
    public const int WrongKind = 45;
    /// <summary>A file that is not readable.</summary>
    public const int Unreadable = 46;

    // test -f comes before anything opens the path, so a FIFO cannot hang the read. Prints the size line, then at most
    // one byte more than the largest file, so a cut can be told from a file of exactly the limit. stat -L gives a
    // symlink's target size (the link resolves inside the container, where only the workspace and the image exist).
    private const string ReadScript =
        """test -e "$1" || exit 44; test -f "$1" || exit 45; test -r "$1" || exit 46; stat -L -c %s -- "$1"; exec head -c "$2" -- "$1" """;

    private const string WriteScript = """mkdir -p -- "$(dirname -- "$1")" && cat > "$1" """;

    // find's -printf turns \t and \0 into a tab and a NUL: one record per entry, "<type>\t<size>\t<name>\0".
    private const string ListScript =
        """test -e "$1" || exit 44; test -d "$1" || exit 45; exec find "$1" -mindepth 1 -maxdepth 1 -printf "%y\t%s\t%f\0" """;

    /// <summary>Stdout is the size line, then the first <see cref="SandboxLimits.MaxFileBytes"/> + 1 bytes.</summary>
    public static IReadOnlyList<string> Read(string path) =>
        ["/bin/sh", "-c", ReadScript.TrimEnd(), "sh", Element(path), (SandboxLimits.MaxFileBytes + 1).ToString(CultureInfo.InvariantCulture)];

    /// <summary>Writes stdin to the file, creating parent folders.</summary>
    public static IReadOnlyList<string> Write(string path) => ["/bin/sh", "-c", WriteScript.TrimEnd(), "sh", Element(path)];

    /// <summary>Stdout is one NUL-terminated record per entry, in directory order.</summary>
    public static IReadOnlyList<string> List(string path) => ["/bin/sh", "-c", ListScript.TrimEnd(), "sh", Element(path)];

    private static string Element(string path)
    {
        // Callers pass a normalized path; refusing anything else here keeps a missed check from becoming an escape.
        if (path.Length == 0 || path[0] == '/' || path.Contains('\0') || path.Split('/').Contains(".."))
            throw new ArgumentException("The path was not normalized.", nameof(path));
        return path == "." ? "." : "./" + path;
    }
}
