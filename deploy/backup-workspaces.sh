#!/usr/bin/env bash
# Nightly Meshstead workspace backup: every Podman volume a workspace lives in, gzipped, kept 14 days. Run by the
# sandbox user's own crontab — rootless Podman is only reachable as that user, and the volumes are in that user's
# storage:
#   crontab:  30 3 * * *  /srv/meshstead/deploy/backup-workspaces.sh >> ~/backup.log 2>&1
# Backups go to ~/backups/meshstead-ws-<date> unless MESHSTEAD_WORKSPACE_BACKUP_DIR says otherwise.
set -euo pipefail
umask 077
base="${MESHSTEAD_WORKSPACE_BACKUP_DIR:-$HOME/backups}"
dest="$base/meshstead-ws-$(date +%F)"
mkdir -p "$dest"
for v in $(podman volume ls --format '{{.Name}}'); do
  case "$v" in
    meshstead-ws-p-*|meshstead-ws-r-*) ;; # workspaces
    *) continue ;; # undo copies (meshstead-ws-ckpt-…) and everything else are not backed up
  esac
  podman volume export "$v" | gzip > "$dest/$v.tar.gz.partial"
  mv "$dest/$v.tar.gz.partial" "$dest/$v.tar.gz"
  echo "$(date -Is) wrote $dest/$v.tar.gz ($(du -h "$dest/$v.tar.gz" | cut -f1))"
done
find "$base" -maxdepth 1 -type d -name 'meshstead-ws-*' -mtime +14 -exec rm -rf {} +
