#!/usr/bin/env bash
# Nightly Meshstead workspace backup: every Podman volume a workspace lives in, gzipped, kept MESHSTEAD_BACKUP_DAYS
# days, 14 unless set. Run by the
# sandbox user's own crontab from an installed copy — rootless Podman is only reachable as that user, and that user
# cannot read deploy/ (README, "The sandbox"). Install the copy (and again after an upgrade that changes this
# script), then edit the user's crontab with sudo crontab -u meshstead-sandbox -e (the user has nologin):
#   sudo install -o meshstead-sandbox -g meshstead-sandbox -m 700 deploy/backup-workspaces.sh \
#     ~meshstead-sandbox/backup-workspaces.sh
#   crontab:  30 3 * * *  ~/backup-workspaces.sh >> ~/backup.log 2>&1
# Backups go to ~/backups/meshstead-ws-<date> unless MESHSTEAD_WORKSPACE_BACKUP_DIR says otherwise.
# MESHSTEAD_BACKUP_DAYS comes from this user's own environment (put it in the crontab line): this user cannot read
# deploy/.env, where the app and backup.sh read it. A whole number from 1 to 365; anything else stops the run.
set -euo pipefail
umask 077
base="${MESHSTEAD_WORKSPACE_BACKUP_DIR:-$HOME/backups}"
days="${MESHSTEAD_BACKUP_DAYS:-14}"
# [[:digit:]], not [0-9]: under a UTF-8 locale [0-9] also matches other scripts' digits (٣, ３), which arithmetic then refuses.
if [[ ! "$days" =~ ^[[:digit:]]{1,3}$ ]] || (( 10#$days < 1 || 10#$days > 365 )); then
  echo "MESHSTEAD_BACKUP_DAYS must be a whole number from 1 to 365; got '$days'" >&2
  exit 2
fi
dest="$base/meshstead-ws-$(date +%F)"
mkdir -p "$dest"
vols="$(podman volume ls --format '{{.Name}}')" || { echo "podman volume ls failed" >&2; exit 1; }
backed_up=0
matched=0
failed=0
while IFS= read -r v; do
  case "$v" in
    meshstead-ws-p-*|meshstead-ws-r-*) ;; # workspaces
    *) continue ;; # undo copies (meshstead-ws-ckpt-…) and everything else are not backed up
  esac
  matched=1
  # One volume failing must not stop the others: note it, carry on, and fail the run at the end.
  if podman volume export "$v" | gzip > "$dest/$v.tar.gz.partial"; then
    mv "$dest/$v.tar.gz.partial" "$dest/$v.tar.gz"
    backed_up=1
    echo "$(date -Is) wrote $dest/$v.tar.gz ($(du -h "$dest/$v.tar.gz" | cut -f1))"
  else
    rm -f "$dest/$v.tar.gz.partial"
    echo "$(date -Is) could not export $v" >&2
    failed=1
  fi
done <<< "$vols"
if ((failed)); then
  echo "$(date -Is) some workspaces were not backed up; old backups are kept" >&2
  exit 1
fi
# Retention runs only after a run in which every workspace was written, or an engine that listed none — never after
# a failure, which exits above before reaching it.
if ((backed_up)) || ((matched == 0)); then
  # Kept while less than N days old, less two hours: the last N nightly sets stay and tonight's is never touched.
  find "$base" -mindepth 1 -maxdepth 1 -type d -name 'meshstead-ws-*' -mmin "+$(( 10#$days * 1440 - 120 ))" -exec rm -rf {} +
fi
