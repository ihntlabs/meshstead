using System.Globalization;
using System.Text.RegularExpressions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// Safe positional-argument scripts for persistent background processes inside a workspace.
/// Metadata and logs live under <c>/tmp/.meshstead-proc/&lt;workspace&gt;/&lt;procId&gt;</c> so the
/// workspace directory and git status stay clean.
/// </summary>
internal static partial class ProcessArgv
{
    public const int Missing = 44;
    public const int NotRunning = 45;
    public const int MaxTailLines = 1_000;
    public const int DefaultTailLines = 100;
    public const int MaxLogBytes = 32 * 1024;
    public const int MaxProcessesListed = 100;

    [GeneratedRegex(@"^p-[0-9a-f]{12}\z")]
    private static partial Regex ValidIdRegex();

    public static bool IsValidId(string? id) => id is not null && ValidIdRegex().IsMatch(id);

    public static string NewId() => "p-" + Guid.NewGuid().ToString("N")[..12];

    public static string BaseDir(string workspaceKey) => "/tmp/.meshstead-proc/" + CheckedKey(workspaceKey);

    public static string ProcDir(string workspaceKey, string procId) =>
        BaseDir(workspaceKey) + "/" + CheckedId(procId);

    private const string StartScript = """
        dir="$1"
        id="$2"
        name="$3"
        cmd="$4"

        mkdir -p -- "$dir" || exit 1
        chmod 700 -- "$dir" || true
        mkfifo "$dir/in.fifo" || exit 1
        printf '%s' "$cmd" > "$dir/cmd"
        printf '%s' "$name" > "$dir/name"
        date -u +%Y-%m-%dT%H:%M:%SZ > "$dir/started"

        (
          exec 3<>"$dir/in.fifo"
          setsid /bin/bash --noprofile --norc -c "$cmd" <&3 >"$dir/out.log" 2>"$dir/err.log" &
          cpid=$!
          printf '%s' "$cpid" > "$dir/pid"
          wait "$cpid"
          rc=$?
          exec 3>&-
          if [ ! -f "$dir/exit" ]; then
            printf '%s' "$rc" > "$dir/exit"
          fi
          date -u +%Y-%m-%dT%H:%M:%SZ > "$dir/finished"
        ) </dev/null >/dev/null 2>&1 &

        i=0
        while [ "$i" -lt 40 ]; do
          [ -s "$dir/pid" ] && break
          sleep 0.02
          i=$((i + 1))
        done

        pid="$(cat "$dir/pid" 2>/dev/null || true)"
        exit_code="$(cat "$dir/exit" 2>/dev/null || true)"
        started="$(cat "$dir/started" 2>/dev/null || true)"
        finished="$(cat "$dir/finished" 2>/dev/null || true)"
        status="running"
        if [ -n "$exit_code" ]; then
          status="exited"
        elif [ -n "$pid" ] && ! kill -0 "$pid" 2>/dev/null; then
          status="lost"
        fi
        printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$id" "$pid" "$status" "$exit_code" "$started" "$finished"
        """;

    private const string StatusScript = """
        dir="$1"
        id="$2"
        tail_lines="$3"
        max_bytes="$4"
        sep="$5"

        [ -d "$dir" ] || exit 44
        pid="$(cat "$dir/pid" 2>/dev/null || true)"
        exit_code="$(cat "$dir/exit" 2>/dev/null || true)"
        started="$(cat "$dir/started" 2>/dev/null || true)"
        finished="$(cat "$dir/finished" 2>/dev/null || true)"
        alive=0
        if [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null; then
          alive=1
        fi
        status="running"
        if [ -f "$dir/killed" ] && [ "$alive" -eq 0 ]; then
          status="killed"
        elif [ -n "$exit_code" ]; then
          status="exited"
        elif [ "$alive" -eq 0 ]; then
          status="lost"
        fi
        printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$id" "$pid" "$status" "$exit_code" "$started" "$finished"
        printf '%s\n' "$sep"
        cat "$dir/name" 2>/dev/null || true
        printf '\n%s\n' "$sep"
        cat "$dir/cmd" 2>/dev/null || true
        printf '\n%s\n' "$sep"
        if [ -f "$dir/out.log" ]; then
          tail -n "$tail_lines" "$dir/out.log" 2>/dev/null | tail -c "$max_bytes" || true
        fi
        printf '\n%s\n' "$sep"
        if [ -f "$dir/err.log" ]; then
          tail -n "$tail_lines" "$dir/err.log" 2>/dev/null | tail -c "$max_bytes" || true
        fi
        """;

    private const string ListScript = """
        base_dir="$1"
        sep="$2"
        [ -d "$base_dir" ] || exit 0
        for dir in "$base_dir"/p-*; do
          [ -d "$dir" ] || continue
          id="$(basename "$dir")"
          pid="$(cat "$dir/pid" 2>/dev/null || true)"
          exit_code="$(cat "$dir/exit" 2>/dev/null || true)"
          started="$(cat "$dir/started" 2>/dev/null || true)"
          finished="$(cat "$dir/finished" 2>/dev/null || true)"
          alive=0
          if [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null; then
            alive=1
          fi
          status="running"
          if [ -f "$dir/killed" ] && [ "$alive" -eq 0 ]; then
            status="killed"
          elif [ -n "$exit_code" ]; then
            status="exited"
          elif [ "$alive" -eq 0 ]; then
            status="lost"
          fi
          name="$(cat "$dir/name" 2>/dev/null | tr '\t\r\n' '   ' || true)"
          cmd="$(head -c 200 "$dir/cmd" 2>/dev/null | tr '\t\r\n' '   ' || true)"
          printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$id" "$pid" "$status" "$exit_code" "$started" "$finished" "$name" "$cmd"
        done
        """;

    private const string SendInputScript = """
        dir="$1"
        [ -d "$dir" ] || exit 44
        [ -f "$dir/exit" ] && exit 45
        pid="$(cat "$dir/pid" 2>/dev/null || true)"
        [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null || exit 45
        [ -p "$dir/in.fifo" ] || exit 45
        exec 3<>"$dir/in.fifo"
        timeout 2 cat >&3
        rc=$?
        exec 3>&-
        exit "$rc"
        """;

    private const string KillScript = """
        dir="$1"
        id="$2"
        [ -d "$dir" ] || exit 44
        pid="$(cat "$dir/pid" 2>/dev/null || true)"
        if [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null; then
          touch "$dir/killed"
          kill -TERM -- "-$pid" 2>/dev/null || kill -TERM "$pid" 2>/dev/null || true
          i=0
          while [ "$i" -lt 10 ]; do
            kill -0 "$pid" 2>/dev/null || break
            sleep 0.05
            i=$((i + 1))
          done
          if kill -0 "$pid" 2>/dev/null; then
            kill -KILL -- "-$pid" 2>/dev/null || kill -KILL "$pid" 2>/dev/null || true
            sleep 0.05
          fi
        fi
        pid="$(cat "$dir/pid" 2>/dev/null || true)"
        exit_code="$(cat "$dir/exit" 2>/dev/null || true)"
        started="$(cat "$dir/started" 2>/dev/null || true)"
        finished="$(cat "$dir/finished" 2>/dev/null || true)"
        alive=0
        if [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null; then
          alive=1
        fi
        status="running"
        if [ -f "$dir/killed" ] && [ "$alive" -eq 0 ]; then
          status="killed"
        elif [ -n "$exit_code" ]; then
          status="exited"
        elif [ "$alive" -eq 0 ]; then
          status="lost"
        fi
        printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$id" "$pid" "$status" "$exit_code" "$started" "$finished"
        """;

    public static IReadOnlyList<string> Start(string workspaceKey, string procId, string? name, string command) =>
    [
        "/bin/bash", "--noprofile", "--norc", "-c", StartScript, "bash",
        ProcDir(workspaceKey, procId),
        CheckedId(procId),
        name ?? "",
        command,
    ];

    public static IReadOnlyList<string> Status(string workspaceKey, string procId, int tailLines, string separator) =>
    [
        "/bin/bash", "--noprofile", "--norc", "-c", StatusScript, "bash",
        ProcDir(workspaceKey, procId),
        CheckedId(procId),
        Math.Clamp(tailLines, 1, MaxTailLines).ToString(CultureInfo.InvariantCulture),
        MaxLogBytes.ToString(CultureInfo.InvariantCulture),
        separator,
    ];

    public static IReadOnlyList<string> List(string workspaceKey, string separator) =>
    [
        "/bin/bash", "--noprofile", "--norc", "-c", ListScript, "bash",
        BaseDir(workspaceKey),
        separator,
    ];

    public static IReadOnlyList<string> SendInput(string workspaceKey, string procId) =>
    [
        "/bin/bash", "--noprofile", "--norc", "-c", SendInputScript, "bash",
        ProcDir(workspaceKey, procId),
    ];

    public static IReadOnlyList<string> Kill(string workspaceKey, string procId) =>
    [
        "/bin/bash", "--noprofile", "--norc", "-c", KillScript, "bash",
        ProcDir(workspaceKey, procId),
        CheckedId(procId),
    ];

    public static BackgroundProcessInfo? ParseSummaryLine(string stdout, string fallbackId, string? fallbackName, string fallbackCommand)
    {
        var firstLine = (stdout ?? "").Split('\n', 2)[0].TrimEnd('\r');
        var parts = firstLine.Split('\t');
        if (parts.Length < 6) return null;
        return new BackgroundProcessInfo(
            string.IsNullOrEmpty(parts[0]) ? fallbackId : parts[0],
            string.IsNullOrWhiteSpace(fallbackName) ? null : fallbackName,
            fallbackCommand,
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ? pid : null,
            string.IsNullOrEmpty(parts[2]) ? BackgroundProcessStatuses.Running : parts[2],
            int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var exit) ? exit : null,
            DateTimeOffset.TryParse(parts[4], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var started) ? started : null,
            DateTimeOffset.TryParse(parts[5], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var finished) ? finished : null);
    }

    public static ProcessLogsResult? ParseStatus(string stdout, string separator)
    {
        var sections = (stdout ?? "").Split(separator);
        if (sections.Length < 5) return null;

        var metaLine = sections[0].Trim('\r', '\n');
        var meta = metaLine.Split('\t');
        if (meta.Length < 6) return null;

        var name = sections[1].Trim('\r', '\n');
        var cmd = sections[2].Trim('\r', '\n');
        var outTail = TrimBoundaryNewlines(sections[3]);
        var errTail = TrimBoundaryNewlines(sections[4]);

        var info = new BackgroundProcessInfo(
            meta[0],
            string.IsNullOrWhiteSpace(name) ? null : name,
            cmd,
            int.TryParse(meta[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ? pid : null,
            string.IsNullOrEmpty(meta[2]) ? BackgroundProcessStatuses.Running : meta[2],
            int.TryParse(meta[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var exit) ? exit : null,
            DateTimeOffset.TryParse(meta[4], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var started) ? started : null,
            DateTimeOffset.TryParse(meta[5], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var finished) ? finished : null);

        var truncated = outTail.Length >= MaxLogBytes || errTail.Length >= MaxLogBytes;
        return new ProcessLogsResult(info, outTail, errTail, truncated);
    }

    public static ProcessListResult ParseList(string stdout)
    {
        var list = new List<BackgroundProcessInfo>();
        foreach (var raw in (stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.TrimEnd('\r');
            var parts = line.Split('\t', 8);
            if (parts.Length < 8) continue;
            list.Add(new BackgroundProcessInfo(
                parts[0],
                string.IsNullOrWhiteSpace(parts[6]) ? null : parts[6],
                parts[7],
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ? pid : null,
                string.IsNullOrEmpty(parts[2]) ? BackgroundProcessStatuses.Running : parts[2],
                int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var exit) ? exit : null,
                DateTimeOffset.TryParse(parts[4], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var started) ? started : null,
                DateTimeOffset.TryParse(parts[5], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var finished) ? finished : null));
            if (list.Count >= MaxProcessesListed) break;
        }
        return new ProcessListResult([.. list.OrderByDescending(p => p.StartedAt ?? DateTimeOffset.MinValue)]);
    }

    private static string TrimBoundaryNewlines(string text)
    {
        if (text.StartsWith("\r\n", StringComparison.Ordinal)) text = text[2..];
        else if (text.StartsWith('\n')) text = text[1..];
        if (text.EndsWith("\r\n", StringComparison.Ordinal)) text = text[..^2];
        else if (text.EndsWith('\n')) text = text[..^1];
        return text;
    }

    private static string CheckedKey(string key) =>
        WorkspaceKey.IsValid(key) ? key : throw new ArgumentException("Not a workspace key.", nameof(key));

    private static string CheckedId(string id) =>
        IsValidId(id) ? id : throw new ArgumentException("Not a process id.", nameof(id));
}
