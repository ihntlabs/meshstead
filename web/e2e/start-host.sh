#!/usr/bin/env bash
# Starts the Meshstead host for end-to-end tests against a fresh database.
# Uses MESHSTEAD_E2E_PG if set; otherwise starts a throwaway pgvector container (removed on exit).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
port="${MESHSTEAD_E2E_PORT:-5180}"
data="$(mktemp -d)"

if [[ -n "${MESHSTEAD_E2E_PG:-}" ]]; then
  conn="$MESHSTEAD_E2E_PG"
else
  name="meshstead-e2e-$$"
  # Playwright stops the server with SIGKILL, which no trap can catch. So: remove containers left by
  # earlier runs, and have the container stop itself when this script's process is gone.
  docker ps -aq --filter "name=^meshstead-e2e-" | xargs -r docker rm -f >/dev/null 2>&1 || true
  docker run -d --rm --name "$name" -e POSTGRES_PASSWORD=postgres -P pgvector/pgvector:pg17 >/dev/null
  trap 'docker rm -f "$name" >/dev/null 2>&1 || true; rm -rf "$data"' EXIT INT TERM
  # In its own session, so the kill that ends this script's process group doesn't take the watcher too.
  setsid bash -c "while kill -0 $$ 2>/dev/null; do sleep 2; done; docker rm -f '$name' >/dev/null 2>&1" </dev/null >/dev/null 2>&1 &
  pgport="$(docker port "$name" 5432/tcp | head -1 | sed 's/.*://')"
  for _ in $(seq 1 60); do docker exec "$name" pg_isready -U postgres >/dev/null 2>&1 && break; sleep 1; done
  conn="Host=localhost;Port=$pgport;Database=meshstead_e2e;Username=postgres;Password=postgres"
fi

# web_fetch never connects to loopback, even for a listed host (the connector floor), so the host also listens on one
# of this machine's own non-loopback IPv4 addresses, and web_fetch reads the host's /health through that. The address
# is written next to this script for the spec (*.local is ignored by git). The host is reachable from the LAN on it
# while the tests run.
lan="$(ip -4 -o addr show scope global 2>/dev/null | awk '$2 != "lo" { split($4, a, "/"); print a[1]; exit }')"
if [[ -z "$lan" ]]; then
  echo "start-host.sh: this machine has no IPv4 address other than loopback; jules_fetches_a_page needs one (web_fetch won't read loopback)." >&2
  exit 1
fi
printf '%s\n' "$lan" > "$here/.lan-address.local"

export ASPNETCORE_ENVIRONMENT=Development
export ASPNETCORE_URLS="http://localhost:$port;http://$lan:$port"
export ConnectionStrings__Meshstead="$conn"
export Meshstead__PublicUrl="http://localhost:$port"
export Meshstead__SetupToken=e2e-setup-token
export Meshstead__DataDir="$data"
export Meshstead__Providers__echo__Kind=echo
export Meshstead__Tools__WebFetch__AllowHosts__0="$lan" # so web_fetch can read the host's own /health

# The container sandbox backend was removed (microVMs require /dev/kvm), so e2e runs with workspace tools absent.
printf 'no\n' > "$here/.sandbox-available.local"
dotnet run --project "$repo/src/Meshstead.Web" --no-launch-profile
