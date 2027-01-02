#!/usr/bin/env bash
# Nightly Meshstead backup for both hardened (deploy/compose.yaml) and quickstart (deploy/compose.quickstart.yaml)
# installs:
#   - custom-format pg_dump (meshstead-<date>.dump)
#   - Data Protection key ring (meshstead-keys-<date>.tar.gz; in quickstart mode, also /data/secrets when present)
#   - shared files, published app bundles, and per-app SQLite DBs (meshstead-artifacts-<date>.tar.gz)
#   - quickstart container workspaces (meshstead-workspaces-<date>.tar.gz; quickstart mode only)
#
# Usage: deploy/backup.sh [--quickstart | --hardened] [-f|--compose-file <path>] [--engine docker|podman] [-h|--help]
#
# Archives are kept MESHSTEAD_BACKUP_DAYS days (14 unless set), then optionally copied off-box with rsync.
# Backups go to <repo>/backups unless MESHSTEAD_BACKUP_DIR says otherwise.
# MESHSTEAD_BACKUP_DAYS and MESHSTEAD_BACKUP_OFFBOX are read from the environment, and when not set there from
# deploy/.env (the app reads them from there too, so the delete dialogs and the backups agree).
# Each archive is written on its own: one that fails leaves no half-written file, and does not stop the others,
# the prune, or the off-box copy of what was made. The script then exits non-zero.
set -euo pipefail
# Every archive is readable by this user only.
umask 077

usage() {
  cat <<'EOF'
Usage: deploy/backup.sh [--quickstart | --hardened] [-f|--compose-file <path>] [--engine docker|podman] [-h|--help]

Modes:
  --quickstart             Back up a quickstart stack (deploy/compose.quickstart.yaml)
  --hardened               Back up a hardened stack (deploy/compose.yaml)
  -f, --compose-file PATH  Explicit Compose file path (overrides MESHSTEAD_COMPOSE_FILE)
  --engine docker|podman   Container CLI engine (overrides MESHSTEAD_BACKUP_ENGINE)
  -h, --help               Show this help and exit

Environment overrides:
  MESHSTEAD_BACKUP_MODE    quickstart | hardened (used when no mode flag is passed)
  MESHSTEAD_COMPOSE_FILE   Compose file path (used when -f/--compose-file is not passed)
  MESHSTEAD_BACKUP_ENGINE  docker | podman (used when --engine is not passed)
  MESHSTEAD_BACKUP_DIR     Output directory (default: <repo>/backups)
  MESHSTEAD_BACKUP_DAYS    Retention days, 1..365 (env > deploy/.env > 14)
  MESHSTEAD_BACKUP_OFFBOX  Optional rsync destination (env > deploy/.env > unset)
EOF
}

started_pwd="$PWD"
here="$(cd "$(dirname "$0")" && pwd)"

cli_mode=""
cli_compose_file=""
has_cli_compose_file=0
cli_engine=""
has_cli_engine=0

# 1. Parse CLI arguments first (-h/--help exits 0 before any env or file validation).
while [[ $# -gt 0 ]]; do
  case "$1" in
    -h|--help)
      usage
      exit 0
      ;;
    --quickstart)
      if [[ "$cli_mode" == hardened ]]; then
        echo "$(date -Is) cannot pass both --quickstart and --hardened" >&2
        exit 2
      fi
      cli_mode=quickstart
      shift
      ;;
    --hardened)
      if [[ "$cli_mode" == quickstart ]]; then
        echo "$(date -Is) cannot pass both --quickstart and --hardened" >&2
        exit 2
      fi
      cli_mode=hardened
      shift
      ;;
    -f|--compose-file)
      if [[ $# -lt 2 ]]; then
        echo "$(date -Is) option $1 requires a path" >&2
        exit 2
      fi
      cli_compose_file="$2"
      has_cli_compose_file=1
      shift 2
      ;;
    --engine)
      if [[ $# -lt 2 ]]; then
        echo "$(date -Is) option --engine requires docker or podman" >&2
        exit 2
      fi
      cli_engine="$2"
      has_cli_engine=1
      shift 2
      ;;
    --)
      shift
      if [[ $# -gt 0 ]]; then
        echo "$(date -Is) unexpected argument: $1" >&2
        exit 2
      fi
      ;;
    -*)
      echo "$(date -Is) unknown option: $1" >&2
      usage >&2
      exit 2
      ;;
    *)
      echo "$(date -Is) unexpected argument: $1" >&2
      usage >&2
      exit 2
      ;;
  esac
done

# One setting from deploy/.env, read as Compose reads it (deploy/env-file.sh). The file is never sourced.
# shellcheck source-path=SCRIPTDIR source=env-file.sh
. "$here/env-file.sh"
from_env_file() { env_file_value "$here/.env" "$1"; }

# 2. Validate retention and read off-box copy before any container command or filesystem change.
offbox="${MESHSTEAD_BACKUP_OFFBOX:-}"
[[ -n "$offbox" ]] || offbox="$(from_env_file MESHSTEAD_BACKUP_OFFBOX)"
days="${MESHSTEAD_BACKUP_DAYS:-}"
[[ -n "$days" ]] || days="$(from_env_file MESHSTEAD_BACKUP_DAYS)"
days="${days:-14}"
# [[:digit:]], not [0-9]: under a UTF-8 locale [0-9] also matches other scripts' digits (٣, ３), which arithmetic then refuses.
if [[ ! "$days" =~ ^[[:digit:]]{1,3}$ ]] || (( 10#$days < 1 || 10#$days > 365 )); then
  echo "$(date -Is) MESHSTEAD_BACKUP_DAYS must be a whole number from 1 to 365; got '$days'" >&2
  exit 2
fi

# 3. Validate effective engine override, mode override, and explicit Compose file.
engine=""
if (( has_cli_engine )); then
  engine="$cli_engine"
  if [[ "$engine" != docker && "$engine" != podman ]]; then
    echo "$(date -Is) --engine must be docker or podman; got '$engine'" >&2
    exit 2
  fi
elif [[ -n "${MESHSTEAD_BACKUP_ENGINE:-}" ]]; then
  engine="$MESHSTEAD_BACKUP_ENGINE"
  if [[ "$engine" != docker && "$engine" != podman ]]; then
    echo "$(date -Is) MESHSTEAD_BACKUP_ENGINE must be docker or podman; got '$engine'" >&2
    exit 2
  fi
fi

mode=""
if [[ -n "$cli_mode" ]]; then
  mode="$cli_mode"
elif [[ -n "${MESHSTEAD_BACKUP_MODE:-}" ]]; then
  mode="$MESHSTEAD_BACKUP_MODE"
  if [[ "$mode" != quickstart && "$mode" != hardened ]]; then
    echo "$(date -Is) MESHSTEAD_BACKUP_MODE must be quickstart or hardened; got '$mode'" >&2
    exit 2
  fi
fi

resolve_explicit_compose_file() {
  local raw="$1" candidate=""
  if [[ -z "$raw" ]]; then
    echo "$(date -Is) compose file path cannot be empty" >&2
    exit 2
  fi
  if [[ "$raw" == /* ]]; then
    candidate="$raw"
  elif [[ -f "$started_pwd/$raw" ]]; then
    candidate="$started_pwd/$raw"
  elif [[ "$raw" != */* && -f "$here/$raw" ]]; then
    candidate="$here/$raw"
  else
    echo "$(date -Is) compose file not found: '$raw'" >&2
    exit 2
  fi
  if [[ ! -f "$candidate" || ! -r "$candidate" ]]; then
    echo "$(date -Is) compose file is not readable: '$candidate'" >&2
    exit 2
  fi
  printf '%s' "$candidate"
}

raw_cf=""
has_explicit_cf=0
if (( has_cli_compose_file )); then
  raw_cf="$cli_compose_file"
  has_explicit_cf=1
elif [[ -n "${MESHSTEAD_COMPOSE_FILE:-}" ]]; then
  raw_cf="$MESHSTEAD_COMPOSE_FILE"
  has_explicit_cf=1
fi

compose_file=""
if (( has_explicit_cf )); then
  compose_file="$(resolve_explicit_compose_file "$raw_cf")"
fi

# 4. Resolve container engine binary (never read MESHSTEAD_ENGINE from deploy/.env).
engine_bin=""
compose_cmd=()
if [[ "$engine" == docker ]]; then
  if ! command -v docker >/dev/null 2>&1; then
    echo "$(date -Is) docker was requested but not found on PATH" >&2
    exit 2
  fi
  engine_bin=docker
  compose_cmd=(docker compose)
elif [[ "$engine" == podman ]]; then
  if ! command -v podman >/dev/null 2>&1; then
    echo "$(date -Is) podman was requested but not found on PATH" >&2
    exit 2
  fi
  engine_bin=podman
  compose_cmd=(podman compose)
else
  if command -v docker >/dev/null 2>&1; then
    engine_bin=docker
    compose_cmd=(docker compose)
  elif command -v podman >/dev/null 2>&1; then
    engine_bin=podman
    compose_cmd=(podman compose)
  else
    echo "$(date -Is) neither docker nor podman was found on PATH" >&2
    exit 1
  fi
fi

# 5. Resolve mode and Compose file (fail closed before creating directories or pruning).
if (( has_explicit_cf )); then
  if [[ -z "$mode" ]]; then
    if [[ "$(basename "$compose_file")" == *quickstart* ]]; then
      mode=quickstart
    else
      mode=hardened
    fi
  fi
elif [[ -n "$mode" ]]; then
  if [[ "$mode" == quickstart ]]; then
    compose_file="$here/compose.quickstart.yaml"
  else
    compose_file="$here/compose.yaml"
  fi
  if [[ ! -f "$compose_file" || ! -r "$compose_file" ]]; then
    echo "$(date -Is) compose file is not readable: '$compose_file'" >&2
    exit 2
  fi
else
  # Auto-detection: COMPOSE_FILE -> deploy/.env presence -> legacy layout -> volume/host evidence.
  compose_env="${COMPOSE_FILE:-}"
  [[ -n "$compose_env" ]] || compose_env="$(from_env_file COMPOSE_FILE)"
  first_cf="${compose_env%%:*}"
  first_cf="${first_cf%$'\r'}"
  first_cf="${first_cf#"${first_cf%%[![:space:]]*}"}"
  first_cf="${first_cf%"${first_cf##*[![:space:]]}"}"
  first_base="${first_cf##*/}"

  if [[ "$first_base" == "compose.quickstart.yaml" ]]; then
    mode=quickstart
    if [[ "$first_cf" == /* ]]; then
      compose_file="$first_cf"
    elif [[ -f "$started_pwd/$first_cf" ]]; then
      compose_file="$started_pwd/$first_cf"
    else
      compose_file="$here/compose.quickstart.yaml"
    fi
    if [[ ! -f "$compose_file" || ! -r "$compose_file" ]]; then
      echo "$(date -Is) compose file is not readable: '$compose_file'" >&2
      exit 2
    fi
  elif [[ -n "$first_base" ]]; then
    mode=hardened
    compose_file="$here/compose.yaml"
  elif [[ -e "$here/.env" || -L "$here/.env" ]]; then
    mode=hardened
    compose_file="$here/compose.yaml"
  elif [[ ! -f "$here/compose.quickstart.yaml" ]]; then
    mode=hardened
    compose_file="$here/compose.yaml"
  else
    project="${COMPOSE_PROJECT_NAME:-meshstead}"
    sandbox_host_dir="${MESHSTEAD_SANDBOX_DIR:-/var/lib/meshstead/sandbox}"
    if ! vols="$("$engine_bin" volume ls --format '{{.Name}}' 2>/dev/null)"; then
      echo "$(date -Is) failed to list $engine_bin volumes for auto-detection" >&2
      exit 1
    fi
    has_vol() { grep -Fxq -- "$1" <<< "$vols"; }
    has_qs_vol=0
    if has_vol "${project}_sandbox-data" || has_vol "${project}_quickstart-secrets"; then
      has_qs_vol=1
    fi
    has_base_vol=0
    if has_vol "${project}_core-data" || has_vol "${project}_pg-data"; then
      has_base_vol=1
    fi
    has_caddy_vol=0
    if has_vol "${project}_caddy-data" || has_vol "${project}_caddy-config"; then
      has_caddy_vol=1
    fi
    has_host_sandbox=0
    if [[ -e "$sandbox_host_dir" || -L "$sandbox_host_dir" ]]; then
      has_host_sandbox=1
    fi
    has_hardened_evidence=0
    if (( has_caddy_vol || has_host_sandbox || (has_base_vol && !has_qs_vol) )); then
      has_hardened_evidence=1
    fi

    if (( has_qs_vol && !has_hardened_evidence )); then
      mode=quickstart
      compose_file="$here/compose.quickstart.yaml"
    elif (( has_hardened_evidence && !has_qs_vol )); then
      echo "$(date -Is) deploy/.env is missing on a hardened install (project '$project'); restore deploy/.env or pass --quickstart or --hardened explicitly" >&2
      exit 2
    elif (( has_qs_vol && has_hardened_evidence )); then
      echo "$(date -Is) both quickstart and hardened state exist for project '$project'; pass --quickstart or --hardened explicitly" >&2
      exit 2
    else
      echo "$(date -Is) no initialized Meshstead stack or deploy/.env found for project '$project'; start Meshstead first or pass --quickstart or --hardened" >&2
      exit 2
    fi
  fi
fi

dir="${MESHSTEAD_BACKUP_DIR:-$(cd "$here/.." && pwd)/backups}"
mkdir -p "$dir"
day="$(date +%F)"
file="$dir/meshstead-$day.dump"
keys="$dir/meshstead-keys-$day.tar.gz"
artifacts="$dir/meshstead-artifacts-$day.tar.gz"
failed=0
made=()
current_partial=""

# shellcheck disable=SC2329
cleanup_partial() {
  [[ -z "$current_partial" ]] || rm -f -- "$current_partial"
}
trap cleanup_partial EXIT
trap 'exit 130' INT
trap 'exit 143' TERM HUP

# Runs the rest of the line with its stdout written to <target>.partial, then renames it to <target>. On failure the
# partial is removed, the failure is logged and counted, and the script goes on.
write() {
  local target="$1"
  shift
  current_partial="$target.partial"
  if "$@" > "$current_partial"; then
    mv -- "$current_partial" "$target"
    current_partial=""
    made+=("$target")
    echo "$(date -Is) wrote $target ($(du -h "$target" | cut -f1))"
  else
    local status=$?
    rm -f -- "$current_partial"
    current_partial=""
    failed=1
    echo "$(date -Is) FAILED to write $target (exit $status); nothing was kept for it" >&2
  fi
}

# The database name and user are whatever the postgres container was created with (MESHSTEAD_DB and
# MESHSTEAD_DB_USER), so ask the container rather than assume them.
# shellcheck disable=SC2016
write "$file" "${compose_cmd[@]}" -f "$compose_file" exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc'

# The Data Protection key ring lives in core-data (/data/keys). In quickstart mode, /data/secrets (when present) is
# archived alongside it because quickstart stores its data-encryption key inside the volume.
if [[ "$mode" == quickstart ]]; then
  # shellcheck disable=SC2016
  write "$keys" "${compose_cmd[@]}" -f "$compose_file" run --rm --no-deps -T --entrypoint sh core -c \
    'if [ -d /data/secrets ]; then tar -C /data -czf - keys secrets; else tar -C /data -czf - keys; fi; status=$?; [ "$status" -le 1 ] || exit "$status"'
else
  # shellcheck disable=SC2016
  write "$keys" "${compose_cmd[@]}" -f "$compose_file" run --rm --no-deps -T --entrypoint sh core -c \
    'tar -C /data -czf - keys; status=$?; [ "$status" -le 1 ] || exit "$status"'
fi

# Shared files, published app bundles, and per-app SQLite DBs live in core-data (/data/artifacts). In-flight
# <id>.partial files are left out; GNU tar exit 1 (a file changed while read) still produces a complete archive.
# shellcheck disable=SC2016
write "$artifacts" "${compose_cmd[@]}" -f "$compose_file" run --rm --no-deps -T --entrypoint sh core -c \
  'mkdir -m 0700 -p /data/artifacts && { tar --exclude="*.partial" -C /data -czf - artifacts; status=$?; [ "$status" -le 1 ] || exit "$status"; }'

# Quickstart stores container workspaces in sandbox-data (/data/sandbox/workspaces/w). Exclude top-level swap
# directories (*.restoring.*, *.old.*) and ephemeral scratch runs (s-*) only; nested user files stay intact.
if [[ "$mode" == quickstart ]]; then
  workspaces="$dir/meshstead-workspaces-$day.tar.gz"
  # shellcheck disable=SC2016
  write "$workspaces" "${compose_cmd[@]}" -f "$compose_file" run --rm --no-deps -T --entrypoint sh sandbox -c \
    'mkdir -m 0700 -p /data/sandbox/workspaces/w && { tar --anchored --no-wildcards-match-slash --exclude="workspaces/w/*.restoring.*" --exclude="workspaces/w/*.old.*" --exclude="workspaces/w/s-*" -C /data/sandbox -czf - workspaces/w; status=$?; [ "$status" -le 1 ] || exit "$status"; }'
fi

# Whatever failed above, prune old archive files at top level and copy what was made off the box.
find "$dir" -maxdepth 1 -type f \( \
  -name 'meshstead-*.dump' \
  -o -name 'meshstead-keys-*.tar.gz' \
  -o -name 'meshstead-artifacts-*.tar.gz' \
  -o -name 'meshstead-workspaces-*.tar.gz' \
\) -mmin "+$(( 10#$days * 1440 - 120 ))" -delete \
  || { failed=1; echo "$(date -Is) FAILED to prune old backups" >&2; }

if [[ -n "$offbox" ]]; then
  if (( ${#made[@]} == 0 )); then
    echo "$(date -Is) nothing to copy to $offbox" >&2
  elif rsync -a "${made[@]}" "$offbox"; then
    echo "$(date -Is) copied ${#made[@]} file(s) to $offbox"
  else
    failed=1
    echo "$(date -Is) FAILED to copy to $offbox" >&2
  fi
else
  echo "$(date -Is) no off-box copy: MESHSTEAD_BACKUP_OFFBOX is not set"
fi

exit "$failed"
