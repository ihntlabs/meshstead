using System.Security.Cryptography;
using System.Text;

namespace Meshstead.WorkspaceBindings;

/// <summary>
/// Strictly single-quoted POSIX shell helper scripts executed on remote SSH targets.
/// All user-supplied values are passed via <see cref="QuoteSh"/> as positional parameters (<c>$1</c>, <c>$2</c>, ...),
/// never interpolated directly into shell syntax.
/// </summary>
internal static class SshRemoteScripts
{
    public const int ExitNotFound = 44;
    public const int ExitOutsideRoot = 42;
    public const int ExitIsSymlink = 43;
    public const int ExitNotAFile = 45;
    public const int ExitNotADir = 46;
    public const int ExitTooLarge = 47;

    /// <summary>POSIX single-quote escaping (<c>'</c> -> <c>'\''</c>).</summary>
    public static string QuoteSh(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    public static string ProcStateDir(Guid orgId, Guid targetId, string workspaceKey)
    {
        var raw = Encoding.UTF8.GetBytes($"{orgId:N}:{targetId:N}:{workspaceKey}");
        var hash = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant()[..16];
        return $"/tmp/ms-ssh-procs-{hash}";
    }

    /// <summary>
    /// POSIX helper functions resolving canonical realpaths (using <c>realpath</c>, <c>readlink -f</c>, or <c>python3</c>)
    /// and enforcing strict containment inside <c>$ROOT_REAL</c>.
    /// </summary>
    private const string ResolveHelpers = """
resolve_real() {
  if command -v realpath >/dev/null 2>&1; then
    realpath -- "$1" 2>/dev/null || return 1
  elif command -v readlink >/dev/null 2>&1 && readlink -f / >/dev/null 2>&1; then
    readlink -f -- "$1" 2>/dev/null || return 1
  elif command -v python3 >/dev/null 2>&1; then
    python3 -c 'import os,sys; print(os.path.realpath(sys.argv[1]))' "$1" 2>/dev/null || return 1
  else
    return 1
  fi
}

check_contained() {
  _root="$1"
  _target="$2"
  case "$_target" in
    "$_root"|"$_root"/*) return 0 ;;
    *) return 1 ;;
  esac
}

check_no_symlink_components() {
  _root_path="$1"
  _rel="$2"
  if [ "$_rel" = "." ] || [ -z "$_rel" ]; then
    return 0
  fi
  _cur="$_root_path"
  _rest="$_rel"
  while [ -n "$_rest" ]; do
    _part="${_rest%%/*}"
    if [ "$_part" = "$_rest" ]; then
      _rest=""
    else
      _rest="${_rest#*/}"
    fi
    _cur="$_cur/$_part"
    if [ -L "$_cur" ]; then
      return 1
    fi
  done
  return 0
}
""";

    public static string RunCommand(string rootPath, string command, bool createGitStash)
    {
        var stashBlock = createGitStash
            ? "if command -v git >/dev/null 2>&1 && git rev-parse --is-inside-work-tree >/dev/null 2>&1; then git stash create >/dev/null 2>&1 || true; fi\n"
            : "";
        return $"cd -- {QuoteSh(rootPath)} || exit {ExitNotFound}\n{stashBlock}exec sh -c {QuoteSh(command)}";
    }

    public static string ReadFile(string rootPath, string relPath, int maxBytes) =>
        "set -eu\n" + ResolveHelpers + "\n" +
        $"ROOT_IN={QuoteSh(rootPath)}\nREL={QuoteSh(relPath)}\nMAX={maxBytes}\n" +
        """
ROOT_REAL="$(resolve_real "$ROOT_IN")" || exit 44
test -d "$ROOT_REAL" || exit 44
check_no_symlink_components "$ROOT_IN" "$REL" || exit 43
FULL="$ROOT_REAL/$REL"
test -e "$FULL" || exit 44
test ! -L "$FULL" || exit 43
test -f "$FULL" || exit 45
TARGET_REAL="$(resolve_real "$FULL")" || exit 42
check_contained "$ROOT_REAL" "$TARGET_REAL" || exit 42
SIZE="$(wc -c < "$TARGET_REAL" | tr -d '[:space:]')"
printf 'MS_SIZE:%s\n' "$SIZE"
head -c $((MAX + 1)) -- "$TARGET_REAL"
""";

    public static string WriteFile(string rootPath, string relPath) =>
        "set -eu\n" + ResolveHelpers + "\n" +
        $"ROOT_IN={QuoteSh(rootPath)}\nREL={QuoteSh(relPath)}\n" +
        """
ROOT_REAL="$(resolve_real "$ROOT_IN")" || exit 44
test -d "$ROOT_REAL" || exit 44
check_no_symlink_components "$ROOT_IN" "$REL" || exit 43
FULL="$ROOT_REAL/$REL"
DIR="$(dirname -- "$FULL")"
# Walk up until we find an existing ancestor directory to verify realpath containment
CHECK="$DIR"
while [ ! -e "$CHECK" ] && [ "$CHECK" != "/" ]; do
  CHECK="$(dirname -- "$CHECK")"
done
CHECK_REAL="$(resolve_real "$CHECK")" || exit 42
check_contained "$ROOT_REAL" "$CHECK_REAL" || exit 42
mkdir -p -- "$DIR"
DIR_REAL="$(resolve_real "$DIR")" || exit 42
check_contained "$ROOT_REAL" "$DIR_REAL" || exit 42
BASE="$(basename -- "$FULL")"
DEST="$DIR_REAL/$BASE"
test ! -L "$DEST" || exit 43
if [ -d "$DEST" ]; then exit 45; fi
TMP="$DIR_REAL/.ms-tmp-$$-$(date +%s 2>/dev/null || echo 0)"
trap 'rm -f -- "$TMP"' EXIT HUP INT TERM
cat > "$TMP"
mv -f -- "$TMP" "$DEST"
trap - EXIT HUP INT TERM
""";

    public static string ListDir(string rootPath, string relPath, int maxEntries) =>
        "set -eu\n" + ResolveHelpers + "\n" +
        $"ROOT_IN={QuoteSh(rootPath)}\nREL={QuoteSh(relPath)}\nMAX={maxEntries}\n" +
        """
ROOT_REAL="$(resolve_real "$ROOT_IN")" || exit 44
test -d "$ROOT_REAL" || exit 44
check_no_symlink_components "$ROOT_IN" "$REL" || exit 43
if [ "$REL" = "." ]; then
  FULL="$ROOT_REAL"
else
  FULL="$ROOT_REAL/$REL"
fi
test -e "$FULL" || exit 44
test -d "$FULL" || exit 46
TARGET_REAL="$(resolve_real "$FULL")" || exit 42
check_contained "$ROOT_REAL" "$TARGET_REAL" || exit 42
if command -v python3 >/dev/null 2>&1; then
  python3 - "$TARGET_REAL" "$MAX" <<'PY'
import os, stat, sys
root, max_entries = sys.argv[1], int(sys.argv[2])
names = sorted(os.listdir(root))
cut = len(names) > max_entries
print(f"MS_CUT:{1 if cut else 0}")
for name in names[:max_entries]:
    p = os.path.join(root, name)
    try:
        st = os.lstat(p)
        m = st.st_mode
        if stat.S_ISLNK(m): kind, sz = "link", 0
        elif stat.S_ISDIR(m): kind, sz = "dir", 0
        elif stat.S_ISREG(m): kind, sz = "file", st.st_size
        else: kind, sz = "other", 0
    except OSError:
        kind, sz = "other", 0
    safe = name.replace("\t", " ").replace("\n", " ")
    print(f"{kind}\t{sz}\t{safe}")
PY
else
  printf 'MS_CUT:0\n'
  count=0
  for p in "$TARGET_REAL"/* "$TARGET_REAL"/.[!.]* "$TARGET_REAL"/..?*; do
    [ -e "$p" ] || [ -L "$p" ] || continue
    count=$((count + 1))
    if [ "$count" -gt "$MAX" ]; then break; fi
    name="$(basename -- "$p")"
    if [ -L "$p" ]; then kind="link"; sz=0
    elif [ -d "$p" ]; then kind="dir"; sz=0
    elif [ -f "$p" ]; then kind="file"; sz="$(wc -c < "$p" | tr -d '[:space:]')"
    else kind="other"; sz=0
    fi
    printf '%s\t%s\t%s\n' "$kind" "$sz" "$name"
  done
fi
""";

    public static string SearchFiles(
        string rootPath,
        string relPath,
        string pattern,
        string? glob,
        bool caseSensitive,
        bool literal,
        int maxResults)
    {
        var rgFlags = new StringBuilder("--no-config --no-follow --line-number --with-filename --color=never");
        if (!caseSensitive) rgFlags.Append(" -i");
        if (literal) rgFlags.Append(" -F");
        if (!string.IsNullOrWhiteSpace(glob)) rgFlags.Append(" -g ").Append(QuoteSh(glob));

        var grepFlags = new StringBuilder("-rnI");
        if (!caseSensitive) grepFlags.Append(" -i");
        if (literal) grepFlags.Append(" -F");
        if (!string.IsNullOrWhiteSpace(glob)) grepFlags.Append(" --include=").Append(QuoteSh(glob));

        return "set -eu\n" + ResolveHelpers + "\n" +
            $"ROOT_IN={QuoteSh(rootPath)}\nREL={QuoteSh(relPath)}\nPAT={QuoteSh(pattern)}\nMAX={maxResults}\n" +
            $"""
ROOT_REAL="$(resolve_real "$ROOT_IN")" || exit 44
test -d "$ROOT_REAL" || exit 44
check_no_symlink_components "$ROOT_IN" "$REL" || exit 43
if [ "$REL" = "." ]; then
  FULL="$ROOT_REAL"
else
  FULL="$ROOT_REAL/$REL"
fi
test -e "$FULL" || exit 44
TARGET_REAL="$(resolve_real "$FULL")" || exit 42
check_contained "$ROOT_REAL" "$TARGET_REAL" || exit 42
cd -- "$ROOT_REAL" || exit 44
if command -v rg >/dev/null 2>&1; then
  printf 'MS_ENGINE:rg\n'
  rg {rgFlags} -- "$PAT" "$REL" | head -n $((MAX + 1)) || true
else
  printf 'MS_ENGINE:grep\n'
  grep {grepFlags} -e "$PAT" -- "$REL" | head -n $((MAX + 1)) || true
fi
""";
    }

    public static string ExportFile(string rootPath, string relPath, long maxBytes) =>
        "set -eu\n" + ResolveHelpers + "\n" +
        $"ROOT_IN={QuoteSh(rootPath)}\nREL={QuoteSh(relPath)}\nMAX={maxBytes}\n" +
        """
ROOT_REAL="$(resolve_real "$ROOT_IN")" || exit 44
test -d "$ROOT_REAL" || exit 44
check_no_symlink_components "$ROOT_IN" "$REL" || exit 43
FULL="$ROOT_REAL/$REL"
test -e "$FULL" || exit 44
test ! -L "$FULL" || exit 43
test -f "$FULL" || exit 45
TARGET_REAL="$(resolve_real "$FULL")" || exit 42
check_contained "$ROOT_REAL" "$TARGET_REAL" || exit 42
SIZE="$(wc -c < "$TARGET_REAL" | tr -d '[:space:]')"
if [ "$SIZE" -gt "$MAX" ]; then exit 47; fi
printf 'MS_SIZE:%s\n' "$SIZE"
cat -- "$TARGET_REAL"
""";

    public static string Usage(string rootPath, int maxEntries) =>
        "set -eu\n" + ResolveHelpers + "\n" +
        $"ROOT_IN={QuoteSh(rootPath)}\nMAX={maxEntries}\n" +
        """
ROOT_REAL="$(resolve_real "$ROOT_IN")" || exit 44
test -d "$ROOT_REAL" || exit 44
if command -v python3 >/dev/null 2>&1; then
  python3 - "$ROOT_REAL" "$MAX" <<'PY'
import os, stat, sys
root, max_entries = sys.argv[1], int(sys.argv[2])
files, total, seen, cut = 0, 0, 0, False
for dp, dns, fns in os.walk(root, followlinks=False):
    for fn in fns:
        seen += 1
        if seen > max_entries:
            cut = True
            break
        p = os.path.join(dp, fn)
        try:
            st = os.lstat(p)
            if stat.S_ISREG(st.st_mode):
                files += 1
                total += st.st_size
        except OSError:
            pass
    if cut:
        break
print(f"{files}\t{total}\t{1 if cut else 0}")
PY
else
  printf '0\t0\t0\n'
fi
""";

    public static string Zip(string rootPath) =>
        "set -eu\n" + ResolveHelpers + "\n" +
        $"ROOT_IN={QuoteSh(rootPath)}\n" +
        """
ROOT_REAL="$(resolve_real "$ROOT_IN")" || exit 44
test -d "$ROOT_REAL" || exit 44
cd -- "$ROOT_REAL" || exit 44
if command -v zip >/dev/null 2>&1; then
  exec zip -q -r -y - .
elif command -v python3 >/dev/null 2>&1; then
  exec python3 -c '
import os, sys, zipfile
root = os.getcwd()
with zipfile.ZipFile(sys.stdout.buffer, "w", zipfile.ZIP_DEFLATED) as zf:
    for dp, dns, fns in os.walk(root, followlinks=False):
        for fn in fns:
            p = os.path.join(dp, fn)
            if os.path.islink(p): continue
            arc = os.path.relpath(p, root)
            zf.write(p, arc)
'
else
  exit 127
fi
""";

    public static string StartProcess(
        string rootPath,
        string stateDir,
        string procId,
        string command,
        string? name,
        string startedAtIso) =>
        "set -eu\numask 077\n" +
        $"ROOT_IN={QuoteSh(rootPath)}\nSTATE={QuoteSh(stateDir)}\nPROC_ID={QuoteSh(procId)}\n" +
        $"CMD={QuoteSh(command)}\nNAME={QuoteSh(name ?? "")}\nSTARTED={QuoteSh(startedAtIso)}\n" +
        """
test -d "$ROOT_IN" || exit 44
mkdir -p -m 700 -- "$STATE/$PROC_ID"
chmod 700 -- "$STATE" "$STATE/$PROC_ID"
PDIR="$STATE/$PROC_ID"
printf '%s' "$CMD" > "$PDIR/cmd"
printf '%s' "$NAME" > "$PDIR/name"
printf '%s' "$STARTED" > "$PDIR/started_at"
: > "$PDIR/stdout.log"
: > "$PDIR/stderr.log"
mkfifo -m 600 "$PDIR/stdin.fifo"
cd -- "$ROOT_IN" || exit 44
WRAP="$PDIR/run.sh"
cat > "$WRAP" <<'SH'
#!/bin/sh
PDIR="$1"
CMD="$2"
sh -c "$CMD" < "$PDIR/stdin.fifo" > "$PDIR/stdout.log" 2> "$PDIR/stderr.log"
EC=$?
printf '%s' "$EC" > "$PDIR/exit_code"
date -u +"%Y-%m-%dT%H:%M:%SZ" > "$PDIR/finished_at"
exit "$EC"
SH
chmod 700 "$WRAP"
if command -v setsid >/dev/null 2>&1; then
  nohup setsid sh "$WRAP" "$PDIR" "$CMD" >/dev/null 2>&1 < /dev/null &
  PID=$!
else
  nohup sh "$WRAP" "$PDIR" "$CMD" >/dev/null 2>&1 < /dev/null &
  PID=$!
fi
# Keep stdin.fifo writer open in background so child does not see immediate EOF
( exec sleep 86400 ) > "$PDIR/stdin.fifo" 2>/dev/null < /dev/null &
KEEP_PID=$!
printf '%s' "$PID" > "$PDIR/pid"
printf '%s' "$KEEP_PID" > "$PDIR/keep_pid"
printf '%s\n' "$PID"
""";

    public static string ListProcesses(string stateDir) =>
        $"STATE={QuoteSh(stateDir)}\n" +
        """
[ -d "$STATE" ] || exit 0
for PDIR in "$STATE"/*; do
  [ -d "$PDIR" ] || continue
  ID="$(basename -- "$PDIR")"
  PID="$(cat "$PDIR/pid" 2>/dev/null || echo '')"
  CMD="$(cat "$PDIR/cmd" 2>/dev/null | tr '\t\n' '  ' || echo '')"
  NAME="$(cat "$PDIR/name" 2>/dev/null | tr '\t\n' '  ' || echo '')"
  STARTED="$(cat "$PDIR/started_at" 2>/dev/null || echo '')"
  FINISHED="$(cat "$PDIR/finished_at" 2>/dev/null || echo '')"
  EC="$(cat "$PDIR/exit_code" 2>/dev/null || echo '')"
  KILLED="$(cat "$PDIR/killed" 2>/dev/null || echo '')"
  if [ -n "$PID" ] && kill -0 "$PID" 2>/dev/null; then
    STATUS="running"
  elif [ -n "$KILLED" ]; then
    STATUS="killed"
  elif [ -n "$EC" ]; then
    STATUS="exited"
  else
    STATUS="lost"
  fi
  printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$ID" "$STATUS" "$PID" "$EC" "$STARTED" "$FINISHED" "$NAME" "$CMD"
done
""";

    public static string GetProcess(string stateDir, string procId, int tailLines) =>
        $"PDIR={QuoteSh(stateDir + "/" + procId)}\nTAIL={tailLines}\n" +
        """
[ -d "$PDIR" ] || exit 44
PID="$(cat "$PDIR/pid" 2>/dev/null || echo '')"
CMD="$(cat "$PDIR/cmd" 2>/dev/null | tr '\t\n' '  ' || echo '')"
NAME="$(cat "$PDIR/name" 2>/dev/null | tr '\t\n' '  ' || echo '')"
STARTED="$(cat "$PDIR/started_at" 2>/dev/null || echo '')"
FINISHED="$(cat "$PDIR/finished_at" 2>/dev/null || echo '')"
EC="$(cat "$PDIR/exit_code" 2>/dev/null || echo '')"
KILLED="$(cat "$PDIR/killed" 2>/dev/null || echo '')"
if [ -n "$PID" ] && kill -0 "$PID" 2>/dev/null; then
  STATUS="running"
elif [ -n "$KILLED" ]; then
  STATUS="killed"
elif [ -n "$EC" ]; then
  STATUS="exited"
else
  STATUS="lost"
fi
printf 'MS_META:%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$STATUS" "$PID" "$EC" "$STARTED" "$FINISHED" "$NAME" "$CMD"
printf 'MS_STDOUT_BEGIN\n'
tail -n "$TAIL" "$PDIR/stdout.log" 2>/dev/null || true
printf '\nMS_STDOUT_END\nMS_STDERR_BEGIN\n'
tail -n "$TAIL" "$PDIR/stderr.log" 2>/dev/null || true
printf '\nMS_STDERR_END\n'
""";

    public static string SendProcessInput(string stateDir, string procId) =>
        $"PDIR={QuoteSh(stateDir + "/" + procId)}\n" +
        """
[ -d "$PDIR" ] || exit 44
PID="$(cat "$PDIR/pid" 2>/dev/null || echo '')"
if [ -z "$PID" ] || ! kill -0 "$PID" 2>/dev/null; then exit 1; fi
[ -p "$PDIR/stdin.fifo" ] || exit 1
cat > "$PDIR/stdin.fifo"
""";

    public static string KillProcess(string stateDir, string procId) =>
        $"PDIR={QuoteSh(stateDir + "/" + procId)}\n" +
        """
[ -d "$PDIR" ] || exit 44
PID="$(cat "$PDIR/pid" 2>/dev/null || echo '')"
KEEP_PID="$(cat "$PDIR/keep_pid" 2>/dev/null || echo '')"
CMD="$(cat "$PDIR/cmd" 2>/dev/null | tr '\t\n' '  ' || echo '')"
NAME="$(cat "$PDIR/name" 2>/dev/null | tr '\t\n' '  ' || echo '')"
STARTED="$(cat "$PDIR/started_at" 2>/dev/null || echo '')"
printf '1' > "$PDIR/killed"
date -u +"%Y-%m-%dT%H:%M:%SZ" > "$PDIR/finished_at"
if [ -n "$PID" ] && kill -0 "$PID" 2>/dev/null; then
  kill -TERM -- "-$PID" 2>/dev/null || kill -TERM "$PID" 2>/dev/null || true
  sleep 0.2 2>/dev/null || sleep 1
  if kill -0 "$PID" 2>/dev/null; then
    kill -KILL -- "-$PID" 2>/dev/null || kill -KILL "$PID" 2>/dev/null || true
  fi
fi
if [ -n "$KEEP_PID" ]; then
  kill -KILL "$KEEP_PID" 2>/dev/null || true
fi
FINISHED="$(cat "$PDIR/finished_at" 2>/dev/null || echo '')"
printf 'MS_META:%s\t%s\t%s\t%s\t%s\n' "$PID" "$STARTED" "$FINISHED" "$NAME" "$CMD"
""";

    public static string StopWorkspaceProcesses(string stateDir) =>
        $"STATE={QuoteSh(stateDir)}\n" +
        """
[ -d "$STATE" ] || exit 0
for PDIR in "$STATE"/*; do
  [ -d "$PDIR" ] || continue
  PID="$(cat "$PDIR/pid" 2>/dev/null || echo '')"
  KEEP_PID="$(cat "$PDIR/keep_pid" 2>/dev/null || echo '')"
  if [ -n "$PID" ] && kill -0 "$PID" 2>/dev/null; then
    kill -TERM -- "-$PID" 2>/dev/null || kill -TERM "$PID" 2>/dev/null || true
    kill -KILL -- "-$PID" 2>/dev/null || kill -KILL "$PID" 2>/dev/null || true
  fi
  if [ -n "$KEEP_PID" ]; then
    kill -KILL "$KEEP_PID" 2>/dev/null || true
  fi
done
rm -rf -- "$STATE"
""";
}
