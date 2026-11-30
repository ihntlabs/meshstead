#!/usr/bin/env bash
# Runs the real deploy/backup.sh and deploy/backup-workspaces.sh against a temp directory, with docker, podman and rsync
# replaced by stubs on PATH, and proves which backups are pruned and what the settings may be.
#   bash tests/deploy/backup_retention_test.sh        (exit 0 when every check passes)
# A set is kept while it is less than N days old, less two hours; N days old and older is pruned; an invalid
# MESHSTEAD_BACKUP_DAYS deletes nothing and exits non-zero.
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
fail=0
checks=0

ok() { checks=$((checks + 1)); }
bad() { checks=$((checks + 1)); fail=$((fail + 1)); echo "FAIL: $*" >&2; }

real_docker="$(command -v docker || true)"   # before the stubs are put on PATH
mkdir -p "$tmp/bin"
cat > "$tmp/bin/docker" <<'STUB'
#!/usr/bin/env bash
echo "docker $*" >> "$STUB_LOG"
echo "stub-bytes"
STUB
cat > "$tmp/bin/rsync" <<'STUB'
#!/usr/bin/env bash
echo "rsync ${*: -1}" >> "$STUB_LOG"
STUB
cat > "$tmp/bin/podman" <<'STUB'
#!/usr/bin/env bash
echo "podman $*" >> "$STUB_LOG"
# `podman volume ls` lists no workspace: the run has nothing to back up, and the retention still runs.
STUB
chmod +x "$tmp/bin/"*
export STUB_LOG="$tmp/stub.log"
export PATH="$tmp/bin:$PATH"

# Run the scripts under a UTF-8 locale when the machine has one: there bash's [0-9] matches other scripts' digits (٣, ３).
locale_name=""
for l in en_US.UTF-8 en_US.utf8; do
  if locale -a 2>/dev/null | grep -qx "$l"; then locale_name="$l"; break; fi
done
[[ -n "$locale_name" ]] || echo "no en_US.UTF-8 locale: the other-scripts-digits cases ran in the default locale and prove less" >&2

# Make <path> as old as <minutes> (a file, or a folder).
age() { touch -d "@$(( $(date +%s) - $2 * 60 ))" "$1"; }

# Ages in minutes, relative to a retention of $1 days. Pruned from N days less two hours up; kept below.
declare -a KEEP_NAMES=(now yesterday-ish just-inside)
declare -a PRUNE_NAMES=(two-hours-short one-hour-short exactly-n plus-one-hour plus-one-day plus-two-days)
ages_for() { # <days> -> sets KEEP_AGES and PRUNE_AGES
  local n="$1"
  KEEP_AGES=(0 $(( (n - 1) * 1440 )) $(( n * 1440 - 180 )))
  PRUNE_AGES=($(( n * 1440 - 119 )) $(( n * 1440 - 60 )) $(( n * 1440 )) $(( n * 1440 + 60 )) $(( (n + 1) * 1440 )) $(( (n + 2) * 1440 )))
}

# <script> <dir> <days-env-value or UNSET>: runs the real script; returns its exit code.
run_script() {
  local script="$1" dir="$2" days="$3"
  : > "$STUB_LOG"
  local -a env=(env -u MESHSTEAD_BACKUP_DAYS -u MESHSTEAD_BACKUP_OFFBOX -u PORCHLIGHT_BACKUP_OFFBOX)
  [[ -z "$locale_name" ]] || env+=("LC_ALL=$locale_name")
  [[ "$days" == UNSET ]] || env+=("MESHSTEAD_BACKUP_DAYS=$days")
  case "$script" in
    backup.sh) "${env[@]}" MESHSTEAD_BACKUP_DIR="$dir" bash "$tmp/deploy/backup.sh" > "$tmp/out" 2>&1 ;;
    backup-workspaces.sh) "${env[@]}" MESHSTEAD_WORKSPACE_BACKUP_DIR="$dir" HOME="$tmp/home" bash "$tmp/deploy/backup-workspaces.sh" > "$tmp/out" 2>&1 ;;
  esac
}

# A copy of the scripts beside no .env of the machine's own.
mkdir -p "$tmp/deploy" "$tmp/home"
cp "$root/deploy/backup.sh" "$root/deploy/env-file.sh" "$root/deploy/backup-workspaces.sh" "$tmp/deploy/"
: > "$tmp/deploy/compose.yaml"

# --- what is pruned, for 1, 14 and 365 days, and for a value with leading zeros -------------------------------------------
for spec in "1:1" "14:14" "365:365" "010:10" "08:8"; do
  value="${spec%%:*}" n="${spec##*:}"
  ages_for "$n"

  # backup.sh: the three kinds of file, one set per age, and a file that is not a backup.
  dir="$tmp/b-$value"; rm -rf "$dir"; mkdir -p "$dir"
  for i in "${!KEEP_AGES[@]}"; do
    for kind in "meshstead-k$i.dump" "meshstead-keys-k$i.tar.gz" "meshstead-artifacts-k$i.tar.gz"; do : > "$dir/$kind"; age "$dir/$kind" "${KEEP_AGES[$i]}"; done
  done
  for i in "${!PRUNE_AGES[@]}"; do
    for kind in "meshstead-p$i.dump" "meshstead-keys-p$i.tar.gz" "meshstead-artifacts-p$i.tar.gz"; do : > "$dir/$kind"; age "$dir/$kind" "${PRUNE_AGES[$i]}"; done
  done
  : > "$dir/notes.txt"; age "$dir/notes.txt" 99999
  if run_script backup.sh "$dir" "$value"; then ok; else bad "backup.sh days=$value exited non-zero: $(cat "$tmp/out")"; fi
  for i in "${!KEEP_AGES[@]}"; do
    [[ -e "$dir/meshstead-k$i.dump" && -e "$dir/meshstead-keys-k$i.tar.gz" && -e "$dir/meshstead-artifacts-k$i.tar.gz" ]] \
      && ok || bad "backup.sh days=$value pruned a set aged ${KEEP_AGES[$i]} minutes (${KEEP_NAMES[$i]})"
  done
  for i in "${!PRUNE_AGES[@]}"; do
    [[ ! -e "$dir/meshstead-p$i.dump" && ! -e "$dir/meshstead-keys-p$i.tar.gz" && ! -e "$dir/meshstead-artifacts-p$i.tar.gz" ]] \
      && ok || bad "backup.sh days=$value kept a set aged ${PRUNE_AGES[$i]} minutes (${PRUNE_NAMES[$i]})"
  done
  [[ -e "$dir/notes.txt" ]] && ok || bad "backup.sh days=$value deleted a file that is not a backup"
  [[ -e "$dir/meshstead-$(date +%F).dump" ]] && ok || bad "backup.sh days=$value: tonight's dump is gone"

  # backup-workspaces.sh: one folder per night.
  dir="$tmp/w-$value"; rm -rf "$dir"; mkdir -p "$dir"
  for i in "${!KEEP_AGES[@]}"; do mkdir "$dir/meshstead-ws-k$i"; : > "$dir/meshstead-ws-k$i/v.tar.gz"; age "$dir/meshstead-ws-k$i" "${KEEP_AGES[$i]}"; done
  for i in "${!PRUNE_AGES[@]}"; do mkdir "$dir/meshstead-ws-p$i"; : > "$dir/meshstead-ws-p$i/v.tar.gz"; age "$dir/meshstead-ws-p$i" "${PRUNE_AGES[$i]}"; done
  mkdir "$dir/other-folder"; age "$dir/other-folder" 99999
  if run_script backup-workspaces.sh "$dir" "$value"; then ok; else bad "backup-workspaces.sh days=$value exited non-zero: $(cat "$tmp/out")"; fi
  for i in "${!KEEP_AGES[@]}"; do
    [[ -d "$dir/meshstead-ws-k$i" ]] && ok || bad "backup-workspaces.sh days=$value pruned a folder aged ${KEEP_AGES[$i]} minutes (${KEEP_NAMES[$i]})"
  done
  for i in "${!PRUNE_AGES[@]}"; do
    [[ ! -e "$dir/meshstead-ws-p$i" ]] && ok || bad "backup-workspaces.sh days=$value kept a folder aged ${PRUNE_AGES[$i]} minutes (${PRUNE_NAMES[$i]})"
  done
  [[ -d "$dir/other-folder" ]] && ok || bad "backup-workspaces.sh days=$value deleted a folder that is not a backup"
  [[ -d "$dir/meshstead-ws-$(date +%F)" ]] && ok || bad "backup-workspaces.sh days=$value: tonight's folder is gone"
done

# --- unset and empty are the default, 14 -----------------------------------------------------------------------------------
for value in UNSET ""; do
  dir="$tmp/d-b"; rm -rf "$dir"; mkdir -p "$dir"
  : > "$dir/meshstead-old.dump"; age "$dir/meshstead-old.dump" $(( 15 * 1440 )); : > "$dir/meshstead-new.dump"; age "$dir/meshstead-new.dump" $(( 13 * 1440 ))
  run_script backup.sh "$dir" "$value" && [[ ! -e "$dir/meshstead-old.dump" && -e "$dir/meshstead-new.dump" ]] && ok || bad "backup.sh with days '${value}' is not 14"
  dir="$tmp/d-w"; rm -rf "$dir"; mkdir -p "$dir/meshstead-ws-old" "$dir/meshstead-ws-new"; age "$dir/meshstead-ws-old" $(( 15 * 1440 )); age "$dir/meshstead-ws-new" $(( 13 * 1440 ))
  run_script backup-workspaces.sh "$dir" "$value" && [[ ! -e "$dir/meshstead-ws-old" && -d "$dir/meshstead-ws-new" ]] && ok || bad "backup-workspaces.sh with days '${value}' is not 14"
done

# --- an invalid number deletes nothing, runs nothing and exits non-zero ------------------------------------------------------
for value in 0 -3 400 366 1000 abc "+7" " 7" "7 " "1e2" "7.5" "0x10" "18446744073709551617" "10#18446744073709551617" "1,4" "٣" "３"; do
  dir="$tmp/i-b"; rm -rf "$dir"; mkdir -p "$dir"
  : > "$dir/meshstead-old.dump"; age "$dir/meshstead-old.dump" $(( 1000 * 1440 ))
  run_script backup.sh "$dir" "$value"; code=$?
  (( code != 0 )) && ok || bad "backup.sh accepted days '$value'"
  grep -q 'must be a whole number from 1 to 365' "$tmp/out" && ok || bad "backup.sh days '$value': not the script's own refusal: $(cat "$tmp/out")"
  [[ -e "$dir/meshstead-old.dump" ]] && ok || bad "backup.sh deleted a backup for days '$value'"
  [[ ! -s "$STUB_LOG" ]] && ok || bad "backup.sh ran something for days '$value': $(cat "$STUB_LOG")"
  dir="$tmp/i-w"; rm -rf "$dir"; mkdir -p "$dir/meshstead-ws-old"; age "$dir/meshstead-ws-old" $(( 1000 * 1440 ))
  run_script backup-workspaces.sh "$dir" "$value"; code=$?
  (( code != 0 )) && ok || bad "backup-workspaces.sh accepted days '$value'"
  grep -q 'must be a whole number from 1 to 365' "$tmp/out" && ok || bad "backup-workspaces.sh days '$value': not the script's own refusal: $(cat "$tmp/out")"
  [[ -d "$dir/meshstead-ws-old" ]] && ok || bad "backup-workspaces.sh deleted a folder for days '$value'"
  [[ ! -s "$STUB_LOG" ]] && ok || bad "backup-workspaces.sh ran something for days '$value': $(cat "$STUB_LOG")"
done

# --- backup.sh reads deploy/.env for the two settings it does not find in the environment ---------------------------------
env_case() { # <env file text> <days env or UNSET> <expected rsync destination or none> <expected: days kept>
  local text="$1" days="$2" want="$3" kept="$4"
  printf '%s\n' "$text" > "$tmp/deploy/.env"
  local dir="$tmp/e"; rm -rf "$dir"; mkdir -p "$dir"
  : > "$dir/meshstead-d2.dump"; age "$dir/meshstead-d2.dump" $(( 2 * 1440 + 30 ))
  : > "$dir/meshstead-d5.dump"; age "$dir/meshstead-d5.dump" $(( 5 * 1440 + 30 ))
  : > "$dir/meshstead-d20.dump"; age "$dir/meshstead-d20.dump" $(( 20 * 1440 + 30 ))
  run_script backup.sh "$dir" "$days" || { bad "backup.sh failed with .env '$text': $(cat "$tmp/out")"; return; }
  local got; got="$(grep -c '^rsync' "$STUB_LOG")"
  if [[ "$want" == none ]]; then (( got == 0 )) && ok || bad ".env '$text': copied off the box"
  else grep -qx "rsync $want" "$STUB_LOG" && ok || bad ".env '$text': rsync did not go to '$want': $(cat "$STUB_LOG")"; fi
  local left=""; for k in d2 d5 d20; do [[ -e "$dir/meshstead-$k.dump" ]] && left="$left $k"; done
  [[ "${left# }" == "$kept" ]] && ok || bad ".env '$text': kept '${left# }', wanted '$kept'"
}
env_case 'MESHSTEAD_BACKUP_DAYS=3' UNSET none "d2"
env_case 'MESHSTEAD_BACKUP_DAYS=7' UNSET none "d2 d5"
env_case 'MESHSTEAD_BACKUP_DAYS=7' 3 none "d2"
env_case $'POSTGRES_PASSWORD=x\nMESHSTEAD_BACKUP_OFFBOX=nas:/backups/\nMESHSTEAD_BACKUP_DAYS=30' UNSET "nas:/backups/" "d2 d5 d20"
env_case 'MESHSTEAD_BACKUP_OFFBOX="user@nas:/my backups/"  # a comment' UNSET "user@nas:/my backups/" "d2 d5"
env_case "MESHSTEAD_BACKUP_OFFBOX='nas:/q/'" UNSET "nas:/q/" "d2 d5"
env_case 'MESHSTEAD_BACKUP_OFFBOX=nas:/c/ # trailing' UNSET "nas:/c/" "d2 d5"
env_case $'MESHSTEAD_BACKUP_OFFBOX=nas:/crlf/\r\nMESHSTEAD_BACKUP_DAYS=3\r' UNSET "nas:/crlf/" "d2"
env_case 'export MESHSTEAD_BACKUP_DAYS=3' UNSET none "d2"
env_case 'MESHSTEAD_BACKUP_DAYS = 3' UNSET none "d2"
env_case $'  export   MESHSTEAD_BACKUP_OFFBOX = "nas:/spaced/"  # c\nMESHSTEAD_BACKUP_DAYS=\t7' UNSET "nas:/spaced/" "d2 d5"
env_case 'MESHSTEAD_BACKUP_DAYS=3' UNSET none "d2"
env_case 'PORCHLIGHT_BACKUP_OFFBOX=nas:/legacy/' UNSET "nas:/legacy/" "d2 d5"
env_case $'PORCHLIGHT_BACKUP_OFFBOX=nas:/legacy/\nMESHSTEAD_BACKUP_OFFBOX=nas:/new/' UNSET "nas:/new/" "d2 d5"
env_case $'MESHSTEAD_BACKUP_OFFBOX=\nMESHSTEAD_BACKUP_DAYS=' UNSET none "d2 d5"
env_case $'OTHER_MESHSTEAD_BACKUP_OFFBOX=nas:/no/\nXMESHSTEAD_BACKUP_DAYS=1' UNSET none "d2 d5"
# The file is read, not run.
rm -f "$tmp/pwned"
env_case "MESHSTEAD_BACKUP_DAYS=3
X=\$(touch $tmp/pwned)
\`touch $tmp/pwned\`" UNSET none "d2"
[[ ! -e "$tmp/pwned" ]] && ok || bad "backup.sh ran a command from deploy/.env"
# A bad number in the file is refused like a bad number in the environment.
printf 'MESHSTEAD_BACKUP_DAYS=400\n' > "$tmp/deploy/.env"
dir="$tmp/e2"; rm -rf "$dir"; mkdir -p "$dir"; : > "$dir/meshstead-old.dump"; age "$dir/meshstead-old.dump" $(( 1000 * 1440 ))
run_script backup.sh "$dir" UNSET; code=$?
(( code != 0 )) && [[ -e "$dir/meshstead-old.dump" ]] && ok || bad "backup.sh accepted days 400 from deploy/.env"
# The environment's own off-box value wins over the file's.
printf 'MESHSTEAD_BACKUP_OFFBOX=nas:/file/\n' > "$tmp/deploy/.env"
dir="$tmp/e3"; rm -rf "$dir"; mkdir -p "$dir"; : > "$STUB_LOG"
env -u MESHSTEAD_BACKUP_DAYS MESHSTEAD_BACKUP_OFFBOX=nas:/env/ MESHSTEAD_BACKUP_DIR="$dir" bash "$tmp/deploy/backup.sh" > "$tmp/out" 2>&1
grep -qx 'rsync nas:/env/' "$STUB_LOG" && ok || bad "the environment's off-box value did not win over deploy/.env"
rm -f "$tmp/deploy/.env"

# --- compose tells the app about an off-box copy under either name, as two keys -----------------------------------------------
if [[ -n "$real_docker" ]] && "$real_docker" compose version > /dev/null 2>&1; then
  mkdir -p "$tmp/compose"; cp "$root/deploy/compose.yaml" "$tmp/compose/"; : > "$tmp/compose/.env"
  render() { # <extra env assignments...> -> "OffBox LegacyOffBox" as compose renders them
    env -i PATH="$PATH" HOME="$HOME" MESHSTEAD_SANDBOX_TOKEN=t MESHSTEAD_EGRESS_TOKEN=t POSTGRES_PASSWORD=p MESHSTEAD_SANDBOX_UID=1 MESHSTEAD_SANDBOX_GID=1 MESHSTEAD_PODMAN_DIR=/x "$@" \
      "$real_docker" compose -f "$tmp/compose/compose.yaml" config 2>&1 | awk '/Meshstead__Backup__OffBox:/ {a=$2} /Meshstead__Backup__LegacyOffBox:/ {b=$2} END {print a " " b}'
  }
  [[ "$(render)" == '"" ""' ]] && ok || bad "compose: neither name set did not render empty: $(render)"
  [[ "$(render MESHSTEAD_BACKUP_OFFBOX=a)" == '"true" ""' ]] && ok || bad "compose: new name only: $(render MESHSTEAD_BACKUP_OFFBOX=a)"
  [[ "$(render PORCHLIGHT_BACKUP_OFFBOX=a)" == '"" "true"' ]] && ok || bad "compose: legacy name only: $(render PORCHLIGHT_BACKUP_OFFBOX=a)"
  [[ "$(render MESHSTEAD_BACKUP_OFFBOX=a PORCHLIGHT_BACKUP_OFFBOX=b)" == '"true" "true"' ]] && ok || bad "compose: both names: $(render MESHSTEAD_BACKUP_OFFBOX=a PORCHLIGHT_BACKUP_OFFBOX=b)"
else
  echo "docker compose not available: the compose off-box checks were skipped" >&2
fi

# --- every changed script parses --------------------------------------------------------------------------------------------
for s in backup.sh backup-workspaces.sh; do bash -n "$root/deploy/$s" && ok || bad "bash -n $s"; done

if (( fail == 0 )); then echo "backup_retention_test: $checks checks passed"; else echo "backup_retention_test: $fail of $checks checks FAILED" >&2; exit 1; fi
