#!/usr/bin/env bash
# Nightly Meshstead backup: a custom-format pg_dump and the Data Protection key ring from the data volume (stored
# provider keys cannot be read without it), kept 14 days, then an optional off-box copy.
#   crontab:  15 3 * * *  /srv/meshstead/deploy/backup.sh >> /srv/meshstead/backups/backup.log 2>&1
# Backups go to <repo>/backups unless MESHSTEAD_BACKUP_DIR says otherwise.
# Off-box copy: set MESHSTEAD_BACKUP_OFFBOX to an rsync destination (e.g. user@nas:/backups/meshstead/).
# An install that was called Porchlight may still set PORCHLIGHT_BACKUP_DIR / PORCHLIGHT_BACKUP_OFFBOX; they are
# honoured until you rename them.
set -euo pipefail
# Both files are secrets (the dump holds encrypted keys, the key ring decrypts them): readable by this user only.
umask 077
here="$(cd "$(dirname "$0")" && pwd)"
dir="${MESHSTEAD_BACKUP_DIR:-${PORCHLIGHT_BACKUP_DIR:-$(cd "$here/.." && pwd)/backups}}"
offbox="${MESHSTEAD_BACKUP_OFFBOX:-${PORCHLIGHT_BACKUP_OFFBOX:-}}"
mkdir -p "$dir"
day="$(date +%F)"
file="$dir/meshstead-$day.dump"
keys="$dir/meshstead-keys-$day.tar.gz"

# The database name and user are whatever the postgres container was created with (MESHSTEAD_DB and
# MESHSTEAD_DB_USER in deploy/.env), so ask the container rather than assume them.
docker compose -f "$here/compose.yaml" exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc' > "$file.partial"
mv "$file.partial" "$file"
echo "$(date -Is) wrote $file ($(du -h "$file" | cut -f1))"

# The key ring lives in the core service's data volume (<DataDir>/keys, DataDir=/data). A one-off container of the
# same service mounts that volume, so this works whether or not the app is running; it only reads.
docker compose -f "$here/compose.yaml" run --rm --no-deps -T --entrypoint tar core -C /data -czf - keys > "$keys.partial"
mv "$keys.partial" "$keys"
echo "$(date -Is) wrote $keys ($(du -h "$keys" | cut -f1))"

find "$dir" \( -name 'meshstead-*.dump' -o -name 'meshstead-keys-*.tar.gz' \) -mtime +14 -delete

if [[ -n "$offbox" ]]; then
  rsync -a "$file" "$keys" "$offbox"
  echo "$(date -Is) copied to $offbox"
else
  echo "$(date -Is) no off-box copy: MESHSTEAD_BACKUP_OFFBOX is not set"
fi
