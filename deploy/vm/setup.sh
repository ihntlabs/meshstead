#!/usr/bin/env bash
# Moved: deploy/setup.sh installs everything, microVMs included. This stub runs it, for one release.
echo "deploy/vm/setup.sh moved to deploy/setup.sh; running that." >&2
exec "$(dirname "$0")/../setup.sh" "$@"
