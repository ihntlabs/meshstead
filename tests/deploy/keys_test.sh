#!/usr/bin/env bash
# Runs the real deploy/keys.sh against temp directories, with `install` replaced by a stub on PATH that logs its arguments
# and then makes the folder or copies the file with the mode asked for but no change of owner, and proves what init and
# restore make, refuse and print; then checks that the backup never names the key and compose mounts it on its own.
#   bash tests/deploy/keys_test.sh        (exit 0 when every check passes)
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
fail=0
checks=0

ok() { checks=$((checks + 1)); }
bad() { checks=$((checks + 1)); fail=$((fail + 1)); echo "FAIL: $*" >&2; }

mkdir -p "$tmp/bin"
cat > "$tmp/bin/install" <<'STUB'
#!/usr/bin/env bash
echo "install $*" >> "$STUB_LOG"
dir=0 mode=""
args=()
while (( $# )); do
  case "$1" in
    -d) dir=1 ;;
    -m) mode="$2"; shift ;;
    -o|-g) shift ;;
    *) args+=("$1") ;;
  esac
  shift
done
if (( dir )); then
  mkdir -p "${args[@]}" && { [[ -z "$mode" ]] || chmod "$mode" "${args[@]}"; }
else
  rm -f "${args[1]}" && cp "${args[0]}" "${args[1]}" && { [[ -z "$mode" ]] || chmod "$mode" "${args[1]}"; }
fi
STUB
# mv and mktemp log their arguments and run the real command. mktemp, when KILL_AT_MKTEMP=n is set, sends SIGTERM to the
# script that ran it right after its n-th call made a file (an interrupt between the script's temporary files).
real_mv="$(command -v mv)" real_mktemp="$(command -v mktemp)"
cat > "$tmp/bin/mv" <<STUB
#!/usr/bin/env bash
echo "mv \$*" >> "\$STUB_LOG"
exec "$real_mv" "\$@"
STUB
cat > "$tmp/bin/mktemp" <<STUB
#!/usr/bin/env bash
made="\$("$real_mktemp" "\$@")" || exit
echo "\$made"
count=\$(( \$(cat "\$STUB_LOG.mktemp" 2>/dev/null || echo 0) + 1 ))
echo "\$count" > "\$STUB_LOG.mktemp"
if [[ -n "\${KILL_AT_MKTEMP:-}" && "\$count" == "\$KILL_AT_MKTEMP" ]]; then kill -TERM "\$PPID"; sleep 1; fi
STUB
chmod +x "$tmp/bin/install" "$tmp/bin/mv" "$tmp/bin/mktemp"
export STUB_LOG="$tmp/stub.log"
export PATH="$tmp/bin:$PATH"

# A copy of the script beside no .env of the machine's own.
mkdir -p "$tmp/deploy"
cp "$root/deploy/keys.sh" "$root/deploy/env-file.sh" "$tmp/deploy/"

# <key dir or UNSET> <uid or UNSET> <args...>: runs the real script with stdin from $STDIN (empty unless set); its output
# is in $tmp/out (stdout) and $tmp/err (stderr), and it returns the script's exit code.
run_keys() {
  local dir="$1" uid="$2"
  shift 2
  : > "$STUB_LOG"; rm -f "$STUB_LOG.mktemp"
  local -a env=(env -u MESHSTEAD_KEY_DIR -u MESHSTEAD_CORE_UID)
  [[ "$dir" == UNSET ]] || env+=("MESHSTEAD_KEY_DIR=$dir")
  [[ "$uid" == UNSET ]] || env+=("MESHSTEAD_CORE_UID=$uid")
  printf '%s' "${STDIN:-}" | "${env[@]}" bash "$tmp/deploy/keys.sh" "$@" > "$tmp/out" 2> "$tmp/err"
}

# The recovery key from init's output: the one line of 14 groups of four base32 characters (13 for the key, 1 to check it).
recovery() { grep -E '^  ([A-Z2-7]{4} ){13}[A-Z2-7]{4}$' "$tmp/out"; }

# A key known in advance, the bytes 00 to 1f, and its recovery key: the base32 of the bytes, then the first four base32
# characters of their SHA-256 (computed outside the script under test, with Python's base64 and hashlib).
golden_hex="000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f"
golden="AAAQ EAYE AUDA OCAJ BIFQ YDIO B4IB CEQT CQKR MFYY DENB WHA5 DYPQ MMG4"
typo_sentence='That recovery key has a typo: check it against the copy you printed.'

restart_line='Now restart core: docker compose restart core'

# --- init: a 32-byte owner-only file, owned by the core's uid, and the recovery key printed once -----------------------------
keys="$tmp/k1/keys"
if run_keys "$keys" UNSET init; then ok; else bad "init failed: $(cat "$tmp/out" "$tmp/err")"; fi
[[ -f "$keys/kek" && "$(stat -c %s "$keys/kek")" == 32 ]] && ok || bad "init did not make a 32-byte key"
[[ "$(stat -c %a "$keys/kek")" == 400 ]] && ok || bad "init's key is not mode 0400: $(stat -c %a "$keys/kek" 2>&1)"
[[ "$(stat -c %a "$keys")" == 700 ]] && ok || bad "init's key folder is not mode 0700: $(stat -c %a "$keys" 2>&1)"
grep -Eq "^install -d -m 0700 -o 1654 -g 1654 $keys\$" "$STUB_LOG" && ok || bad "init did not make the folder owned by 1654: $(cat "$STUB_LOG")"
grep -Eq "^install -m 0400 -o 1654 -g 1654 .+ $keys/\\.kek\\.[A-Za-z0-9]+\$" "$STUB_LOG" && ok || bad "init did not install the key owned by 1654: $(cat "$STUB_LOG")"
# The key is renamed into place, never written where core reads it.
! grep -v '^mv ' "$STUB_LOG" | grep -Eq " $keys/kek\$" && ok || bad "init wrote the key file in place: $(cat "$STUB_LOG")"
grep -Eq "^mv -f $keys/\\.kek\\.[A-Za-z0-9]+ $keys/kek\$" "$STUB_LOG" && ok || bad "init did not rename the key into place: $(cat "$STUB_LOG")"
[[ "$(recovery | wc -l)" == 1 ]] && ok || bad "init did not print one recovery key of 14 groups: $(cat "$tmp/out")"
grep -qxF "$restart_line" "$tmp/out" && ok || bad "init did not print the restart line: $(cat "$tmp/out")"
[[ "$(ls -A "$keys")" == kek ]] && ok || bad "init left something beside the key: $(ls -A "$keys")"
first_recovery="$(recovery)"
first_bytes="$(od -An -tx1 "$keys/kek" | tr -d ' \n')"
# The printed key's first 13 groups are the file's bytes in base32, no more and no less.
[[ "$(printf '%s====' "$(tr -d ' ' <<< "$first_recovery" | cut -c1-52)" | base32 -d | od -An -tx1 | tr -d ' \n')" == "$first_bytes" ]] \
  && ok || bad "the recovery key is not the key's bytes in base32"

# Two inits make two different keys.
run_keys "$tmp/k1b/keys" UNSET init || bad "a second fresh init failed: $(cat "$tmp/err")"
[[ "$(od -An -tx1 "$tmp/k1b/keys/kek" | tr -d ' \n')" != "$first_bytes" ]] && ok || bad "two inits made the same key"

# --- a second init refuses, prints no key, and leaves the file byte-identical --------------------------------------------------
cp "$keys/kek" "$tmp/kek.before"
if run_keys "$keys" UNSET init; then bad "a second init did not refuse"; else ok; fi
cmp -s "$keys/kek" "$tmp/kek.before" && ok || bad "a second init changed the key"
[[ -z "$(recovery)" ]] && ok || bad "a second init printed a recovery key"
[[ ! -s "$STUB_LOG" ]] && ok || bad "a second init installed something: $(cat "$STUB_LOG")"

# --- the core's uid from deploy/.env, and the environment over it ------------------------------------------------------------
printf 'POSTGRES_PASSWORD=x\nMESHSTEAD_CORE_UID=2000\n' > "$tmp/deploy/.env"
run_keys "$tmp/k2/keys" UNSET init || bad "init with MESHSTEAD_CORE_UID in deploy/.env failed: $(cat "$tmp/err")"
grep -Eq "^install -d -m 0700 -o 2000 -g 2000 $tmp/k2/keys\$" "$STUB_LOG" && grep -Eq "^install -m 0400 -o 2000 -g 2000 " "$STUB_LOG" \
  && ok || bad "init did not take MESHSTEAD_CORE_UID=2000 from deploy/.env: $(cat "$STUB_LOG")"
run_keys "$tmp/k3/keys" 3000 init || bad "init with MESHSTEAD_CORE_UID in the environment failed: $(cat "$tmp/err")"
grep -Eq "^install -d -m 0700 -o 3000 -g 3000 " "$STUB_LOG" && ok || bad "the environment's MESHSTEAD_CORE_UID did not win over deploy/.env: $(cat "$STUB_LOG")"
# The key folder from deploy/.env.
printf 'MESHSTEAD_KEY_DIR="%s"  # where the key lives\n' "$tmp/k4/keys" > "$tmp/deploy/.env"
run_keys UNSET UNSET init || bad "init with MESHSTEAD_KEY_DIR in deploy/.env failed: $(cat "$tmp/err")"
[[ -f "$tmp/k4/keys/kek" ]] && ok || bad "init did not take MESHSTEAD_KEY_DIR from deploy/.env"
rm -f "$tmp/deploy/.env"
# A uid that is not a number is refused, and nothing is made.
if run_keys "$tmp/k5/keys" "app" init; then bad "init accepted MESHSTEAD_CORE_UID=app"; else ok; fi
[[ ! -e "$tmp/k5" && ! -s "$STUB_LOG" ]] && ok || bad "init made something for MESHSTEAD_CORE_UID=app"

# --- restore: the printed text gives back identical bytes, owned by the core's uid --------------------------------------------
STDIN="$first_recovery"$'\n'
if run_keys "$tmp/r1/keys" UNSET restore; then ok; else bad "restore failed: $(cat "$tmp/out" "$tmp/err")"; fi
cmp -s "$tmp/r1/keys/kek" "$keys/kek" && ok || bad "restore did not give back the same bytes"
[[ "$(stat -c %a "$tmp/r1/keys/kek")" == 400 ]] && ok || bad "the restored key is not mode 0400"
grep -Eq "^install -d -m 0700 -o 1654 -g 1654 $tmp/r1/keys\$" "$STUB_LOG" && grep -Eq "^install -m 0400 -o 1654 -g 1654 .+ $tmp/r1/keys/\\.kek\\.[A-Za-z0-9]+\$" "$STUB_LOG" \
  && ok || bad "restore did not install the folder and key owned by 1654: $(cat "$STUB_LOG")"
grep -qxF "$restart_line" "$tmp/out" && ok || bad "restore did not print the restart line: $(cat "$tmp/out")"
! grep -qF "$(tr -d ' ' <<< "$first_recovery" | cut -c1-12)" "$tmp/out" "$tmp/err" && ok || bad "restore printed the key back"
[[ "$(ls -A "$tmp/r1/keys")" == kek ]] && ok || bad "restore left something beside the key: $(ls -A "$tmp/r1/keys")"
# Typed in lower case, with dashes, on two lines, and with its padding: the same key.
STDIN="$(tr 'A-Z ' 'a-z-' <<< "$first_recovery" | cut -c1-30)"$'\n'"$(tr 'A-Z ' 'a-z-' <<< "$first_recovery" | cut -c31-)====="$'\n'
run_keys "$tmp/r2/keys" UNSET restore && cmp -s "$tmp/r2/keys/kek" "$keys/kek" && ok || bad "restore did not read a lower-case, dashed key: $(cat "$tmp/err")"

# --- the recovery key's format is pinned, and a typo in any one character is caught -------------------------------------------
STDIN="$golden"$'\n'
run_keys "$tmp/g/keys" UNSET restore || bad "restore refused the known recovery key: $(cat "$tmp/err")"
[[ "$(od -An -tx1 "$tmp/g/keys/kek" 2>/dev/null | tr -d ' \n')" == "$golden_hex" ]] && ok || bad "the known recovery key did not give the bytes 00 to 1f"
alphabet=ABCDEFGHIJKLMNOPQRSTUVWXYZ234567
golden_text="${golden// /}"
for (( i = 0; i < ${#golden_text}; i++ )); do
  # Each character in turn becomes the next one in the alphabet: still a well-formed recovery key, one typo off.
  c="${golden_text:i:1}"; rest="${alphabet#*"$c"}"; next="${rest:0:1}"; next="${next:-A}"
  STDIN="${golden_text:0:i}$next${golden_text:i+1}"$'\n'
  if run_keys "$tmp/t/keys" UNSET restore; then bad "restore accepted a typo at character $((i + 1))"; else ok; fi
  grep -qxF "$typo_sentence" "$tmp/err" && ok || bad "a typo at character $((i + 1)) was not called a typo: $(cat "$tmp/err")"
  [[ ! -e "$tmp/t/keys/kek" ]] && ok || bad "restore wrote a key with a typo at character $((i + 1))"
  rm -rf "$tmp/t"
done
STDIN=""

# --- restore refuses an existing key unless --replace -------------------------------------------------------------------------
other="$(STDIN='' run_keys "$tmp/o/keys" UNSET init; recovery)"
rm -f "$tmp/kek.before"; cp "$tmp/r1/keys/kek" "$tmp/kek.before"
STDIN="$other"$'\n'
if run_keys "$tmp/r1/keys" UNSET restore; then bad "restore over an existing key did not refuse"; else ok; fi
cmp -s "$tmp/r1/keys/kek" "$tmp/kek.before" && ok || bad "a refused restore changed the key"
run_keys "$tmp/r1/keys" UNSET restore --replace || bad "restore --replace failed: $(cat "$tmp/err")"
cmp -s "$tmp/r1/keys/kek" "$tmp/o/keys/kek" && ok || bad "restore --replace did not write the other key"
# The key it replaced is kept beside it, owner-only, owned by the core's uid, and the output says where.
cmp -s "$tmp/r1/keys/kek.replaced" "$tmp/kek.before" && ok || bad "restore --replace did not keep the old key as kek.replaced"
[[ "$(stat -c %a "$tmp/r1/keys/kek.replaced" 2>&1)" == 600 ]] && ok || bad "kek.replaced is not mode 0600: $(stat -c %a "$tmp/r1/keys/kek.replaced" 2>&1)"
grep -Eq "^install -m 0600 -o 1654 -g 1654 $tmp/r1/keys/kek $tmp/r1/keys/kek.replaced\$" "$STUB_LOG" && ok || bad "kek.replaced was not installed owned by 1654: $(cat "$STUB_LOG")"
grep -qF "$tmp/r1/keys/kek.replaced" "$tmp/out" && ok || bad "restore --replace did not say where the old key is: $(cat "$tmp/out")"
# The new key is renamed over the old one, never written where core reads it, so there is no moment without a key.
! grep -v '^mv ' "$STUB_LOG" | grep -Eq " $tmp/r1/keys/kek\$" && ok || bad "restore --replace wrote the key file in place: $(cat "$STUB_LOG")"
grep -Eq "^mv -f $tmp/r1/keys/\\.kek\\.[A-Za-z0-9]+ $tmp/r1/keys/kek\$" "$STUB_LOG" && ok || bad "restore --replace did not rename the key into place: $(cat "$STUB_LOG")"
[[ "$(ls -A "$tmp/r1/keys" | tr '\n' ' ')" == "kek kek.replaced " ]] && ok || bad "restore --replace left something else: $(ls -A "$tmp/r1/keys")"

# --- restore refuses the key on the command line, and anything that is not a key ----------------------------------------------
STDIN=""
if run_keys "$tmp/r3/keys" UNSET restore "$(tr -d ' ' <<< "$first_recovery")"; then bad "restore took the key as an argument"; else ok; fi
[[ ! -e "$tmp/r3/keys/kek" && ! -s "$STUB_LOG" ]] && ok || bad "restore with the key as an argument wrote something"
grep -q 'stdin' "$tmp/err" && ok || bad "the argument refusal does not say to give it on stdin: $(cat "$tmp/err")"
for text in "" "ABCD" "$(tr -d ' ' <<< "$first_recovery")A" "$(tr -d ' ' <<< "$first_recovery" | cut -c2-)" "$(tr -d ' ' <<< "$first_recovery" | sed 's/^./1/')"; do
  STDIN="$text"$'\n'
  if run_keys "$tmp/r4/keys" UNSET restore; then bad "restore accepted '$text'"; else ok; fi
  [[ ! -e "$tmp/r4/keys/kek" ]] && ok || bad "restore wrote a key from '$text'"
  rm -rf "$tmp/r4"
done
# A recovery key of 13 groups (the key with no check group) is not a recovery key: none was ever printed.
STDIN="${golden:0:64}"$'\n'
if run_keys "$tmp/r5/keys" UNSET restore; then bad "restore accepted a 13-group key with no check group"; else ok; fi
grep -qxF "That is not a recovery key: it is 14 groups of four letters A-Z and digits 2-7. Nothing was changed." "$tmp/err" \
  && ok || bad "the 13-group refusal is not the plain sentence: $(cat "$tmp/err")"
[[ ! -e "$tmp/r5/keys/kek" ]] && ok || bad "restore wrote a key from 13 groups"
STDIN=""

# --- temporary files: a stale one from a killed run is removed, and an interrupt between the two leaves none --------------------
for command in init restore; do
  mkdir -p "$tmp/s-$command/keys"
  printf 'stale key bytes' > "$tmp/s-$command/keys/.kek.Stale1"
  STDIN=""; [[ "$command" == restore ]] && STDIN="$golden"$'\n'
  run_keys "$tmp/s-$command/keys" UNSET "$command" || bad "$command beside a stale temporary file failed: $(cat "$tmp/err")"
  [[ "$(ls -A "$tmp/s-$command/keys")" == kek ]] && ok || bad "$command left a stale temporary file: $(ls -A "$tmp/s-$command/keys")"
done
STDIN=""
for at in 1 2; do
  KILL_AT_MKTEMP=$at run_keys "$tmp/i-$at/keys" UNSET init && bad "init was not interrupted at mktemp $at"
  [[ -z "$(ls -A "$tmp/i-$at/keys" 2>/dev/null)" ]] && ok || bad "an interrupt after mktemp $at left: $(ls -A "$tmp/i-$at/keys")"
done

# --- a key folder that is not an absolute path is refused, from the environment or deploy/.env --------------------------------
mkdir -p "$tmp/cwd"
for where in environment file; do
  if [[ "$where" == file ]]; then printf 'MESHSTEAD_KEY_DIR=relative/keys\n' > "$tmp/deploy/.env"; fi
  folder=UNSET; [[ "$where" == environment ]] && folder=relative/keys
  if (cd "$tmp/cwd" && run_keys "$folder" UNSET init); then bad "init took a relative MESHSTEAD_KEY_DIR from the $where"; else ok; fi
  grep -q 'absolute' "$tmp/err" && ok || bad "the relative-folder refusal does not say absolute: $(cat "$tmp/err")"
  [[ -z "$(ls -A "$tmp/cwd")" && ! -s "$STUB_LOG" ]] && ok || bad "init made something for a relative MESHSTEAD_KEY_DIR from the $where"
  rm -f "$tmp/deploy/.env"
done

# --- on a terminal: one line, not shown, and the terminal given back however restore ends -------------------------------------
if command -v script > /dev/null; then
  ks="$tmp/deploy/keys.sh"
  # <name> <inner script> <keystrokes...>: runs the inner script on a terminal of its own (util-linux script). Once the
  # prompt is on the screen, each keystroke argument is typed half a second apart, and the terminal is then kept open for
  # longer than the run may take (so a read that waited for the end of input would be stopped by the timeout). The
  # transcript is in $tmp/tty-<name>.out.
  on_terminal() {
    local name="$1" inner="$2" out; out="$tmp/tty-$1.out"; shift 2
    printf '%s\n' "$inner" > "$tmp/tty-$name.sh"
    : > "$out"
    { for _ in $(seq 100); do grep -q 'Paste the recovery key' "$out" && break; sleep 0.1; done
      for keys in "$@"; do sleep 0.5; printf '%b' "$keys"; done; sleep 12; } \
      | env -u MESHSTEAD_CORE_UID MESHSTEAD_KEY_DIR="$tmp/tty-$name/keys" timeout 10 script -qfec "bash $tmp/tty-$name.sh" /dev/null > "$out" 2>&1
  }
  # The key typed on one line and Enter: read without waiting for the end of input, and not shown as it is typed.
  on_terminal line "bash $ks restore" "$golden\n"
  [[ "$(od -An -tx1 "$tmp/tty-line/keys/kek" 2>/dev/null | tr -d ' \n')" == "$golden_hex" ]] && ok || bad "restore on a terminal did not finish after one line: $(cat "$tmp/tty-line.out")"
  ! grep -qF "${golden:0:14}" "$tmp/tty-line.out" && ok || bad "restore on a terminal showed the key as it was typed: $(cat "$tmp/tty-line.out")"
  # A key typed over two lines: refused, and told it goes on one line.
  on_terminal two-lines "bash $ks restore" "${golden:0:30}\n" "${golden:30}\n"
  grep -qF "Paste it on one line." "$tmp/tty-two-lines.out" && ok || bad "a key over two lines was not told to go on one line: $(cat "$tmp/tty-two-lines.out")"
  [[ ! -e "$tmp/tty-two-lines/keys/kek" ]] && ok || bad "a key over two lines was written"
  # Echo is back after Ctrl-C, Ctrl-D and SIGTERM at the prompt (set -m: the keystroke reaches restore alone, and the
  # shell around it lives on to ask the terminal).
  echo_state="stty -a | tr ' ;' '\n\n' | grep -qx -- -echo && echo ECHO-IS-OFF || echo ECHO-IS-ON"
  on_terminal ctrl-c $'set -m\n'"bash $ks restore"$'\n'"$echo_state" '\003'
  on_terminal ctrl-d $'set -m\n'"bash $ks restore"$'\n'"$echo_state" '\004'
  on_terminal sigterm $'set -m\n'"( until grep -q 'Paste the recovery key' $tmp/tty-sigterm.out; do sleep 0.1; done; sleep 0.5; kill -TERM \"\$(cat $tmp/ks.pid)\" ) &"$'\n'"bash -c 'echo \$\$ > $tmp/ks.pid; exec bash $ks restore'"$'\n'"$echo_state"
  for how in ctrl-c ctrl-d sigterm; do
    grep -q 'Paste the recovery key' "$tmp/tty-$how.out" && grep -q 'ECHO-IS-ON' "$tmp/tty-$how.out" \
      && ok || bad "echo was not given back after $how at the prompt: $(cat "$tmp/tty-$how.out")"
    [[ ! -e "$tmp/tty-$how/keys/kek" ]] && ok || bad "restore wrote a key after $how"
  done
else
  echo "script (util-linux) not available: the terminal check was skipped" >&2
fi

# --- no command, or another one, is refused ------------------------------------------------------------------------------------
for args in "" "show" "init extra"; do
  # shellcheck disable=SC2086
  if run_keys "$tmp/u/keys" UNSET $args; then bad "keys.sh '$args' did not refuse"; else ok; fi
  [[ ! -e "$tmp/u" ]] && ok || bad "keys.sh '$args' made something"
done

# --- the backup never names the key, and compose mounts it on its own, read-only -----------------------------------------------
for name in /etc/meshstead/keys MESHSTEAD_KEY_DIR /run/meshstead-keys kek; do
  ! grep -qF "$name" "$root/deploy/backup.sh" && ok || bad "backup.sh names $name"
done
mount_line="$(grep -E '^[[:space:]]*-[[:space:]].*:/run/meshstead-keys' "$root/deploy/compose.yaml")"
[[ "$(wc -l <<< "$mount_line")" == 1 ]] && ok || bad "compose.yaml does not mount /run/meshstead-keys exactly once"
grep -Eq '^[[:space:]]*- \$\{MESHSTEAD_KEY_DIR:-/etc/meshstead/keys\}:/run/meshstead-keys:ro$' <<< "$mount_line" \
  && ok || bad "compose.yaml's key mount is not the host key folder, read-only: $mount_line"
! grep -Eq 'core-data:/run/meshstead-keys|core-data:/run' "$root/deploy/compose.yaml" && ok || bad "compose.yaml mounts the data volume at the key folder"
! grep -Eq ':/data/' <<< "$mount_line" && ok || bad "compose.yaml mounts the key under /data"

# --- the script parses ----------------------------------------------------------------------------------------------------------
bash -n "$root/deploy/keys.sh" && ok || bad "bash -n keys.sh"

if (( fail == 0 )); then echo "keys_test: $checks checks passed"; else echo "keys_test: $fail of $checks checks FAILED" >&2; exit 1; fi
