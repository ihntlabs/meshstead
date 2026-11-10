#!/usr/bin/env bash
# Nightly Meshstead backup: a custom-format pg_dump, kept 14 days, then an optional off-box copy.
#   crontab:  15 3 * * *  /srv/meshstead/deploy/backup.sh >> /srv/meshstead/backups/backup.log 2>&1
# Off-box copy: set MESHSTEAD_BACKUP_OFFBOX to an rsync destination (e.g. user@nas:/backups/meshstead/).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
dir="${MESHSTEAD_BACKUP_DIR:-/srv/meshstead/backups}"
mkdir -p "$dir"
file="$dir/meshstead-$(date +%F).dump"

docker compose -f "$here/compose.yaml" exec -T postgres pg_dump -U meshstead -d meshstead -Fc > "$file.partial"
mv "$file.partial" "$file"
echo "$(date -Is) wrote $file ($(du -h "$file" | cut -f1))"

find "$dir" -name 'meshstead-*.dump' -mtime +14 -delete

if [[ -n "${MESHSTEAD_BACKUP_OFFBOX:-}" ]]; then
  rsync -a "$file" "$MESHSTEAD_BACKUP_OFFBOX"
  echo "$(date -Is) copied to $MESHSTEAD_BACKUP_OFFBOX"
else
  echo "$(date -Is) no off-box copy: MESHSTEAD_BACKUP_OFFBOX is not set"
fi
