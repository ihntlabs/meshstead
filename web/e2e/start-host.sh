#!/usr/bin/env bash
# Starts the Meshstead host for end-to-end tests against a fresh database.
# Uses MESHSTEAD_E2E_PG if set; otherwise starts a throwaway pgvector container (removed on exit).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
port="${MESHSTEAD_E2E_PORT:-5180}"
data="$(mktemp -d)"

# Sandbox socket discovery, before anything is started: deliberately non-fatal — with no podman socket the sandbox
# is skipped (a marker the spec reads), and only the files-panel scenario needs one; every other scenario runs on.
# E2E_SANDBOX_DISCOVERY_ONLY prints what was found and exits, for the discovery's own focused check.
podman_sock=""
for sock in ${PODMAN_SOCKET_GLOB:-/run/user/*/podman/podman.sock}; do
    if [[ -S "$sock" ]]; then podman_sock="$sock"; break; fi
done
if [[ -n "${E2E_SANDBOX_DISCOVERY_ONLY:-}" ]]; then
    printf 'podman_sock=<%s>\n' "$podman_sock"
    exit 0
fi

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

# A real sandbox beside the core, so the workspace tools (write_file, terminal) exist and the files panel's e2e
# scenario drives them through the real API. Uses this user's rootless podman and the runtime image under the same
# content-addressed tag the test fixture builds (tests/Shared/SandboxImageBuild.cs), built here when missing.
# Overridable so a machine with something else on 5190 can still run the suite: MESHSTEAD_E2E_SANDBOX_PORT.
sandbox_port="${MESHSTEAD_E2E_SANDBOX_PORT:-5190}"
if [[ -n "$podman_sock" ]]; then
    runtime_tag="localhost/meshstead-sandbox-runtime:$(python3 - "$repo/deploy" <<'PY'
import hashlib, os, struct, sys
deploy = sys.argv[1]
files = ["sandbox-runtime.Dockerfile", "egress-forwarder.py", "vm/guest-init", "vm/guest-sleep", "vm/guest-busy"]
for root, _, names in os.walk(os.path.join(deploy, "workspace")):
    for name in names:
        path = os.path.join(root, name)
        files.append(os.path.relpath(path, deploy).replace(os.sep, "/"))
h = hashlib.sha256()
for name in sorted(files):
    with open(os.path.join(deploy, name), "rb") as f:
        data = f.read()
    h.update(name.encode())
    h.update(b"\0")
    h.update(struct.pack("<q", len(data)))
    h.update(data)
print("test-" + h.hexdigest()[:12])
PY
)"
    if ! podman image exists "$runtime_tag" 2>/dev/null; then
        podman build -f "$repo/deploy/sandbox-runtime.Dockerfile" -t "$runtime_tag" "$repo/deploy" >/dev/null 2>&1 || \
            echo "start-host.sh: building $runtime_tag failed; workspace tools will be absent." >&2
    fi
fi
if [[ -n "$podman_sock" ]] && podman image exists "$runtime_tag" 2>/dev/null; then
    export Meshstead__Sandbox__Url="http://localhost:$sandbox_port"
    export Meshstead__Sandbox__Token="e2e-sandbox-token-0123456789abcdef"
    export Meshstead__Egress__Token="e2e-egress-token-0123456789abcdef"
    egress="$data/egress"
    mkdir -p "$egress"
    chmod 700 "$egress"
    (
        export ASPNETCORE_URLS="http://localhost:$sandbox_port"
        export Sandbox__Backend=containers
        export Sandbox__Endpoint="unix://$podman_sock"
        export Sandbox__Token="$Meshstead__Sandbox__Token"
        export Sandbox__Image="$runtime_tag"
        export Sandbox__EgressDirectory="$egress"
        export Sandbox__EgressDirectoryOnHost="$egress"
        export Sandbox__EgressCore="localhost:8091"
        export Sandbox__EgressToken="$Meshstead__Egress__Token"
        export Sandbox__Prefix="meshstead-e2e-ws" # not the install's prefix: no shared names with a real sandbox
        exec dotnet run --project "$repo/src/Meshstead.Sandbox" --no-launch-profile
    ) &
    sandbox_pid=$!
    # Playwright ends this script with SIGKILL (no trap runs): a watcher in its own session stops the sandbox then.
    setsid bash -c "while kill -0 $sandbox_pid 2>/dev/null && kill -0 $$ 2>/dev/null; do sleep 2; done; kill $sandbox_pid 2>/dev/null; ids=\$(podman ps -aq --filter name=^meshstead-e2e-ws- 2>/dev/null); [ -z \"\$ids\" ] || podman rm -f \$ids >/dev/null 2>&1 || true" </dev/null >/dev/null 2>&1 &
    for _ in $(seq 1 120); do curl -sf "http://localhost:$sandbox_port/health" >/dev/null 2>&1 && break; sleep 1; done
    if curl -sf "http://localhost:$sandbox_port/health" >/dev/null; then
        printf 'yes\n' > "$here/.sandbox-available.local"
    else
        printf 'no\n' > "$here/.sandbox-available.local"
        echo "start-host.sh: the e2e sandbox did not start; the files-panel scenario will be skipped (workspace tools absent)." >&2
    fi
else
    # No podman socket here: the suite still runs, and the files-panel scenario says why it skips.
    printf 'no\n' > "$here/.sandbox-available.local"
fi

dotnet run --project "$repo/src/Meshstead.Web" --no-launch-profile
