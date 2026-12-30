#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

RUN_BACKEND=0
RUN_FRONTEND=0
NO_RESTORE=0

usage() {
  cat <<'EOF'
Usage: ./scripts/check-ci.sh [options]

Mirrors .github/workflows/ci.yml locally (Release build, full unfiltered
Core & Sandbox unit suites, DB-less Web architecture/message-name guards,
Wolverine codegen verification, and frontend lint/typecheck/Vitest/build).

Options:
  --backend      Run only the .NET backend checks
  --frontend     Run only the Vue frontend checks
  --no-restore   Pass --no-restore to dotnet build/run (useful offline)
  -h, --help     Show this help and exit
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --backend)
      RUN_BACKEND=1
      shift
      ;;
    --frontend)
      RUN_FRONTEND=1
      shift
      ;;
    --no-restore)
      NO_RESTORE=1
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      usage >&2
      exit 2
      ;;
  esac
done

if [[ "$RUN_BACKEND" -eq 0 && "$RUN_FRONTEND" -eq 0 ]]; then
  RUN_BACKEND=1
  RUN_FRONTEND=1
fi

run_backend() {
  local dotnet_bin=""
  if command -v dotnet >/dev/null 2>&1; then
    dotnet_bin="$(command -v dotnet)"
  elif [[ -x "$HOME/.dotnet/dotnet" ]]; then
    dotnet_bin="$HOME/.dotnet/dotnet"
  else
    echo "Error: dotnet CLI not found on PATH or at \$HOME/.dotnet/dotnet" >&2
    exit 1
  fi

  local no_restore_args=()
  if [[ "$NO_RESTORE" -eq 1 ]]; then
    no_restore_args+=(--no-restore)
  fi

  echo "==> [backend 1/7] Build Meshstead.slnx (Release)"
  "$dotnet_bin" build Meshstead.slnx --configuration Release ${no_restore_args[@]+"${no_restore_args[@]}"}

  echo "==> [backend 2/7] Run full Meshstead.Core.Tests (Release, --no-build)"
  "$dotnet_bin" test --project tests/Meshstead.Core.Tests/Meshstead.Core.Tests.csproj --configuration Release --no-build

  echo "==> [backend 3/7] Run full Meshstead.Sandbox.Tests (Release, --no-build)"
  "$dotnet_bin" test --project tests/Meshstead.Sandbox.Tests/Meshstead.Sandbox.Tests.csproj --configuration Release --no-build

  echo "==> [backend 4/7] Run DB-less architecture, idiom & message-name tests (Release, --no-build)"
  "$dotnet_bin" test --project tests/Meshstead.Web.Tests/Meshstead.Web.Tests.csproj --configuration Release --no-build -- \
    --filter-class "*IdiomGuardTests" \
    --filter-class "*ReadPathTests" \
    --filter-class "*AdminAnswerTests" \
    --filter-class "*LayoutTests" \
    --filter-class "*ChannelBoundaryTests" \
    --filter-class "*NotBodyTests" \
    --filter-class "*MessageNameTests" \
    --filter-class "*OriginValidationMiddlewareTests"

  echo "==> [backend 5/7] Verify Wolverine codegen"
  "$dotnet_bin" run --project src/Meshstead.Web ${no_restore_args[@]+"${no_restore_args[@]}"} -- codegen test

  echo "==> [backend 6/7] Run QuickstartComposeTests (Release, --no-build)"
  "$dotnet_bin" test --project tests/Meshstead.Sandbox.MicroVm.Tests/Meshstead.Sandbox.MicroVm.Tests.csproj --configuration Release --no-build -- --filter-class "*QuickstartComposeTests"

  echo "==> [backend 7/7] Run deploy shell tests"
  bash tests/deploy/backup_retention_test.sh
  bash tests/deploy/quickstart_backup_test.sh
  bash tests/deploy/keys_test.sh
  if command -v shellcheck >/dev/null 2>&1; then
    shellcheck -x deploy/backup.sh deploy/env-file.sh \
      tests/deploy/backup_retention_test.sh tests/deploy/quickstart_backup_test.sh tests/deploy/keys_test.sh
  fi
}

run_frontend() {
  if ! command -v pnpm >/dev/null 2>&1; then
    echo "Error: pnpm not found on PATH" >&2
    exit 1
  fi

  echo "==> [frontend 1/4] Lint"
  pnpm -C web lint

  echo "==> [frontend 2/4] Typecheck"
  pnpm -C web typecheck

  echo "==> [frontend 3/4] Vitest"
  pnpm -C web exec vitest run --maxWorkers="${VITEST_MAX_WORKERS:-4}"

  echo "==> [frontend 4/4] Build"
  pnpm -C web build

  echo "==> [node-app 1/4] Lint"
  pnpm -C node-app lint

  echo "==> [node-app 2/4] Typecheck"
  pnpm -C node-app typecheck

  echo "==> [node-app 3/4] Vitest"
  pnpm -C node-app exec vitest run --maxWorkers="${VITEST_MAX_WORKERS:-4}"

  echo "==> [node-app 4/4] Build"
  pnpm -C node-app build

  echo "==> [docs-site 1/1] Build (VitePress)"
  pnpm -C site install --frozen-lockfile
  VITEPRESS_BASE=/ pnpm -C site build
}

if [[ "$RUN_BACKEND" -eq 1 ]]; then
  run_backend
fi

if [[ "$RUN_FRONTEND" -eq 1 ]]; then
  run_frontend
fi

echo "==> All requested CI parity checks passed."
