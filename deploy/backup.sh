#!/usr/bin/env bash
# Nightly Porchlight backup: a custom-format pg_dump, kept 14 days, then an optional off-box copy.
#   crontab:  15 3 * * *  /srv/porchlight/deploy/backup.sh >> /srv/porchlight/backups/backup.log 2>&1
# Off-box copy: set PORCHLIGHT_BACKUP_OFFBOX to an rsync destination (e.g. user@nas:/backups/porchlight/).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
dir="${PORCHLIGHT_BACKUP_DIR:-/srv/porchlight/backups}"
mkdir -p "$dir"
file="$dir/porchlight-$(date +%F).dump"

docker compose -f "$here/compose.yaml" exec -T postgres pg_dump -U porchlight -d porchlight -Fc > "$file.partial"
mv "$file.partial" "$file"
echo "$(date -Is) wrote $file ($(du -h "$file" | cut -f1))"

find "$dir" -name 'porchlight-*.dump' -mtime +14 -delete

if [[ -n "${PORCHLIGHT_BACKUP_OFFBOX:-}" ]]; then
  rsync -a "$file" "$PORCHLIGHT_BACKUP_OFFBOX"
  echo "$(date -Is) copied to $PORCHLIGHT_BACKUP_OFFBOX"
else
  echo "$(date -Is) no off-box copy: PORCHLIGHT_BACKUP_OFFBOX is not set"
fi
