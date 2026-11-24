#!/bin/sh
# The workspace's gh wrapper (deploy/workspace/gh), with a stub in place of the real gh: what it runs, with which settings, and when it
# refuses. Run from anywhere: sh tests/deploy/gh_wrapper_test.sh. No network, no account, nothing outside a temporary folder.
set -u
here=$(cd "$(dirname "$0")" && pwd)
wrapper=$here/../../deploy/workspace/gh
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
fails=0 rows=0
REFUSAL="GitHub isn't available to this command. The person you're answering may not have connected it (Settings > Connections), or this message can't use it. Don't ask for a token here."
SOCKET='http_unix_socket: /run/meshstead/egress.sock'

# The real gh: it prints what it was given. Arguments are printed one per line in brackets, so a space or a newline in one shows.
cat > "$work/real" <<'STUB'
#!/bin/sh
echo "ran"
echo "token=${GH_TOKEN-unset} gtoken=${GITHUB_TOKEN-unset} config=${GH_CONFIG_DIR-unset} notifier=${GH_NO_UPDATE_NOTIFIER-unset} telemetry=${GH_TELEMETRY-unset}"
for a in "$@"; do printf '[%s]\n' "$a"; done
exit "${STUB_EXIT:-0}"
STUB
chmod 0755 "$work/real"
if [ -f "$wrapper" ]; then sed "s#/usr/local/libexec/meshstead/gh#$work/real#g" "$wrapper" > "$work/gh"; chmod 0755 "$work/gh"; fi

# run NAME [VAR=value ...] -- ARGS: the wrapper in a clean environment with a home of its own ($home), its stdout in $out, stderr in $err.
run() {
  name=$1; shift
  home=$work/home-$rows
  mkdir -p "$home"
  set_home=HOME=$home
  vars=
  : > "$work/env"
  while [ $# -gt 0 ] && [ "$1" != -- ]; do printf '%s\n' "$1" >> "$work/env"; shift; done
  [ $# -gt 0 ] && shift
  [ -n "${prepare:-}" ] && (HOME=$home; export HOME; eval "$prepare")
  out=$work/out err=$work/err
  env_args=$(sed "s#@HOME@#$home#g" "$work/env")
  # No value in these rows holds white space, so the words are the variables.
  # shellcheck disable=SC2086
  env -i PATH="$PATH" "$set_home" $env_args sh "$work/gh" "$@" > "$out" 2> "$err"
  code=$?
  rows=$((rows + 1))
}
fail() { fails=$((fails + 1)); printf 'FAIL %s: %s\n' "$name" "$1"; sed 's/^/   out: /' "$out"; sed 's/^/   err: /' "$err"; }
is() { [ "$2" = "$3" ] || fail "$1: expected '$3', got '$2'"; }
line() { sed -n "$1p" "$out"; }
untouched() {   # what was run, with the caller's own settings ($1: the whole settings line)
  is "exit" "$code" 0; is "ran" "$(line 1)" ran; is "settings" "$(line 2)" "$1"; is "stderr" "$(cat "$err")" ""
}
refused() { is "exit" "$code" 4; is "stdout" "$(cat "$out")" ""; is "stderr" "$(cat "$err")" "$REFUSAL"; }
connected() {
  is "exit" "$code" 0
  is "settings" "$(line 2)" "token=meshstead-placeholder gtoken=unset config=$home/.cache/meshstead-gh notifier=1 telemetry=false"
  is "stderr" "$(cat "$err")" ""
  is "the socket line" "$(grep -c -x "$SOCKET" "$home/.cache/meshstead-gh/config.yml")" 1
  is "socket lines" "$(grep -c '^http_unix_socket' "$home/.cache/meshstead-gh/config.yml")" 1
}
SIGNED=MESHSTEAD_SIGNED_HOSTS=api.github.com,uploads.github.com
PLAIN="token=unset gtoken=unset config=unset notifier=unset telemetry=unset"
prepare=

# 1. The caller's own token: untouched, connected or not.
run "GH_TOKEN, not connected" GH_TOKEN=mine -- pr list; untouched "token=mine gtoken=unset config=unset notifier=unset telemetry=unset"
run "GH_TOKEN, connected" GH_TOKEN=mine $SIGNED -- pr list; untouched "token=mine gtoken=unset config=unset notifier=unset telemetry=unset"
run "GITHUB_TOKEN, not connected" GITHUB_TOKEN=mine -- pr list; untouched "token=unset gtoken=mine config=unset notifier=unset telemetry=unset"
run "GITHUB_TOKEN, connected" GITHUB_TOKEN=mine $SIGNED -- pr list; untouched "token=unset gtoken=mine config=unset notifier=unset telemetry=unset"
run "an empty token is none" GH_TOKEN= GITHUB_TOKEN= -- pr list; refused

# 2. Connected: the placeholder, and a config folder that names the socket.
run "connected" $SIGNED -- pr list --limit 5; connected; is "arguments" "$(sed -n '3,$p' "$out" | tr '\n' ' ')" "[pr] [list] [--limit] [5] "
run "connected, the host last" MESHSTEAD_SIGNED_HOSTS=uploads.github.com,api.github.com -- pr list; connected
run "connected, the host alone" MESHSTEAD_SIGNED_HOSTS=api.github.com -- auth status; connected
is "the folder's mode" "$(stat -c %a "$home/.cache/meshstead-gh")" 700
prepare='mkdir -p "$HOME/.config/gh"; echo "github.com: {oauth_token: x}" > "$HOME/.config/gh/hosts.yml"'
run "connected, with a stored login" $SIGNED -- pr list; connected
prepare='mkdir -p "$HOME/.cache/meshstead-gh"; printf "editor: vim\nhttp_unix_socket: /tmp/elsewhere.sock\npager: cat\n" > "$HOME/.cache/meshstead-gh/config.yml"'
run "connected, the line differs" $SIGNED -- pr list; connected
is "other lines" "$(grep -v '^http_unix_socket' "$home/.cache/meshstead-gh/config.yml" | tr '\n' ' ')" "editor: vim pager: cat "
prepare='mkdir -p "$HOME/.cache/meshstead-gh"; printf "editor: vim\n" > "$HOME/.cache/meshstead-gh/config.yml"'
run "connected, the line is gone" $SIGNED -- pr list; connected
is "other lines" "$(grep -v '^http_unix_socket' "$home/.cache/meshstead-gh/config.yml" | tr '\n' ' ')" "editor: vim "
prepare='mkdir -p "$HOME/.cache/meshstead-gh"; printf "editor: vim" > "$HOME/.cache/meshstead-gh/config.yml"'
run "connected, a last line with no end" $SIGNED -- pr list; connected
is "other lines" "$(grep -v '^http_unix_socket' "$home/.cache/meshstead-gh/config.yml" | tr '\n' ' ')" "editor: vim "
prepare='mkdir -p "$HOME/.cache/meshstead-gh"; printf "editor: vim\nhttp_unix_socket: /run/meshstead/egress.sock\n" > "$HOME/.cache/meshstead-gh/config.yml"; touch -d 2001-01-01 "$HOME/.cache/meshstead-gh/config.yml"'
run "connected, already right" $SIGNED -- pr list; connected
is "left as it was" "$(stat -c %Y "$home/.cache/meshstead-gh/config.yml")" "$(date -d 2001-01-01 +%s)"
prepare=
run "connected, the real gh fails" $SIGNED STUB_EXIT=7 -- pr list; is "exit" "$code" 7
prepare='mkdir -p "$HOME/.cache"; : > "$HOME/.cache/meshstead-gh"'
run "connected, the folder cannot be made" $SIGNED -- pr list; is "exit" "$code" 1; is "stdout" "$(cat "$out")" ""
is "stderr" "$(tail -n 1 "$err")" "gh's settings folder $home/.cache/meshstead-gh can't be used."
prepare=

# 3. Not connected, with a login of the caller's own: untouched.
prepare='mkdir -p "$HOME/.config/gh"; echo "github.com: {oauth_token: x}" > "$HOME/.config/gh/hosts.yml"'
run "a stored login" -- pr list; untouched "$PLAIN"
run "a stored login, another host signed" MESHSTEAD_SIGNED_HOSTS=api.example.com -- pr list; untouched "$PLAIN"
prepare='mkdir -p "$HOME/own"; echo "github.com: {oauth_token: x}" > "$HOME/own/hosts.yml"'
run "a stored login in GH_CONFIG_DIR" GH_CONFIG_DIR=@HOME@/own -- pr list; untouched "token=unset gtoken=unset config=$home/own notifier=unset telemetry=unset"
run "a login elsewhere than GH_CONFIG_DIR" GH_CONFIG_DIR=@HOME@/none -- pr list; refused
prepare='mkdir -p "$HOME/xdg/gh"; echo "github.com: {oauth_token: x}" > "$HOME/xdg/gh/hosts.yml"'
run "a stored login in XDG_CONFIG_HOME" XDG_CONFIG_HOME=@HOME@/xdg -- pr list; untouched "$PLAIN"
prepare='mkdir -p "$HOME/.config/gh"; : > "$HOME/.config/gh/hosts.yml"'
run "an empty hosts.yml is no login" -- pr list; refused
prepare=

# 4. Not connected, a command that needs no account: untouched.
for c in --version version help --help auth config alias completion; do
  run "needs no account: $c" -- $c more; untouched "$PLAIN"
done
run "no arguments" --; untouched "$PLAIN"

# 5. Not connected, anything else: refused.
run "not connected" -- pr list; refused
run "not connected, api" -- api user; refused
run "a command that only holds such a word" -- pr list --help; refused
run "an empty variable" MESHSTEAD_SIGNED_HOSTS= -- pr list; refused

# 6. A host that only looks like it; arguments as they came.
run "a host that only starts the same" MESHSTEAD_SIGNED_HOSTS=api.github.com.evil.example -- pr list; refused
run "a host that only ends the same" MESHSTEAD_SIGNED_HOSTS=evil-api.github.com -- pr list; refused
run "uploads alone" MESHSTEAD_SIGNED_HOSTS=uploads.github.com -- pr list; refused
nl='a
b'
run "arguments with spaces and newlines" $SIGNED -- pr create --title "two  words" --body "$nl" "" '*' '$HOME'
is "arguments" "$(sed -n '3,$p' "$out")" "$(printf '[pr]\n[create]\n[--title]\n[two  words]\n[--body]\n[a\nb]\n[]\n[*]\n[$HOME]')"

if [ "$fails" -eq 0 ]; then echo "gh wrapper: $rows rows, all pass"; else echo "gh wrapper: $fails failures in $rows rows"; exit 1; fi
