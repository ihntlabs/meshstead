#!/usr/bin/env bash
# Nightly Meshstead backup: a custom-format pg_dump, the Data Protection key ring from the data volume (stored
# provider keys cannot be read without it), and the shared files, kept MESHSTEAD_BACKUP_DAYS days, 14
# unless set, then an optional off-box copy.
#   crontab:  15 3 * * *  /srv/meshstead/deploy/backup.sh >> /srv/meshstead/backups/backup.log 2>&1
# Backups go to <repo>/backups unless MESHSTEAD_BACKUP_DIR says otherwise.
# Off-box copy: set MESHSTEAD_BACKUP_OFFBOX to an rsync destination (e.g. user@nas:/backups/meshstead/).
# MESHSTEAD_BACKUP_DAYS and MESHSTEAD_BACKUP_OFFBOX are read from the environment, and when not set there from deploy/.env
# (the app reads them from there too, so the delete dialogs and the backups agree).
# An install that was called Porchlight may still set PORCHLIGHT_BACKUP_DIR / PORCHLIGHT_BACKUP_OFFBOX; they are
# honoured until you rename them.
# Each of the three is made on its own: one that fails leaves no half-written file, and does not stop the others, the
# prune or the off-box copy of what was made. The script then exits non-zero, so cron's mail or the log says so.
set -euo pipefail
# The dump and the key ring are secrets (the dump holds encrypted keys, the key ring decrypts them), and the shared
# files are the users': all three are readable by this user only.
umask 077
here="$(cd "$(dirname "$0")" && pwd)"
dir="${MESHSTEAD_BACKUP_DIR:-${PORCHLIGHT_BACKUP_DIR:-$(cd "$here/.." && pwd)/backups}}"
# One setting from deploy/.env, the file compose reads: the last "KEY=value" line (also "export KEY=value" and "KEY = value"), an unquoted value cut at " #", one pair of
# surrounding quotes removed. The file is never sourced, and only the keys asked for below are read.
from_env_file() {
  local key="$1" line value=""
  [[ -r "$here/.env" ]] || return 0
  while IFS= read -r line || [[ -n "$line" ]]; do
    if [[ "$line" =~ ^[[:space:]]*(export[[:space:]]+)?"$key"[[:space:]]*=[[:space:]]*(.*)$ ]]; then value="${BASH_REMATCH[2]}"; fi
  done < "$here/.env"
  value="${value%$'\r'}"
  if [[ "$value" =~ ^\"([^\"]*)\"([[:space:]]+#.*)?[[:space:]]*$ || "$value" =~ ^\'([^\']*)\'([[:space:]]+#.*)?[[:space:]]*$ ]]; then
    value="${BASH_REMATCH[1]}"
  else
    value="${value%%[[:space:]]#*}"
    value="${value%"${value##*[![:space:]]}"}"
  fi
  printf '%s' "$value"
}
# The environment wins, then deploy/.env, which is where the app reads the same two settings from.
offbox="${MESHSTEAD_BACKUP_OFFBOX:-${PORCHLIGHT_BACKUP_OFFBOX:-}}"
[[ -n "$offbox" ]] || offbox="$(from_env_file MESHSTEAD_BACKUP_OFFBOX)"
[[ -n "$offbox" ]] || offbox="$(from_env_file PORCHLIGHT_BACKUP_OFFBOX)"
days="${MESHSTEAD_BACKUP_DAYS:-}"
[[ -n "$days" ]] || days="$(from_env_file MESHSTEAD_BACKUP_DAYS)"
days="${days:-14}"
if [[ ! "$days" =~ ^[0-9]{1,3}$ ]] || (( 10#$days < 1 || 10#$days > 365 )); then
  echo "$(date -Is) MESHSTEAD_BACKUP_DAYS must be a whole number from 1 to 365; got '$days'" >&2
  exit 2
fi
mkdir -p "$dir"
day="$(date +%F)"
file="$dir/meshstead-$day.dump"
keys="$dir/meshstead-keys-$day.tar.gz"
artifacts="$dir/meshstead-artifacts-$day.tar.gz"
failed=0
made=()

# Runs the rest of the line with its stdout written to <target>.partial, then renames it to <target>. On failure the
# partial is removed, the failure is logged and counted, and the script goes on.
write() {
  local target="$1"
  shift
  if "$@" > "$target.partial"; then
    mv "$target.partial" "$target"
    made+=("$target")
    echo "$(date -Is) wrote $target ($(du -h "$target" | cut -f1))"
  else
    local status=$?
    rm -f "$target.partial"
    failed=1
    echo "$(date -Is) FAILED to write $target (exit $status); nothing was kept for it" >&2
  fi
}

# The database name and user are whatever the postgres container was created with (MESHSTEAD_DB and
# MESHSTEAD_DB_USER in deploy/.env), so ask the container rather than assume them.
write "$file" docker compose -f "$here/compose.yaml" exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc'

# The key ring lives in the core service's data volume (<DataDir>/keys, DataDir=/data). A one-off container of the
# same service mounts that volume, so this works whether or not the app is running; it only reads.
write "$keys" docker compose -f "$here/compose.yaml" run --rm --no-deps -T --entrypoint tar core -C /data -czf - keys

# The shared files live in the core service's data volume (/data/artifacts), so the same kind of one-off container
# carries them out; it creates the folder first (owner-only, as the app makes it), so an install that has shared nothing
# yet still gets an archive. The app may be sharing a file meanwhile: a file still being written (<id>.partial) is left
# out, and GNU tar's exit 1 (a file changed or went while it was read) still leaves a whole archive of the rest, so only
# an exit above 1 is a failure.
write "$artifacts" docker compose -f "$here/compose.yaml" run --rm --no-deps -T --entrypoint sh core -c \
  'mkdir -m 0700 -p /data/artifacts && { tar --exclude="*.partial" -C /data -czf - artifacts; status=$?; [ "$status" -le 1 ] || exit "$status"; }'

# Whatever failed above, the old ones are still pruned and what was made is still copied off the box. A set is kept while it
# is less than N days old, less two hours (the nightly run is a few minutes later than the one before): the last N nightly
# sets stay and tonight's is never touched. (-mtime +N would keep a set up to two days longer than the dialog says.)
find "$dir" \( -name 'meshstead-*.dump' -o -name 'meshstead-keys-*.tar.gz' -o -name 'meshstead-artifacts-*.tar.gz' \) -mmin "+$(( 10#$days * 1440 - 120 ))" -delete \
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
