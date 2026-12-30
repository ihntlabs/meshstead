#!/usr/bin/env bash
# Tests deploy/backup.sh quickstart and hardened modes, CLI precedence, fail-closed auto-detection,
# real tar archives (with anchored workspace excludes and permissions), staged non-destructive restore,
# engine selection (docker/podman), partial failures, pruning, and SIGTERM cleanup.
#   bash tests/deploy/quickstart_backup_test.sh        (exit 0 when every check passes)
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
fail=0
checks=0

ok() { checks=$((checks + 1)); }
bad() { checks=$((checks + 1)); fail=$((fail + 1)); echo "FAIL: $*" >&2; }

real_tar="$(command -v tar)"
mkdir -p "$tmp/bin" "$tmp/inner-bin"

# Inner tar wrapper: runs the real tar binary and optionally overrides exit 0 with FAKE_TAR_EXIT
# so tar exit-1 tolerance and exit-2 failure are exercised against real gzipped tar streams.
cat > "$tmp/inner-bin/tar" <<INNER_TAR
#!/usr/bin/env bash
"$real_tar" "\$@"
rc=\$?
if [[ -n "\${FAKE_TAR_OVERRIDE:-}" && "\$rc" -eq 0 ]]; then
  exit "\$FAKE_TAR_OVERRIDE"
fi
exit "\$rc"
INNER_TAR
chmod +x "$tmp/inner-bin/tar"

# Shared stub body for both docker and podman.
write_engine_stub() {
  local name="$1"
  cat > "$tmp/bin/$name" <<STUB
#!/usr/bin/env bash
echo "$name \$*" >> "\$STUB_LOG"

if [[ "\${1:-}" == "volume" && "\${2:-}" == "ls" ]]; then
  if [[ -n "\${FAKE_VOLUME_LS_EXIT:-}" && "\${FAKE_VOLUME_LS_EXIT}" != "0" ]]; then
    echo "simulated volume ls failure" >&2
    exit "\$FAKE_VOLUME_LS_EXIT"
  fi
  if [[ -n "\${FAKE_VOLUMES:-}" ]]; then
    printf '%b\n' "\$FAKE_VOLUMES"
  fi
  exit 0
fi

# Detect exec -T postgres
args=" \$* "
if [[ "\$args" == *" exec -T postgres "* ]]; then
  if [[ "\${FAKE_TERM_ON_PG:-0}" == "1" ]]; then
    printf 'PGDMP-partial'
    kill -TERM "\$PPID"
    sleep 0.2
    exit 0
  fi
  if [[ -n "\${FAKE_PG_EXIT:-}" && "\${FAKE_PG_EXIT}" != "0" ]]; then
    printf 'partial-pg-bytes'
    echo "simulated postgres failure" >&2
    exit "\$FAKE_PG_EXIT"
  fi
  printf 'PGDMP-stub'
  exit 0
fi

# Detect run --rm --no-deps -T ... (core or sandbox)
if [[ "\$args" == *" run --rm --no-deps -T "* ]]; then
  service=""
  script=""
  prev=""
  for tok in "\$@"; do
    if [[ "\$prev" == "-c" ]]; then
      script="\$tok"
      break
    fi
    prev="\$tok"
  done
  if [[ "\$args" == *" core -c "* ]]; then
    service="core"
  elif [[ "\$args" == *" sandbox -c "* ]]; then
    service="sandbox"
  fi

  rewritten="\${script//\/data\/sandbox/\$FAKE_SANDBOX_DATA}"
  rewritten="\${rewritten//\/data/\$FAKE_CORE_DATA}"

  tar_override=""
  if [[ "\$service" == "core" && "\$script" == *" keys"* ]]; then
    tar_override="\${FAKE_TAR_EXIT_KEYS:-}"
  elif [[ "\$service" == "core" && "\$script" == *" artifacts"* ]]; then
    tar_override="\${FAKE_TAR_EXIT_ARTIFACTS:-}"
  elif [[ "\$service" == "sandbox" ]]; then
    tar_override="\${FAKE_TAR_EXIT_WORKSPACES:-}"
  fi

  PATH="\$INNER_BIN:\$PATH" FAKE_TAR_OVERRIDE="\$tar_override" exec /bin/sh -c "\$rewritten"
fi

echo "unexpected $name invocation: \$*" >&2
exit 99
STUB
  chmod +x "$tmp/bin/$name"
}

write_engine_stub docker
write_engine_stub podman

cat > "$tmp/bin/rsync" <<'STUB'
#!/usr/bin/env bash
echo "rsync $*" >> "$STUB_LOG"
STUB
chmod +x "$tmp/bin/rsync"

export STUB_LOG="$tmp/stub.log"
export INNER_BIN="$tmp/inner-bin"
base_path="$tmp/bin:$PATH"

# Full checkout layout under $tmp/repo/deploy with both compose files.
mkdir -p "$tmp/repo/deploy" "$tmp/outside"
cp "$root/deploy/backup.sh" "$root/deploy/env-file.sh" "$tmp/repo/deploy/"
: > "$tmp/repo/deploy/compose.yaml"
: > "$tmp/repo/deploy/compose.quickstart.yaml"
backup_script="$tmp/repo/deploy/backup.sh"

reset_data() {
  rm -rf "$tmp/fake-core-data" "$tmp/fake-sandbox-data"
  mkdir -p "$tmp/fake-core-data/keys" "$tmp/fake-sandbox-data/workspaces/w"
  printf '<key id="1"/>\n' > "$tmp/fake-core-data/keys/key.xml"
}

# run_backup <dir> [extra ENV=VAL ...] -- [script args...]
run_backup() {
  local dir="$1"
  shift
  local -a extra_env=()
  while [[ $# -gt 0 && "$1" != "--" ]]; do
    extra_env+=("$1")
    shift
  done
  if [[ "${1:-}" == "--" ]]; then
    shift
  fi
  : > "$STUB_LOG"
  env -u MESHSTEAD_BACKUP_DAYS -u MESHSTEAD_BACKUP_OFFBOX -u MESHSTEAD_BACKUP_MODE \
      -u MESHSTEAD_COMPOSE_FILE -u MESHSTEAD_BACKUP_ENGINE -u MESHSTEAD_SANDBOX_DIR \
      -u COMPOSE_FILE -u COMPOSE_PROJECT_NAME -u MESHSTEAD_ENGINE \
      -u FAKE_VOLUMES -u FAKE_VOLUME_LS_EXIT -u FAKE_PG_EXIT -u FAKE_TERM_ON_PG \
      -u FAKE_TAR_EXIT_KEYS -u FAKE_TAR_EXIT_ARTIFACTS -u FAKE_TAR_EXIT_WORKSPACES \
      PATH="$base_path" \
      MESHSTEAD_BACKUP_DIR="$dir" \
      MESHSTEAD_SANDBOX_DIR="$tmp/no-host-sandbox" \
      FAKE_CORE_DATA="$tmp/fake-core-data" \
      FAKE_SANDBOX_DATA="$tmp/fake-sandbox-data" \
      ${extra_env[@]+"${extra_env[@]}"} \
      bash "$backup_script" "$@" > "$tmp/out" 2>&1
}

age() { touch -d "@$(( $(date +%s) - $2 * 60 ))" "$1"; }
day="$(date +%F)"

reset_data

# --- 1. Precedence & CLI validation -------------------------------------------------------------------------
# -h and --help exit 0 immediately even with invalid env vars and leave $dir and $STUB_LOG untouched.
for flag in -h --help; do
  dir="$tmp/help-$flag"; rm -rf "$dir"
  run_backup "$dir" MESHSTEAD_BACKUP_DAYS=bad MESHSTEAD_BACKUP_MODE=bad -- "$flag"
  code=$?
  if (( code == 0 )); then ok; else bad "$flag exited $code: $(cat "$tmp/out")"; fi
  if grep -q '^Usage: deploy/backup.sh' "$tmp/out"; then ok; else bad "$flag did not print usage: $(cat "$tmp/out")"; fi
  if [[ ! -s "$STUB_LOG" && ! -e "$dir" ]]; then ok; else bad "$flag touched stub log or created backup dir"; fi
done

# Explicit --quickstart overrides invalid MESHSTEAD_BACKUP_MODE=bad.
dir="$tmp/cli-qs"; rm -rf "$dir"
run_backup "$dir" MESHSTEAD_BACKUP_MODE=bad -- --quickstart
code=$?
if (( code == 0 )); then ok; else bad "--quickstart with bad env mode exited $code: $(cat "$tmp/out")"; fi
if [[ -f "$dir/meshstead-workspaces-$day.tar.gz" ]]; then ok; else bad "--quickstart did not produce workspaces archive"; fi

# Explicit --hardened overrides MESHSTEAD_BACKUP_MODE=quickstart.
dir="$tmp/cli-h"; rm -rf "$dir"
run_backup "$dir" MESHSTEAD_BACKUP_MODE=quickstart -- --hardened
code=$?
if (( code == 0 )); then ok; else bad "--hardened with quickstart env mode exited $code: $(cat "$tmp/out")"; fi
if [[ -f "$dir/meshstead-$day.dump" && ! -e "$dir/meshstead-workspaces-$day.tar.gz" ]]; then
  ok
else
  bad "--hardened did not stay in hardened mode"
fi

# Invalid CLI flags & env values exit 2 with empty STUB_LOG, no dir created, old backups untouched.
check_refusal() {
  local label="$1"
  shift
  local dir="$tmp/refuse-new"; rm -rf "$dir"
  run_backup "$dir" "$@"
  local code=$?
  if (( code == 2 )); then ok; else bad "$label exited $code (want 2): $(cat "$tmp/out")"; fi
  if [[ ! -s "$STUB_LOG" && ! -e "$dir" ]]; then ok; else bad "$label touched stub log or created dir: $(cat "$STUB_LOG")"; fi

  local existing="$tmp/refuse-existing"; rm -rf "$existing"; mkdir -p "$existing"
  : > "$existing/meshstead-ancient.dump"; age "$existing/meshstead-ancient.dump" $(( 1000 * 1440 ))
  run_backup "$existing" "$@"
  code=$?
  if (( code == 2 )) && [[ -e "$existing/meshstead-ancient.dump" ]]; then
    ok
  else
    bad "$label exited $code or deleted old backup"
  fi
}

check_refusal "both modes" -- --quickstart --hardened
check_refusal "both modes reversed" -- --hardened --quickstart
check_refusal "missing -f value" -- -f
check_refusal "missing --engine value" -- --engine
check_refusal "unknown flag" -- --unknown
check_refusal "positional arg" -- extra
check_refusal "bad MESHSTEAD_BACKUP_MODE" MESHSTEAD_BACKUP_MODE=bogus --
check_refusal "bad --engine" -- --engine bogus
check_refusal "bad MESHSTEAD_BACKUP_ENGINE" MESHSTEAD_BACKUP_ENGINE=bogus --
check_refusal "missing -f file" -- -f "$tmp/nonexistent.yaml"

# --- 2. Evidence-based auto-detection & Blocker #1 protection -----------------------------------------------
rm -f "$tmp/repo/deploy/.env"

# Missing .env + quickstart volumes -> auto-selects quickstart, writes all 4 archives with mode 0600.
dir="$tmp/auto-qs"; rm -rf "$dir"
run_backup "$dir" "FAKE_VOLUMES=meshstead_core-data\nmeshstead_pg-data\nmeshstead_sandbox-data\nmeshstead_quickstart-secrets" --
code=$?
if (( code == 0 )); then ok; else bad "auto-detect quickstart exited $code: $(cat "$tmp/out")"; fi
for archive in "meshstead-$day.dump" "meshstead-keys-$day.tar.gz" "meshstead-artifacts-$day.tar.gz" "meshstead-workspaces-$day.tar.gz"; do
  if [[ -f "$dir/$archive" && "$(stat -c %a "$dir/$archive")" == "600" ]]; then
    ok
  else
    bad "auto-detect quickstart missing or wrong mode for $archive"
  fi
done

# Hardened server missing .env (volume evidence) -> exit 2, 0 files, no compose commands.
dir="$tmp/auto-hardened-vol"; rm -rf "$dir"
run_backup "$dir" "FAKE_VOLUMES=meshstead_core-data\nmeshstead_pg-data" --
code=$?
if (( code == 2 )) && grep -q 'deploy/.env is missing on a hardened install' "$tmp/out"; then
  ok
else
  bad "hardened volume evidence did not fail closed ($code): $(cat "$tmp/out")"
fi
if [[ ! -e "$dir" ]] && ! grep -q 'compose' "$STUB_LOG"; then
  ok
else
  bad "hardened volume evidence wrote files or ran compose: $(cat "$STUB_LOG")"
fi

# Hardened server missing .env (host sandbox dir evidence) -> exit 2, 0 files.
mkdir -p "$tmp/existing-host-sandbox"
dir="$tmp/auto-hardened-host"; rm -rf "$dir"
run_backup "$dir" "MESHSTEAD_SANDBOX_DIR=$tmp/existing-host-sandbox" "FAKE_VOLUMES=" --
code=$?
if (( code == 2 )) && [[ ! -e "$dir" ]]; then
  ok
else
  bad "hardened host sandbox evidence did not fail closed ($code): $(cat "$tmp/out")"
fi

# Ambiguous host (quickstart volume + caddy volume) -> exit 2 asking for explicit flag.
dir="$tmp/auto-ambig"; rm -rf "$dir"
run_backup "$dir" "FAKE_VOLUMES=meshstead_sandbox-data\nmeshstead_caddy-data" --
code=$?
if (( code == 2 )) && grep -q 'both quickstart and hardened state exist' "$tmp/out"; then
  ok
else
  bad "ambiguous host did not fail closed ($code): $(cat "$tmp/out")"
fi
if [[ ! -e "$dir" ]]; then ok; else bad "ambiguous host created backup dir"; fi

# Uninitialized checkout -> exit 2.
dir="$tmp/auto-empty"; rm -rf "$dir"
run_backup "$dir" "FAKE_VOLUMES=" --
code=$?
if (( code == 2 )) && grep -q 'no initialized Meshstead stack' "$tmp/out"; then
  ok
else
  bad "uninitialized checkout did not fail closed ($code): $(cat "$tmp/out")"
fi
if [[ ! -e "$dir" ]]; then ok; else bad "uninitialized checkout created backup dir"; fi

# volume ls failure during auto-detection -> exit 1 without creating backup dir.
dir="$tmp/auto-vol-err"; rm -rf "$dir"
run_backup "$dir" FAKE_VOLUME_LS_EXIT=1 --
code=$?
if (( code == 1 )) && [[ ! -e "$dir" ]]; then
  ok
else
  bad "volume ls failure did not exit 1 cleanly ($code): $(cat "$tmp/out")"
fi

# Custom COMPOSE_PROJECT_NAME=family + missing .env + family_sandbox-data -> auto-selects quickstart.
dir="$tmp/auto-family"; rm -rf "$dir"
run_backup "$dir" "COMPOSE_PROJECT_NAME=family" "FAKE_VOLUMES=family_sandbox-data" --
code=$?
if (( code == 0 )) && [[ -f "$dir/meshstead-workspaces-$day.tar.gz" ]]; then
  ok
else
  bad "custom project family did not auto-detect quickstart ($code): $(cat "$tmp/out")"
fi

# Present .env, unreadable .env (000), and broken symlink .env -> hardened (3 archives, no volume ls).
printf 'POSTGRES_PASSWORD=x\n' > "$tmp/repo/deploy/.env"
dir="$tmp/env-present"; rm -rf "$dir"
run_backup "$dir" --
code=$?
if (( code == 0 )) && [[ -f "$dir/meshstead-$day.dump" && ! -e "$dir/meshstead-workspaces-$day.tar.gz" ]] \
   && ! grep -q 'volume ls' "$STUB_LOG"; then
  ok
else
  bad "present .env did not pick hardened without volume ls"
fi

# Unreadable .env (skip chmod check only if running as root where mode 000 is still readable).
if (( EUID != 0 )); then
  chmod 000 "$tmp/repo/deploy/.env"
  dir="$tmp/env-unreadable"; rm -rf "$dir"
  run_backup "$dir" --
  code=$?
  if (( code == 0 )) && [[ ! -e "$dir/meshstead-workspaces-$day.tar.gz" ]] \
     && ! grep -q 'volume ls' "$STUB_LOG"; then
    ok
  else
    bad "unreadable .env did not pick hardened"
  fi
  chmod 600 "$tmp/repo/deploy/.env"
fi

rm -f "$tmp/repo/deploy/.env"
ln -s "$tmp/does-not-exist-target" "$tmp/repo/deploy/.env"
dir="$tmp/env-broken-link"; rm -rf "$dir"
run_backup "$dir" --
code=$?
if (( code == 0 )) && [[ ! -e "$dir/meshstead-workspaces-$day.tar.gz" ]] \
   && ! grep -q 'volume ls' "$STUB_LOG"; then
  ok
else
  bad "broken symlink .env did not pick hardened"
fi
rm -f "$tmp/repo/deploy/.env"

# Present .env + COMPOSE_FILE variations -> selects quickstart AND reads DAYS/OFFBOX from deploy/.env.
printf 'MESHSTEAD_BACKUP_DAYS=3\nMESHSTEAD_BACKUP_OFFBOX=nas:/from-env/\n' > "$tmp/repo/deploy/.env"
for cf in \
  "compose.quickstart.yaml" \
  "./compose.quickstart.yaml" \
  "deploy/compose.quickstart.yaml" \
  "$tmp/repo/deploy/compose.quickstart.yaml:$tmp/repo/deploy/override.yaml"; do
  dir="$tmp/cf-var"; rm -rf "$dir"; mkdir -p "$dir"
  : > "$dir/meshstead-d2.dump"; age "$dir/meshstead-d2.dump" $(( 2 * 1440 ))
  : > "$dir/meshstead-d5.dump"; age "$dir/meshstead-d5.dump" $(( 5 * 1440 ))
  (cd "$tmp/repo" && run_backup "$dir" "COMPOSE_FILE=$cf" --)
  code=$?
  if (( code == 0 )) && [[ -f "$dir/meshstead-workspaces-$day.tar.gz" ]] \
     && [[ -e "$dir/meshstead-d2.dump" && ! -e "$dir/meshstead-d5.dump" ]] \
     && grep -q 'rsync .* nas:/from-env/' "$STUB_LOG"; then
    ok
  else
    bad "COMPOSE_FILE='$cf' did not select quickstart and read .env ($code): $(cat "$tmp/out" "$STUB_LOG")"
  fi
done
rm -f "$tmp/repo/deploy/.env"

# -f and MESHSTEAD_COMPOSE_FILE resolution: relative to caller PWD, $here/<name> fallback, absolute path.
dir="$tmp/res-pwd"; rm -rf "$dir"
if (cd "$tmp/repo" && run_backup "$dir" -- -f deploy/compose.quickstart.yaml) \
   && [[ -f "$dir/meshstead-workspaces-$day.tar.gz" ]] \
   && grep -q -- "-f $tmp/repo/deploy/compose.quickstart.yaml " "$STUB_LOG"; then
  ok
else
  bad "-f relative to PWD failed: $(cat "$tmp/out" "$STUB_LOG")"
fi

dir="$tmp/res-here"; rm -rf "$dir"
if (cd "$tmp/outside" && run_backup "$dir" -- -f compose.quickstart.yaml) \
   && [[ -f "$dir/meshstead-workspaces-$day.tar.gz" ]] \
   && grep -q -- "-f $tmp/repo/deploy/compose.quickstart.yaml " "$STUB_LOG"; then
  ok
else
  bad "-f \$here fallback failed: $(cat "$tmp/out" "$STUB_LOG")"
fi

dir="$tmp/res-abs"; rm -rf "$dir"
if (cd "$tmp/outside" && run_backup "$dir" "MESHSTEAD_COMPOSE_FILE=$tmp/repo/deploy/compose.quickstart.yaml" --) \
   && [[ -f "$dir/meshstead-workspaces-$day.tar.gz" ]]; then
  ok
else
  bad "MESHSTEAD_COMPOSE_FILE absolute path failed: $(cat "$tmp/out" "$STUB_LOG")"
fi

# --- 3. Real tar round-trip, permissions, anchored excludes & exit-code handling ----------------------------
reset_data
mkdir -m 0700 "$tmp/fake-core-data/secrets"
dd if=/dev/zero bs=32 count=1 2>/dev/null | tr '\0' 'K' > "$tmp/fake-core-data/secrets/master-key"
chmod 0400 "$tmp/fake-core-data/secrets/master-key"

mkdir -p "$tmp/fake-core-data/artifacts/app1" "$tmp/fake-core-data/artifacts/app-dbs/app1"
printf 'bundle' > "$tmp/fake-core-data/artifacts/app1/blob"
printf 'inflight' > "$tmp/fake-core-data/artifacts/app1/in-flight.partial"
printf 'sqlite-bytes' > "$tmp/fake-core-data/artifacts/app-dbs/app1/data.db"

p_key="p-0123456789abcdef0123456789abcdef-agent"
r_key="r-0123456789abcdef0123456789abcdef"
m_key="m-0123456789abcdef0123456789abcdef-my-mcp"
s_key="s-0123456789abcdef0123456789abcdef"
ws="$tmp/fake-sandbox-data/workspaces/w"
mkdir -p "$ws/$p_key/nested/dir.old.keep" "$ws/$p_key/s-nested" "$ws/$r_key" "$ws/$m_key" \
         "$ws/$p_key.restoring.abcd" "$ws/$p_key.old.ef01" "$ws/$s_key" \
         "$tmp/fake-sandbox-data/workspaces/c/snap1" "$tmp/fake-sandbox-data/$p_key"
printf 'keep-partial' > "$ws/$p_key/notes.partial"
printf 'keep-regular-sock' > "$ws/$p_key/regular.sock"
printf 'keep-nested-old' > "$ws/$p_key/nested/dir.old.keep/file.txt"
printf 'keep-s-nested' > "$ws/$p_key/s-nested/keep.txt"
printf 'keep-room' > "$ws/$r_key/room.txt"
printf 'keep-mcp' > "$ws/$m_key/mcp.txt"
printf 'drop-restoring' > "$ws/$p_key.restoring.abcd/bad.txt"
printf 'drop-old' > "$ws/$p_key.old.ef01/bad.txt"
printf 'drop-scratch' > "$ws/$s_key/bad.txt"
printf 'drop-checkpoint' > "$tmp/fake-sandbox-data/workspaces/c/snap1/bad.txt"
printf 'drop-egress' > "$tmp/fake-sandbox-data/$p_key/egress.sock"

dir="$tmp/rt-qs"; rm -rf "$dir"
run_backup "$dir" -- --quickstart
code=$?
if (( code == 0 )); then ok; else bad "round-trip quickstart exited $code: $(cat "$tmp/out")"; fi

ext="$tmp/ext-qs"; rm -rf "$ext"; mkdir -p "$ext/keys" "$ext/artifacts" "$ext/ws"
tar -xzf "$dir/meshstead-keys-$day.tar.gz" -C "$ext/keys"
tar -xzf "$dir/meshstead-artifacts-$day.tar.gz" -C "$ext/artifacts"
tar -xzf "$dir/meshstead-workspaces-$day.tar.gz" -C "$ext/ws"

if [[ -f "$ext/keys/keys/key.xml" && -f "$ext/keys/secrets/master-key" \
      && "$(stat -c %a "$ext/keys/secrets/master-key")" == "400" ]]; then
  ok
else
  bad "quickstart keys archive missing key.xml or 0400 secrets file"
fi

if [[ -f "$ext/artifacts/artifacts/app1/blob" && -f "$ext/artifacts/artifacts/app-dbs/app1/data.db" \
      && ! -e "$ext/artifacts/artifacts/app1/in-flight.partial" ]]; then
  ok
else
  bad "artifacts archive contents unexpected"
fi

for keep in \
  "workspaces/w/$p_key/notes.partial" \
  "workspaces/w/$p_key/regular.sock" \
  "workspaces/w/$p_key/nested/dir.old.keep/file.txt" \
  "workspaces/w/$p_key/s-nested/keep.txt" \
  "workspaces/w/$r_key/room.txt" \
  "workspaces/w/$m_key/mcp.txt"; do
  if [[ -f "$ext/ws/$keep" ]]; then ok; else bad "workspaces archive wrongly dropped $keep"; fi
done
for drop in \
  "workspaces/w/$p_key.restoring.abcd" \
  "workspaces/w/$p_key.old.ef01" \
  "workspaces/w/$s_key" \
  "workspaces/c" \
  "$p_key/egress.sock"; do
  if [[ ! -e "$ext/ws/$drop" ]]; then ok; else bad "workspaces archive wrongly included $drop"; fi
done

# Hardened mode archives keys only even when /data/secrets exists.
dir="$tmp/rt-hardened"; rm -rf "$dir"
run_backup "$dir" -- --hardened
ext="$tmp/ext-h"; rm -rf "$ext"; mkdir -p "$ext"
tar -xzf "$dir/meshstead-keys-$day.tar.gz" -C "$ext"
if [[ -f "$ext/keys/key.xml" && ! -e "$ext/secrets" ]]; then
  ok
else
  bad "hardened keys archive leaked /data/secrets"
fi

# Quickstart without /data/secrets archives keys only.
rm -rf "$tmp/fake-core-data/secrets"
dir="$tmp/rt-qs-nosecrets"; rm -rf "$dir"
run_backup "$dir" -- --quickstart
ext="$tmp/ext-qs-ns"; rm -rf "$ext"; mkdir -p "$ext"
tar -xzf "$dir/meshstead-keys-$day.tar.gz" -C "$ext"
if [[ -f "$ext/keys/key.xml" && ! -e "$ext/secrets" ]]; then
  ok
else
  bad "quickstart keys archive without /data/secrets unexpected"
fi

# Restore /data/secrets for exit-code and staged restore tests.
mkdir -m 0700 "$tmp/fake-core-data/secrets"
dd if=/dev/zero bs=32 count=1 2>/dev/null | tr '\0' 'K' > "$tmp/fake-core-data/secrets/master-key"
chmod 0400 "$tmp/fake-core-data/secrets/master-key"

# tar exit 1 is tolerated on keys, artifacts, and workspaces.
dir="$tmp/tar-e1"; rm -rf "$dir"
run_backup "$dir" FAKE_TAR_EXIT_KEYS=1 FAKE_TAR_EXIT_ARTIFACTS=1 FAKE_TAR_EXIT_WORKSPACES=1 -- --quickstart
code=$?
if (( code == 0 )) && [[ -f "$dir/meshstead-keys-$day.tar.gz" \
   && -f "$dir/meshstead-artifacts-$day.tar.gz" \
   && -f "$dir/meshstead-workspaces-$day.tar.gz" ]]; then
  ok
else
  bad "tar exit 1 was not tolerated ($code): $(cat "$tmp/out")"
fi

# tar exit 2 fails cleanly with no .partial kept on keys, artifacts, and workspaces.
for var_and_file in \
  "FAKE_TAR_EXIT_KEYS:meshstead-keys-$day.tar.gz" \
  "FAKE_TAR_EXIT_ARTIFACTS:meshstead-artifacts-$day.tar.gz" \
  "FAKE_TAR_EXIT_WORKSPACES:meshstead-workspaces-$day.tar.gz"; do
  var="${var_and_file%%:*}"
  arch="${var_and_file##*:}"
  dir="$tmp/tar-e2-$var"; rm -rf "$dir"
  run_backup "$dir" "$var=2" -- --quickstart
  code=$?
  if (( code == 1 )) && [[ ! -e "$dir/$arch" && ! -e "$dir/$arch.partial" ]]; then
    ok
  else
    bad "$var=2 did not fail cleanly ($code): $(ls -la "$dir")"
  fi
done

# Non-destructive staged restore verification (matches spec §4.1).
restore_core="$tmp/restore-core"
restore_sandbox="$tmp/restore-sandbox"
mkdir -p "$restore_core/keys" "$restore_core/secrets" "$restore_core/artifacts" "$restore_core/knowledge-git" \
         "$restore_sandbox/workspaces/w/live" "$restore_sandbox/workspaces/c/old-cp"
printf 'live-key' > "$restore_core/keys/live.xml"
printf 'live-secret' > "$restore_core/secrets/live"
printf 'live-artifact' > "$restore_core/artifacts/live"
printf 'setup' > "$restore_core/setup-token"
printf 'live-ws' > "$restore_sandbox/workspaces/w/live/file.txt"

corrupt_tgz="$tmp/corrupt.tar.gz"
printf 'not-a-gzip' > "$corrupt_tgz"
wrong_tgz="$tmp/rt-qs/meshstead-artifacts-$day.tar.gz"

staged_restore_keys() {
  local src="$1" archive="$2"
  # shellcheck disable=SC2016
  sh -c '
    set -eu; d="$1"; rm -rf "$d/.restore-keys" "$d/.old-keys" "$d/.old-secrets"; mkdir -m 0700 "$d/.restore-keys"
    if ! tar -C "$d/.restore-keys" -xzf - || [ ! -d "$d/.restore-keys/keys" ]; then rm -rf "$d/.restore-keys"; exit 1; fi
    [ ! -e "$d/keys" ] || mv "$d/keys" "$d/.old-keys"; [ ! -e "$d/secrets" ] || mv "$d/secrets" "$d/.old-secrets"
    mv "$d/.restore-keys/keys" "$d/keys"; [ ! -d "$d/.restore-keys/secrets" ] || mv "$d/.restore-keys/secrets" "$d/secrets"
    rm -rf "$d/.old-keys" "$d/.old-secrets" "$d/.restore-keys" "$d/setup-token"
  ' _ "$src" < "$archive" 2>/dev/null
}

staged_restore_artifacts() {
  local src="$1" archive="$2"
  # shellcheck disable=SC2016
  sh -c '
    set -eu; d="$1"; rm -rf "$d/.restore-artifacts" "$d/.old-artifacts"; mkdir -m 0700 "$d/.restore-artifacts"
    if ! tar -C "$d/.restore-artifacts" -xzf - || [ ! -d "$d/.restore-artifacts/artifacts" ]; then rm -rf "$d/.restore-artifacts"; exit 1; fi
    [ ! -e "$d/artifacts" ] || mv "$d/artifacts" "$d/.old-artifacts"
    mv "$d/.restore-artifacts/artifacts" "$d/artifacts"
    rm -rf "$d/.old-artifacts" "$d/.restore-artifacts" "$d/knowledge-git"
  ' _ "$src" < "$archive" 2>/dev/null
}

staged_restore_workspaces() {
  local src="$1" archive="$2"
  # shellcheck disable=SC2016
  sh -c '
    set -eu; d="$1"; mkdir -m 0700 -p "$d/workspaces"; rm -rf "$d/.restore-ws" "$d/workspaces/.old-w"; mkdir -m 0700 "$d/.restore-ws"
    if ! tar -C "$d/.restore-ws" -xzf - || [ ! -d "$d/.restore-ws/workspaces/w" ]; then rm -rf "$d/.restore-ws"; exit 1; fi
    [ ! -e "$d/workspaces/w" ] || mv "$d/workspaces/w" "$d/workspaces/.old-w"
    mv "$d/.restore-ws/workspaces/w" "$d/workspaces/w"
    rm -rf "$d/workspaces/.old-w" "$d/workspaces/c" "$d/.restore-ws"
  ' _ "$src" < "$archive" 2>/dev/null
}

# Corrupt and wrong-kind archives must fail and leave live data intact.
if ! staged_restore_keys "$restore_core" "$corrupt_tgz" \
   && [[ -f "$restore_core/keys/live.xml" && -f "$restore_core/secrets/live" && -f "$restore_core/setup-token" ]]; then
  ok
else
  bad "corrupt keys archive damaged live data"
fi
if ! staged_restore_keys "$restore_core" "$wrong_tgz" \
   && [[ -f "$restore_core/keys/live.xml" && -f "$restore_core/secrets/live" ]]; then
  ok
else
  bad "wrong-kind keys archive damaged live data"
fi
if ! staged_restore_artifacts "$restore_core" "$corrupt_tgz" \
   && [[ -f "$restore_core/artifacts/live" && -d "$restore_core/knowledge-git" ]]; then
  ok
else
  bad "corrupt artifacts archive damaged live data"
fi
if ! staged_restore_workspaces "$restore_sandbox" "$corrupt_tgz" \
   && [[ -f "$restore_sandbox/workspaces/w/live/file.txt" && -d "$restore_sandbox/workspaces/c/old-cp" ]]; then
  ok
else
  bad "corrupt workspaces archive damaged live data"
fi

# Valid staged restores swap atomically and remove setup-token, knowledge-git, and workspaces/c.
if staged_restore_keys "$restore_core" "$tmp/rt-qs/meshstead-keys-$day.tar.gz" \
   && [[ -f "$restore_core/keys/key.xml" && -f "$restore_core/secrets/master-key" \
      && ! -e "$restore_core/keys/live.xml" && ! -e "$restore_core/setup-token" ]]; then
  ok
else
  bad "valid staged keys restore failed"
fi
if staged_restore_artifacts "$restore_core" "$tmp/rt-qs/meshstead-artifacts-$day.tar.gz" \
   && [[ -f "$restore_core/artifacts/app-dbs/app1/data.db" && ! -e "$restore_core/artifacts/live" \
      && ! -e "$restore_core/knowledge-git" ]]; then
  ok
else
  bad "valid staged artifacts restore failed"
fi
if staged_restore_workspaces "$restore_sandbox" "$tmp/rt-qs/meshstead-workspaces-$day.tar.gz" \
   && [[ -f "$restore_sandbox/workspaces/w/$p_key/notes.partial" && ! -e "$restore_sandbox/workspaces/w/live" \
      && ! -e "$restore_sandbox/workspaces/c" ]]; then
  ok
else
  bad "valid staged workspaces restore failed"
fi

# --- 4. Compose engine selection ----------------------------------------------------------------------------
# Build minimal PATH dirs containing system utilities but only selected engine binaries.
make_path_dir() {
  local target="$1"
  shift
  rm -rf "$target"; mkdir -p "$target"
  local cmd real
  for cmd in bash env dirname pwd date mkdir find mv rm du cut grep cat rsync sh tar gzip stat sleep; do
    real="$(command -v "$cmd" 2>/dev/null || true)"
    if [[ -n "$real" ]]; then
      ln -s "$real" "$target/$cmd"
    fi
  done
  for cmd in "$@"; do
    ln -s "$tmp/bin/$cmd" "$target/$cmd"
  done
}

# docker on PATH -> docker compose.
dir="$tmp/eng-docker"; rm -rf "$dir"
run_backup "$dir" -- --quickstart
if grep -q '^docker compose ' "$STUB_LOG" && ! grep -q '^podman compose ' "$STUB_LOG"; then
  ok
else
  bad "default engine did not pick docker compose: $(cat "$STUB_LOG")"
fi

# Only podman on PATH -> podman compose.
make_path_dir "$tmp/path-podman" podman
dir="$tmp/eng-podman-only"; rm -rf "$dir"; : > "$STUB_LOG"
if env -u MESHSTEAD_BACKUP_DAYS -u MESHSTEAD_BACKUP_OFFBOX -u MESHSTEAD_BACKUP_MODE \
    -u MESHSTEAD_COMPOSE_FILE -u MESHSTEAD_BACKUP_ENGINE -u MESHSTEAD_SANDBOX_DIR \
    -u COMPOSE_FILE -u COMPOSE_PROJECT_NAME -u MESHSTEAD_ENGINE \
    PATH="$tmp/path-podman" MESHSTEAD_BACKUP_DIR="$dir" MESHSTEAD_SANDBOX_DIR="$tmp/no-host-sandbox" \
    FAKE_CORE_DATA="$tmp/fake-core-data" FAKE_SANDBOX_DATA="$tmp/fake-sandbox-data" INNER_BIN="$tmp/inner-bin" \
    bash "$backup_script" --quickstart > "$tmp/out" 2>&1 \
   && grep -q '^podman compose ' "$STUB_LOG"; then
  ok
else
  bad "podman-only PATH did not pick podman compose: $(cat "$tmp/out" "$STUB_LOG")"
fi

# Neither docker nor podman on PATH -> exits 1 naming missing engine.
make_path_dir "$tmp/path-none"
dir="$tmp/eng-none"; rm -rf "$dir"; : > "$STUB_LOG"
env -u MESHSTEAD_BACKUP_DAYS -u MESHSTEAD_BACKUP_OFFBOX -u MESHSTEAD_BACKUP_MODE \
    -u MESHSTEAD_COMPOSE_FILE -u MESHSTEAD_BACKUP_ENGINE -u MESHSTEAD_SANDBOX_DIR \
    -u COMPOSE_FILE -u COMPOSE_PROJECT_NAME -u MESHSTEAD_ENGINE \
    PATH="$tmp/path-none" MESHSTEAD_BACKUP_DIR="$dir" MESHSTEAD_SANDBOX_DIR="$tmp/no-host-sandbox" \
    bash "$backup_script" --quickstart > "$tmp/out" 2>&1
code=$?
if (( code == 1 )) && grep -q 'neither docker nor podman' "$tmp/out"; then
  ok
else
  bad "missing engines did not exit 1 ($code): $(cat "$tmp/out")"
fi

# --engine podman and MESHSTEAD_BACKUP_ENGINE=podman override docker.
dir="$tmp/eng-flag"; rm -rf "$dir"
run_backup "$dir" -- --quickstart --engine podman
if grep -q '^podman compose ' "$STUB_LOG" && ! grep -q '^docker compose ' "$STUB_LOG"; then
  ok
else
  bad "--engine podman did not override docker: $(cat "$STUB_LOG")"
fi

dir="$tmp/eng-env"; rm -rf "$dir"
run_backup "$dir" MESHSTEAD_BACKUP_ENGINE=podman -- --quickstart
if grep -q '^podman compose ' "$STUB_LOG" && ! grep -q '^docker compose ' "$STUB_LOG"; then
  ok
else
  bad "MESHSTEAD_BACKUP_ENGINE=podman did not override docker: $(cat "$STUB_LOG")"
fi

# --engine podman when podman is absent from PATH -> exits 2.
make_path_dir "$tmp/path-docker" docker
dir="$tmp/eng-missing-podman"; rm -rf "$dir"; : > "$STUB_LOG"
env -u MESHSTEAD_BACKUP_DAYS -u MESHSTEAD_BACKUP_OFFBOX -u MESHSTEAD_BACKUP_MODE \
    -u MESHSTEAD_COMPOSE_FILE -u MESHSTEAD_BACKUP_ENGINE -u MESHSTEAD_SANDBOX_DIR \
    -u COMPOSE_FILE -u COMPOSE_PROJECT_NAME -u MESHSTEAD_ENGINE \
    PATH="$tmp/path-docker" MESHSTEAD_BACKUP_DIR="$dir" MESHSTEAD_SANDBOX_DIR="$tmp/no-host-sandbox" \
    bash "$backup_script" --quickstart --engine podman > "$tmp/out" 2>&1
code=$?
if (( code == 2 )) && grep -q 'podman was requested' "$tmp/out"; then
  ok
else
  bad "--engine podman without podman did not exit 2 ($code): $(cat "$tmp/out")"
fi

# MESHSTEAD_ENGINE=podman in deploy/.env with docker on PATH still uses docker compose.
printf 'MESHSTEAD_ENGINE=podman\n' > "$tmp/repo/deploy/.env"
dir="$tmp/eng-ignore-dotenv"; rm -rf "$dir"
run_backup "$dir" -- --quickstart
if grep -q '^docker compose ' "$STUB_LOG" && ! grep -q '^podman compose ' "$STUB_LOG"; then
  ok
else
  bad "MESHSTEAD_ENGINE=podman in .env wrongly affected backup.sh: $(cat "$STUB_LOG")"
fi
rm -f "$tmp/repo/deploy/.env"

# --- 5. Partial failures, rsync, pruning & SIGTERM cleanup --------------------------------------------------
dir="$tmp/partial"; rm -rf "$dir"; mkdir -p "$dir/meshstead-workspaces-keepdir"
: > "$dir/meshstead-workspaces-old.tar.gz"; age "$dir/meshstead-workspaces-old.tar.gz" $(( 15 * 1440 ))
age "$dir/meshstead-workspaces-keepdir" $(( 99 * 1440 ))
run_backup "$dir" FAKE_PG_EXIT=1 MESHSTEAD_BACKUP_OFFBOX=nas:/dest/ -- --quickstart
code=$?
if (( code == 1 )); then ok; else bad "partial postgres failure exited $code (want 1)"; fi
if [[ ! -e "$dir/meshstead-$day.dump" && ! -e "$dir/meshstead-$day.dump.partial" ]]; then
  ok
else
  bad "partial postgres failure left dump or .partial behind"
fi
if [[ -f "$dir/meshstead-keys-$day.tar.gz" \
      && -f "$dir/meshstead-artifacts-$day.tar.gz" \
      && -f "$dir/meshstead-workspaces-$day.tar.gz" ]]; then
  ok
else
  bad "partial postgres failure did not finish remaining 3 archives"
fi
rsync_line="$(grep '^rsync ' "$STUB_LOG" || true)"
if [[ "$rsync_line" == *"meshstead-keys-$day.tar.gz"* \
      && "$rsync_line" == *"meshstead-artifacts-$day.tar.gz"* \
      && "$rsync_line" == *"meshstead-workspaces-$day.tar.gz"* \
      && "$rsync_line" != *"meshstead-$day.dump"* ]]; then
  ok
else
  bad "rsync did not copy exactly the 3 created files: $rsync_line"
fi
if [[ ! -e "$dir/meshstead-workspaces-old.tar.gz" && -d "$dir/meshstead-workspaces-keepdir" ]]; then
  ok
else
  bad "pruning did not delete expired workspaces file or wrongly deleted directory"
fi

# SIGTERM mid-write removes .partial, does not promote final archive, and exits non-zero.
dir="$tmp/sigterm"; rm -rf "$dir"
run_backup "$dir" FAKE_TERM_ON_PG=1 -- --quickstart
code=$?
if (( code != 0 )) && [[ ! -e "$dir/meshstead-$day.dump" && ! -e "$dir/meshstead-$day.dump.partial" ]]; then
  ok
else
  bad "SIGTERM mid-write exited $code or left dump/.partial: $(ls -la "$dir" 2>&1)"
fi

# --- syntax check -------------------------------------------------------------------------------------------
if bash -n "$root/deploy/backup.sh"; then ok; else bad "bash -n deploy/backup.sh"; fi

if (( fail == 0 )); then echo "quickstart_backup_test: $checks checks passed"; else echo "quickstart_backup_test: $fail of $checks checks FAILED" >&2; exit 1; fi
