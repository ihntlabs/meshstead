#!/usr/bin/env bash
# SPIKE (spike/dev-workspace): build and start the separate meshstead-spike stack on the preview host.
#   deploy/spike/spike-up.sh            (from a copy of the repo on the host)
# First run writes deploy/spike/.env (mode 600): fresh Postgres password and sandbox token, the sandbox user's ids,
# and the DeepSeek key copied from the live stack's .env (LIVE_ENV, default /srv/porchlight/deploy/.env). Nothing is
# printed. The dev image must already be built in the sandbox user's Podman (see deploy/sandbox-dev.Dockerfile).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
env="$here/.env"
live=${LIVE_ENV:-/srv/porchlight/deploy/.env}
sandbox_user=${SANDBOX_USER:-meshstead-sandbox}

if [ ! -f "$env" ]; then
  umask 077
  uid=$(id -u "$sandbox_user"); gid=$(id -g "$sandbox_user")
  {
    echo "POSTGRES_PASSWORD=$(openssl rand -hex 24)"
    echo "MESHSTEAD_SANDBOX_TOKEN=$(openssl rand -hex 32)"
    echo "MESHSTEAD_SANDBOX_UID=$uid"
    echo "MESHSTEAD_SANDBOX_GID=$gid"
    echo "MESHSTEAD_PODMAN_DIR=/run/user/$uid/podman"
    echo "SPIKE_DEV_ROOMS=*"
    echo "Meshstead__Providers__deepseek__Kind=openai-compatible"
    echo "Meshstead__Providers__deepseek__BaseUrl=https://api.deepseek.com/v1"
    grep -E '^Meshstead__Providers__deepseek__ApiKey=' "$live" || { echo "no DeepSeek key in $live" >&2; exit 1; }
  } > "$env"
  chmod 600 "$env"
  echo "wrote $env"
fi
chmod 700 "$here"

docker compose -f "$here/compose.yaml" up -d --build
docker compose -f "$here/compose.yaml" ps
echo
echo "Setup link (contains a token; shown only to you):"
echo "  docker compose -f $here/compose.yaml logs core | grep -m1 'Open this link'"
