using System.Globalization;
using System.Text.RegularExpressions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The workspace fingerprint (<see cref="WorkspaceFingerprint"/>) as a fixed command run in the workspace's container, as
/// the sandbox user, like every file operation: the service never reads workspace files itself. The script is fixed text
/// and its only argument is the entry cap, a number this class writes; nothing from a request reaches it.
/// </summary>
static partial class Fingerprints
{
    /// <summary>The script's exit when the workspace holds more entries than the cap.</summary>
    public const int TooManyEntries = 47;

    /// <summary>The hash, two spaces, "-" and a newline.</summary>
    public const int MaxOutputBytes = 128;

    /// <summary>
    /// <c>$1</c> the entry cap. First counts the entries (one byte each, stopping one past the cap), then hashes one record
    /// per entry, in the order find walks them: "type size mtime ctime mode path", a NUL, the link target, a NUL. Neither a
    /// path nor a target can hold a NUL, so no two trees give the same stream. The change time is there because no command
    /// can set it: <c>touch -r</c> can put a modification time back, but not that. Reading a file changes none of these (its
    /// access time is left out). With pipefail, a folder find can't read fails the whole hash, which is then no fingerprint.
    /// </summary>
    private const string Script = """
        set -o pipefail
        n=$(find /workspace -xdev -printf . 2>/dev/null | head -c "$(($1 + 1))" | wc -c)
        [ "$n" -le "$1" ] || exit 47
        find /workspace -xdev -printf '%y %s %T@ %C@ %m %P\0%l\0' 2>/dev/null | sha256sum
        """;

    public static IReadOnlyList<string> Argv(int maxEntries) =>
        ["/bin/bash", "-c", Script, "bash", maxEntries.ToString(CultureInfo.InvariantCulture)];

    [GeneratedRegex(@"\A([0-9a-f]{64})  -\n\z")]
    private static partial Regex Hash();

    /// <summary>The fingerprint a finished run printed, or null for anything else (cut, stopped, a non-zero exit).</summary>
    public static string? Read(RunResult result) =>
        result is { End: RunEnd.Exited, ExitCode: 0, OutputCut: false } && Hash().Match(result.Stdout) is { Success: true } match
            ? match.Groups[1].Value
            : null;
}
