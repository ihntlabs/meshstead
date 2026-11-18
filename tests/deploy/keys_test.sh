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
chmod +x "$tmp/bin/install"
export STUB_LOG="$tmp/stub.log"
export PATH="$tmp/bin:$PATH"

# A copy of the script beside no .env of the machine's own.
mkdir -p "$tmp/deploy"
cp "$root/deploy/keys.sh" "$tmp/deploy/"

# <key dir or UNSET> <uid or UNSET> <args...>: runs the real script with stdin from $STDIN (empty unless set); its output
# is in $tmp/out (stdout) and $tmp/err (stderr), and it returns the script's exit code.
run_keys() {
  local dir="$1" uid="$2"
  shift 2
  : > "$STUB_LOG"
  local -a env=(env -u MESHSTEAD_KEY_DIR -u MESHSTEAD_CORE_UID)
  [[ "$dir" == UNSET ]] || env+=("MESHSTEAD_KEY_DIR=$dir")
  [[ "$uid" == UNSET ]] || env+=("MESHSTEAD_CORE_UID=$uid")
  printf '%s' "${STDIN:-}" | "${env[@]}" bash "$tmp/deploy/keys.sh" "$@" > "$tmp/out" 2> "$tmp/err"
}

# The recovery key from init's output: the one line of 13 groups of four base32 characters.
recovery() { grep -E '^  ([A-Z2-7]{4} ){12}[A-Z2-7]{4}$' "$tmp/out"; }

restart_line='Now restart core: docker compose restart core'

# --- init: a 32-byte owner-only file, owned by the core's uid, and the recovery key printed once -----------------------------
keys="$tmp/k1/keys"
if run_keys "$keys" UNSET init; then ok; else bad "init failed: $(cat "$tmp/out" "$tmp/err")"; fi
[[ -f "$keys/kek" && "$(stat -c %s "$keys/kek")" == 32 ]] && ok || bad "init did not make a 32-byte key"
[[ "$(stat -c %a "$keys/kek")" == 400 ]] && ok || bad "init's key is not mode 0400: $(stat -c %a "$keys/kek" 2>&1)"
[[ "$(stat -c %a "$keys")" == 700 ]] && ok || bad "init's key folder is not mode 0700: $(stat -c %a "$keys" 2>&1)"
grep -Eq "^install -d -m 0700 -o 1654 -g 1654 $keys\$" "$STUB_LOG" && ok || bad "init did not make the folder owned by 1654: $(cat "$STUB_LOG")"
grep -Eq "^install -m 0400 -o 1654 -g 1654 .+ $keys/kek\$" "$STUB_LOG" && ok || bad "init did not install the key owned by 1654: $(cat "$STUB_LOG")"
[[ "$(recovery | wc -l)" == 1 ]] && ok || bad "init did not print one recovery key of 13 groups: $(cat "$tmp/out")"
grep -qxF "$restart_line" "$tmp/out" && ok || bad "init did not print the restart line: $(cat "$tmp/out")"
[[ "$(ls -A "$keys")" == kek ]] && ok || bad "init left something beside the key: $(ls -A "$keys")"
first_recovery="$(recovery)"
first_bytes="$(od -An -tx1 "$keys/kek" | tr -d ' \n')"
# The printed key is the file's bytes in base32, no more and no less.
[[ "$(printf '%s====' "$(tr -d ' ' <<< "$first_recovery")" | base32 -d | od -An -tx1 | tr -d ' \n')" == "$first_bytes" ]] \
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
grep -Eq "^install -d -m 0700 -o 1654 -g 1654 $tmp/r1/keys\$" "$STUB_LOG" && grep -Eq "^install -m 0400 -o 1654 -g 1654 .+ $tmp/r1/keys/kek\$" "$STUB_LOG" \
  && ok || bad "restore did not install the folder and key owned by 1654: $(cat "$STUB_LOG")"
grep -qxF "$restart_line" "$tmp/out" && ok || bad "restore did not print the restart line: $(cat "$tmp/out")"
! grep -qF "$(tr -d ' ' <<< "$first_recovery" | cut -c1-12)" "$tmp/out" "$tmp/err" && ok || bad "restore printed the key back"
[[ "$(ls -A "$tmp/r1/keys")" == kek ]] && ok || bad "restore left something beside the key: $(ls -A "$tmp/r1/keys")"
# Typed in lower case, with dashes, on two lines, and with its padding: the same key.
STDIN="$(tr 'A-Z ' 'a-z-' <<< "$first_recovery" | cut -c1-30)"$'\n'"$(tr 'A-Z ' 'a-z-' <<< "$first_recovery" | cut -c31-)====="$'\n'
run_keys "$tmp/r2/keys" UNSET restore && cmp -s "$tmp/r2/keys/kek" "$keys/kek" && ok || bad "restore did not read a lower-case, dashed key: $(cat "$tmp/err")"

# --- restore refuses an existing key unless --replace -------------------------------------------------------------------------
other="$(STDIN='' run_keys "$tmp/o/keys" UNSET init; recovery)"
rm -f "$tmp/kek.before"; cp "$tmp/r1/keys/kek" "$tmp/kek.before"
STDIN="$other"$'\n'
if run_keys "$tmp/r1/keys" UNSET restore; then bad "restore over an existing key did not refuse"; else ok; fi
cmp -s "$tmp/r1/keys/kek" "$tmp/kek.before" && ok || bad "a refused restore changed the key"
run_keys "$tmp/r1/keys" UNSET restore --replace || bad "restore --replace failed: $(cat "$tmp/err")"
cmp -s "$tmp/r1/keys/kek" "$tmp/o/keys/kek" && ok || bad "restore --replace did not write the other key"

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
STDIN=""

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
