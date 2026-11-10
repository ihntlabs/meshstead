#!/usr/bin/env bash
# Starts the Porchlight host for end-to-end tests against a fresh database.
# Uses PORCHLIGHT_E2E_PG if set; otherwise starts a throwaway pgvector container (removed on exit).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
port="${PORCHLIGHT_E2E_PORT:-5180}"
data="$(mktemp -d)"

if [[ -n "${PORCHLIGHT_E2E_PG:-}" ]]; then
  conn="$PORCHLIGHT_E2E_PG"
else
  name="porchlight-e2e-$$"
  # Playwright stops the server with SIGKILL, which no trap can catch. So: remove containers left by
  # earlier runs, and have the container stop itself when this script's process is gone.
  docker ps -aq --filter "name=^porchlight-e2e-" | xargs -r docker rm -f >/dev/null 2>&1 || true
  docker run -d --rm --name "$name" -e POSTGRES_PASSWORD=postgres -P pgvector/pgvector:pg17 >/dev/null
  trap 'docker rm -f "$name" >/dev/null 2>&1 || true; rm -rf "$data"' EXIT INT TERM
  # In its own session, so the kill that ends this script's process group doesn't take the watcher too.
  setsid bash -c "while kill -0 $$ 2>/dev/null; do sleep 2; done; docker rm -f '$name' >/dev/null 2>&1" </dev/null >/dev/null 2>&1 &
  pgport="$(docker port "$name" 5432/tcp | head -1 | sed 's/.*://')"
  for _ in $(seq 1 60); do docker exec "$name" pg_isready -U postgres >/dev/null 2>&1 && break; sleep 1; done
  conn="Host=localhost;Port=$pgport;Database=porchlight_e2e;Username=postgres;Password=postgres"
fi

export ASPNETCORE_ENVIRONMENT=Development
export ASPNETCORE_URLS="http://localhost:$port"
export ConnectionStrings__Porchlight="$conn"
export Porchlight__PublicUrl="http://localhost:$port"
export Porchlight__SetupToken=e2e-setup-token
export Porchlight__DataDir="$data"
export Porchlight__Providers__echo__Kind=echo

dotnet run --project "$repo/src/Porchlight.Web" --no-launch-profile
